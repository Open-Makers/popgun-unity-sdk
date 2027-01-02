//! Deterministic sandbox ruleset (`Open-Makers/game-server-engines#30`).
//!
//! Features:
//! - 20 Hz server-authoritative voxel & building simulation with `ChunkWorld` (RLE snapshots on
//!   join + reliable `BlockDelta` broadcast via `GameRules::drain_client_payloads`).
//! - Separated movement and sequence-numbered discrete actions (`action_seq: u16`) so input
//!   repetition under packet jitter cannot replay `PlaceBlock`, `BreakBlock`, or `Craft`.
//! - Server-authoritative reach checks, atomic inventory & crafting (no item duplication),
//!   AABB block collision, Valheim-style structural support BFS, and atomic dirty-chunk saves.
//! - Zero server-only dependencies (`tokio`/`sqlx`) so `sdk-godot` shares types and RLE decoding.

pub mod chunks;
pub mod map;

use std::collections::{BTreeMap, BTreeSet};
use std::path::Path;
use std::sync::Arc;

use glam::{Quat, Vec3};
use serde::{Deserialize, Serialize};
use sim::{
    Entity, EntityId, FieldWriter, GameRules, JoinData, MapData, PlayerId, Replication, Schema,
    StepCtx, Wire, World,
};

use crate::chunks::{
    BlockId, CHUNK_HEIGHT, CHUNK_SIZE, ChestMap, ChunkCoord, ChunkError, ChunkWorld, SavedPlayer,
    WorldMsg, WorldSave, world_to_chunk,
};
pub use crate::chunks::{
    CHUNK_VOLUME, Chunk, ITEM_CUTLASS, ITEM_FLINTLOCK, ITEM_IRON_ARMOR, ITEM_IRON_INGOT,
    ITEM_LEATHER_ARMOR, ITEM_PROVISIONS, ITEM_TOOL, IslandBiome, SEA_LEVEL, decode_rle, encode_rle,
    island_column_info, island_surface_y, shipwreck_block_at,
};
pub use crate::map::{GENERATOR_VERSION, SandboxMap};

/// Embedded Sandbox settings schema (`settings.toml`): defaults + control-panel metadata.
pub const SETTINGS_TOML: &str = include_str!("../settings.toml");

pub const BTN_JUMP: u8 = 1 << 0;

pub const ENTITY_PLAYER: u8 = 0;
pub const ENTITY_FISH: u8 = 1;
pub const ENTITY_CRAB: u8 = 2;
pub const ENTITY_BOAR: u8 = 3;
pub const ENTITY_GOAT: u8 = 4;
pub const ENTITY_PARROT: u8 = 5;
pub const ENTITY_NATIVE: u8 = 6;
pub const ENTITY_PIRATE_NPC: u8 = 7;
pub const ENTITY_LADY_NPC: u8 = 8;

pub const TEAM_WILDLIFE: u8 = 0;
pub const TEAM_NASSAU: u8 = 1;
pub const TEAM_NATIVES: u8 = 2;

pub const WEATHER_CLEAR: u8 = 0;
pub const WEATHER_SQUALL: u8 = 1;
pub const WEATHER_HURRICANE: u8 = 2;
pub const WEATHER_CLEARING: u8 = 3;
pub const WEATHER_PERIOD_TICKS: u32 = 3_600;
pub const DAY_CYCLE_TICKS: u32 = 20_400;
const DAY_MORNING_TICKS: u32 = 16_000;
const DAY_NIGHT_TICKS: u32 = 2_400;
const DAY_DAWN_TICKS: u32 = DAY_CYCLE_TICKS - DAY_MORNING_TICKS - DAY_NIGHT_TICKS;

pub const FLAG_ALIVE: u8 = 1 << 0;
pub const FLAG_SHELTERED: u8 = 1 << 1;
pub const FLAG_CARCASS: u8 = 1 << 2;

/// Authoritative island time-of-day in `0..1000` (`0` = morning, `250` = noon, `580` = sunset,
/// `680..920` = tropical night, `920..1000` = dawn).
///
/// Piecewise so daytime (`0..680` + `920..1000`, 15 min at 20 Hz) is much longer than
/// tropical night (`680..920`, 2 min at 20 Hz).
pub fn island_time_permille(tick: u32) -> u16 {
    let t = u64::from(tick % DAY_CYCLE_TICKS);
    let morning = u64::from(DAY_MORNING_TICKS);
    let night = u64::from(DAY_NIGHT_TICKS);
    if t < morning {
        ((t * 680) / morning) as u16
    } else if t < morning + night {
        (680 + ((t - morning) * 240) / night) as u16
    } else {
        (920 + ((t - morning - night) * 80) / u64::from(DAY_DAWN_TICKS)) as u16
    }
}

/// Returns `true` during tropical night (`680..920` permille) when hostile natives raid and
/// nocturnal Caribbean hurricanes strike.
pub const fn is_island_night(time_permille: u16) -> bool {
    time_permille >= 680 && time_permille < 920
}

pub const EVENT_NOTICE_INFO: u8 = 0;
pub const EVENT_NOTICE_JOIN: u8 = 1;
pub const EVENT_NOTICE_LEAVE: u8 = 2;
pub const EVENT_NOTICE_DEATH: u8 = 3;
pub const EVENT_NOTICE_BED: u8 = 4;
pub const EVENT_NOTICE_TOOL_BROKE: u8 = 5;
pub const EVENT_NOTICE_RATE_LIMIT: u8 = 6;
pub const EVENT_NOTICE_SMELT: u8 = 7;

pub const MAX_CHAT_BYTES: usize = 64;
const CHAT_COOLDOWN_TICKS: u32 = 20;

/// Discrete world interaction validated authoritatively on the server.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, bitcode::Encode, bitcode::Decode)]
pub enum SandboxAction {
    #[default]
    None,
    PlaceBlock {
        wx: i32,
        wy: i32,
        wz: i32,
        block: u8,
    },
    /// One swing of a held break. `tool` is `0` (bare hands) or an owned tool item id.
    BreakBlock {
        wx: i32,
        wy: i32,
        wz: i32,
        tool: u8,
        /// Client-assigned id of one press of LMB; a new press never continues an old dig.
        hold: u16,
    },
    Craft {
        recipe_id: u16,
    },
    /// Opens the shared storage of the chest or grave at the position (replaces any other open chest).
    OpenChest {
        wx: i32,
        wy: i32,
        wz: i32,
        /// Client-chosen id echoed back on this session's `ChestSync` / `ChestClosed`.
        ticket: u16,
    },
    CloseChest,
    /// Moves `qty` of `item` between the open chest (`to_chest`: bag -> chest) and the bag.
    /// `rev` is the chest revision the client saw; a mismatch rejects the transfer as stale.
    ChestTransfer {
        wx: i32,
        wy: i32,
        wz: i32,
        item: u8,
        qty: u32,
        to_chest: bool,
        rev: u32,
    },
    Attack {
        weapon: u8,
        yaw_mrad: i16,
        pitch_mrad: i16,
    },
    ConsumeItem {
        item_id: u8,
    },
    HarvestCarcass {
        yaw_mrad: i16,
        pitch_mrad: i16,
    },
    /// Toggles a door (`DOOR_CLOSED` <-> `DOOR_OPEN`) and its stacked partner if present.
    ToggleDoor {
        wx: i32,
        wy: i32,
        wz: i32,
    },
    /// Smelts raw ore + wood/planks into an iron ingot (or 2 coconuts into provisions) at a furnace.
    Smelt {
        wx: i32,
        wy: i32,
        wz: i32,
    },
    /// Binds the player's personal respawn point to a placed `BlockId::BED`.
    SetBed {
        wx: i32,
        wy: i32,
        wz: i32,
    },
    /// Sends a short UTF-8 multiplayer chat message (rate-limited by server simulation ticks).
    SendChat {
        len: u8,
        bytes: [u8; MAX_CHAT_BYTES],
    },
}

/// Client → server per-tick input. Movement is continuous; `action` is executed at most once per
/// distinct `action_seq` so `session::PlayerInputs` repeat-on-jitter never duplicates actions.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, bitcode::Encode, bitcode::Decode)]
pub struct SandboxInput {
    pub move_x: i8,
    pub move_z: i8,
    pub buttons: u8,
    pub action_seq: u16,
    pub action: SandboxAction,
}

impl Wire for SandboxInput {}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum SandboxEvent {
    BlockChanged {
        wx: i32,
        wy: i32,
        wz: i32,
        block: u8,
        by: PlayerId,
    },
    Crafted {
        player: PlayerId,
        recipe_id: u16,
    },
    StructureCollapsed {
        wx: i32,
        wy: i32,
        wz: i32,
    },
    ChestOpened {
        player: PlayerId,
        wx: i32,
        wy: i32,
        wz: i32,
    },
    SettlementTierChanged {
        tier: u8,
        ships_anchored: u8,
    },
}

impl Wire for SandboxEvent {}

impl std::fmt::Display for SandboxEvent {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "{self:?}")
    }
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct RecipeSpec {
    pub id: u16,
    pub name: String,
    pub inputs: Vec<(u8, u32)>,
    pub output_block: u8,
    pub output_count: u32,
    pub requires_workbench: bool,
}

mod u64_text {
    use serde::{Deserialize, Deserializer, Serializer, de};

    pub fn serialize<S: Serializer>(value: &u64, serializer: S) -> Result<S::Ok, S::Error> {
        serializer.serialize_str(&value.to_string())
    }

    pub fn deserialize<'de, D: Deserializer<'de>>(deserializer: D) -> Result<u64, D::Error> {
        #[derive(Deserialize)]
        #[serde(untagged)]
        enum Repr {
            Text(String),
            Int(u64),
        }

        match Repr::deserialize(deserializer)? {
            Repr::Text(s) => {
                let trimmed = s.trim();
                if trimmed.is_empty() || !trimmed.bytes().all(|b| b.is_ascii_digit()) {
                    return Err(de::Error::custom(format!(
                        "expected non-negative decimal integer string, got {s:?}"
                    )));
                }
                trimmed.parse::<u64>().map_err(de::Error::custom)
            }
            Repr::Int(n) => Ok(n),
        }
    }
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
pub struct SandboxConfig {
    #[serde(with = "u64_text")]
    pub world_seed: u64,
    /// Percentage of legacy cave tunnel and cavern size (`0..=200`, `0` disables caves).
    pub cave_size_pct: u16,
    /// Percentage of legacy cave frequency across the world (`0..=100`, `0` disables caves).
    pub cave_density_pct: u16,
    /// Legacy alias kept for config compatibility; initial & dynamic streaming uses `view_radius_chunks`.
    pub world_radius_chunks: i32,
    /// Chebyshev chunk radius streamed around each player (clamped to `1..=6`).
    pub view_radius_chunks: i32,
    /// Maximum unseen `ChunkSnapshot` messages enqueued per player per tick (clamped to `1..=8`).
    pub max_chunks_per_tick: usize,
    pub move_speed: f32,
    pub jump_speed: f32,
    pub gravity: f32,
    pub reach_distance: f32,
    /// Valheim-style max hops from natural grounded terrain for player-placed blocks.
    pub max_support_distance: u8,
    pub max_hp: f32,
    pub max_stamina: f32,
    pub player_height: f32,
    #[serde(skip, default = "builtin_recipes")]
    pub recipes: Vec<RecipeSpec>,
    /// Loaded island generator preset; populated by the server boot path from `--map <path>`.
    #[serde(skip)]
    pub map: Option<Arc<SandboxMap>>,
}

impl Schema for SandboxConfig {}

const fn is_valid_item_id(id: u8) -> bool {
    matches!(
        id,
        1..=21
            | 23
            | ITEM_CUTLASS
            | ITEM_FLINTLOCK
            | ITEM_TOOL
            | ITEM_PROVISIONS
            | ITEM_SHOVEL
            | ITEM_PICKAXE
            | ITEM_IRON_INGOT
            | ITEM_LEATHER_ARMOR
            | ITEM_IRON_ARMOR
    )
}

fn check_positive(name: &str, v: f32) -> Result<(), String> {
    if v.is_finite() && v > 0.0 {
        Ok(())
    } else {
        Err(format!("{name} must be finite and > 0 (got {v})"))
    }
}

impl SandboxConfig {
    #[cfg(any(test, feature = "test-support"))]
    pub fn test_fixture() -> Self {
        let schema = config::settings::parse(SETTINGS_TOML).expect("parse sandbox settings.toml");
        let defaults = config::settings::defaults_table(&schema);
        let mut cfg: Self = toml::Value::Table(defaults)
            .try_into()
            .expect("deserialize SandboxConfig from settings.toml defaults");
        cfg.map = Some(SandboxMap::test_fixture());
        cfg.validate().expect("validate SandboxConfig test fixture");
        cfg
    }

    pub fn validate(&self) -> Result<(), String> {
        if self.map.is_none() {
            return Err("map: missing".into());
        }
        if self.cave_size_pct > 200 {
            return Err(format!(
                "cave_size_pct must be in 0..=200 (got {})",
                self.cave_size_pct
            ));
        }
        if self.cave_density_pct > 100 {
            return Err(format!(
                "cave_density_pct must be in 0..=100 (got {})",
                self.cave_density_pct
            ));
        }
        if !(0..=8).contains(&self.world_radius_chunks) {
            return Err(format!(
                "world_radius_chunks must be in 0..=8 (got {})",
                self.world_radius_chunks
            ));
        }
        if !(1..=6).contains(&self.view_radius_chunks) {
            return Err(format!(
                "view_radius_chunks must be in 1..=6 (got {})",
                self.view_radius_chunks
            ));
        }
        if !(1..=8).contains(&self.max_chunks_per_tick) {
            return Err(format!(
                "max_chunks_per_tick must be in 1..=8 (got {})",
                self.max_chunks_per_tick
            ));
        }
        check_positive("move_speed", self.move_speed)?;
        check_positive("jump_speed", self.jump_speed)?;
        check_positive("gravity", self.gravity)?;
        check_positive("reach_distance", self.reach_distance)?;
        if !(1..=16).contains(&self.max_support_distance) {
            return Err(format!(
                "max_support_distance must be in 1..=16 (got {})",
                self.max_support_distance
            ));
        }
        check_positive("max_hp", self.max_hp)?;
        if self.max_hp > 255.0 {
            return Err(format!("max_hp must be <= 255.0 (got {})", self.max_hp));
        }
        check_positive("max_stamina", self.max_stamina)?;
        if self.max_stamina > 255.0 {
            return Err(format!(
                "max_stamina must be <= 255.0 (got {})",
                self.max_stamina
            ));
        }
        if !(self.player_height.is_finite() && (0.5..=2.0).contains(&self.player_height)) {
            return Err(format!(
                "player_height must be in [0.5, 2.0] (got {})",
                self.player_height
            ));
        }

        if self.recipes.len() > 256 {
            return Err(format!(
                "recipes: at most 256 entries (got {})",
                self.recipes.len()
            ));
        }
        let mut seen_ids = BTreeSet::new();
        for (i, recipe) in self.recipes.iter().enumerate() {
            if !seen_ids.insert(recipe.id) {
                return Err(format!("recipes[{i}].id duplicate id {}", recipe.id));
            }
            if recipe.inputs.is_empty() {
                return Err(format!("recipes[{i}].inputs must not be empty"));
            }
            for (j, &(block_id, count)) in recipe.inputs.iter().enumerate() {
                if !is_valid_item_id(block_id) {
                    return Err(format!(
                        "recipes[{i}].inputs[{j}]: invalid block/item id {block_id}"
                    ));
                }
                if count == 0 {
                    return Err(format!("recipes[{i}].inputs[{j}]: count must be > 0"));
                }
            }
            if !is_valid_item_id(recipe.output_block) {
                return Err(format!(
                    "recipes[{i}].output_block: invalid block/item id {}",
                    recipe.output_block
                ));
            }
            if recipe.output_count == 0 {
                return Err(format!("recipes[{i}].output_count must be > 0"));
            }
        }
        Ok(())
    }
}

pub fn builtin_recipes() -> Vec<RecipeSpec> {
    vec![
        RecipeSpec {
            id: 0,
            name: "timber_wall".into(),
            inputs: vec![(BlockId::WOOD.0, 2)],
            output_block: BlockId::WALL.0,
            output_count: 1,
            requires_workbench: false,
        },
        RecipeSpec {
            id: 1,
            name: "workbench".into(),
            inputs: vec![(BlockId::WOOD.0, 4), (BlockId::STONE.0, 2)],
            output_block: BlockId::WORKBENCH.0,
            output_count: 1,
            requires_workbench: false,
        },
        RecipeSpec {
            id: 2,
            name: "planks".into(),
            inputs: vec![(BlockId::WOOD.0, 1)],
            output_block: BlockId::PLANKS.0,
            output_count: 4,
            requires_workbench: false,
        },
        RecipeSpec {
            id: 3,
            name: "torch".into(),
            inputs: vec![(BlockId::WOOD.0, 1), (BlockId::ORE.0, 1)],
            output_block: BlockId::TORCH.0,
            output_count: 4,
            requires_workbench: false,
        },
        RecipeSpec {
            id: 4,
            name: "palm_thatch".into(),
            inputs: vec![(BlockId::LEAVES.0, 2), (BlockId::WOOD.0, 1)],
            output_block: BlockId::THATCH.0,
            output_count: 4,
            requires_workbench: false,
        },
        RecipeSpec {
            id: 5,
            name: "canvas_sail".into(),
            inputs: vec![(BlockId::PLANKS.0, 2), (BlockId::LEAVES.0, 2)],
            output_block: BlockId::SAIL.0,
            output_count: 2,
            requires_workbench: true,
        },
        RecipeSpec {
            id: 6,
            name: "deck_cannon".into(),
            inputs: vec![(BlockId::STONE.0, 2), (BlockId::ORE.0, 3)],
            output_block: BlockId::CANNON.0,
            output_count: 1,
            requires_workbench: true,
        },
        RecipeSpec {
            id: 7,
            name: "salvage_tool".into(),
            inputs: vec![(BlockId::WOOD.0, 2), (BlockId::STONE.0, 2)],
            output_block: ITEM_TOOL,
            output_count: 1,
            requires_workbench: false,
        },
        RecipeSpec {
            id: 10,
            name: "salvage_shovel".into(),
            inputs: vec![(BlockId::WOOD.0, 2), (BlockId::STONE.0, 1)],
            output_block: ITEM_SHOVEL,
            output_count: 1,
            requires_workbench: false,
        },
        RecipeSpec {
            id: 11,
            name: "salvage_pickaxe".into(),
            inputs: vec![(BlockId::WOOD.0, 3)],
            output_block: ITEM_PICKAXE,
            output_count: 1,
            requires_workbench: false,
        },
        RecipeSpec {
            id: 8,
            name: "boarding_cutlass".into(),
            inputs: vec![(BlockId::WOOD.0, 1), (BlockId::ORE.0, 2)],
            output_block: ITEM_CUTLASS,
            output_count: 1,
            requires_workbench: true,
        },
        RecipeSpec {
            id: 9,
            name: "flintlock_pistol".into(),
            inputs: vec![(BlockId::PLANKS.0, 2), (BlockId::ORE.0, 3)],
            output_block: ITEM_FLINTLOCK,
            output_count: 1,
            requires_workbench: true,
        },
        RecipeSpec {
            id: 12,
            name: "stone_furnace".into(),
            inputs: vec![(BlockId::STONE.0, 6), (BlockId::ORE.0, 2)],
            output_block: BlockId::FURNACE.0,
            output_count: 1,
            requires_workbench: false,
        },
        RecipeSpec {
            id: 13,
            name: "wooden_door".into(),
            inputs: vec![(BlockId::PLANKS.0, 4)],
            output_block: BlockId::DOOR_CLOSED.0,
            output_count: 1,
            requires_workbench: false,
        },
        RecipeSpec {
            id: 14,
            name: "camp_bed".into(),
            inputs: vec![(BlockId::WOOD.0, 4), (BlockId::SAIL.0, 2)],
            output_block: BlockId::BED.0,
            output_count: 1,
            requires_workbench: false,
        },
        RecipeSpec {
            id: 15,
            name: "leather_armor".into(),
            inputs: vec![(ITEM_PROVISIONS, 2), (BlockId::LEAVES.0, 4)],
            output_block: ITEM_LEATHER_ARMOR,
            output_count: 1,
            requires_workbench: false,
        },
        RecipeSpec {
            id: 16,
            name: "iron_armor".into(),
            inputs: vec![(ITEM_IRON_INGOT, 4), (BlockId::SAIL.0, 2)],
            output_block: ITEM_IRON_ARMOR,
            output_count: 1,
            requires_workbench: true,
        },
    ]
}

/// Salvage shovel and pickaxe item ids (inventory-only, unused by the shared chunk module).
pub const ITEM_SHOVEL: u8 = 105;
pub const ITEM_PICKAXE: u8 = 106;

/// Max durability (uses before breaking) for each tool/weapon item.
pub const fn tool_max_durability(item: u8) -> Option<u16> {
    match item {
        ITEM_TOOL | ITEM_SHOVEL => Some(60),
        ITEM_PICKAXE | ITEM_FLINTLOCK => Some(80),
        ITEM_CUTLASS => Some(100),
        _ => None,
    }
}

/// Highest owned armor damage-reduction percentage (non-stacking).
pub fn armor_reduction_pct(inventory: &BTreeMap<u8, u32>) -> u8 {
    if inventory.get(&ITEM_IRON_ARMOR).copied().unwrap_or(0) > 0 {
        40
    } else if inventory.get(&ITEM_LEATHER_ARMOR).copied().unwrap_or(0) > 0 {
        20
    } else {
        0
    }
}

fn sanitize_display_name(raw: &str, pid: PlayerId) -> String {
    let cleaned: String = raw
        .chars()
        .filter(|c| !c.is_control())
        .take(24)
        .collect::<String>()
        .trim()
        .to_string();
    if cleaned.is_empty() {
        format!("Pirate #{}", pid.0)
    } else {
        cleaned
    }
}

fn sanitize_chat_text(bytes: &[u8; MAX_CHAT_BYTES], len: u8) -> Option<String> {
    let n = (len as usize).min(MAX_CHAT_BYTES);
    let raw = std::str::from_utf8(&bytes[..n]).ok()?;
    let cleaned: String = raw
        .chars()
        .filter(|c| !c.is_control())
        .collect::<String>()
        .trim()
        .to_string();
    if cleaned.is_empty() {
        None
    } else {
        Some(cleaned)
    }
}

pub type BlockPos = (i32, i32, i32);

/// Max ticks between fresh swings of one hold before progress is dropped (covers packet jitter).
const BREAK_GAP_TICKS: u32 = 4;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct DigProgress {
    pos: (i32, i32, i32),
    block: BlockId,
    tool: u8,
    hold: u16,
    last_tick: u32,
    ticks: u32,
}

/// Authoritative seconds to break `block` with `tool`; the matching tool is ~3x faster than hands.
pub fn break_seconds(block: BlockId, tool: u8) -> f32 {
    if !block.is_breakable() {
        return f32::INFINITY;
    }
    let (hand, matched) = match block {
        BlockId::DIRT | BlockId::GRASS | BlockId::SAND => (1.8, ITEM_SHOVEL),
        BlockId::STONE | BlockId::ORE | BlockId::CANNON => (5.0, ITEM_PICKAXE),
        BlockId::LEAVES | BlockId::COCONUT | BlockId::THATCH | BlockId::TORCH => return 0.8,
        _ => (3.0, ITEM_TOOL),
    };
    if tool == matched { hand / 3.0 } else { hand }
}

#[derive(Clone, Debug)]
pub struct Survivor {
    pub entity: EntityId,
    pub name: String,
    pub display_name: String,
    pub persist_profile: bool,
    pub hp: f32,
    pub stamina: f32,
    pub hunger: f32,
    pub alive: bool,
    pub sheltered: bool,
    pub vy: f32,
    pub peak_fall_vy: f32,
    pub on_ground: bool,
    pub yaw_byte: u8,
    pub equipped_weapon: u8,
    pub shot_seq: u8,
    pub attack_cooldown: u8,
    pub respawn_ticks: u16,
    pub spawn_protect_ticks: u16,
    pub debris_seq: u8,
    pub last_action_seq: u16,
    pub last_chat_tick: u32,
    /// Personal respawn bed block coordinate; verified on respawn.
    pub bed_pos: Option<BlockPos>,
    /// Remaining uses per owned tool/weapon item ID.
    pub tool_durability: BTreeMap<u8, u16>,
    /// Transient hold-to-break progress; never persisted or replicated.
    pub dig: Option<DigProgress>,
    /// Chest this player currently views; transient, never persisted.
    pub open_chest: Option<BlockPos>,
    /// Ticket of the latest open request; echoed so clients can drop stale chest messages.
    pub chest_ticket: u16,
    /// Last vitals tuple sent to this player so `PlayerVitals` is only pushed on change.
    last_vitals_sent: Option<VitalsKey>,
    pub inventory: BTreeMap<u8, u32>,
}

type VitalsKey = (u8, u8, bool, Vec<(u8, u16, u16)>);

#[derive(Clone, Debug)]
pub struct NpcActor {
    pub entity: EntityId,
    pub kind: u8,
    pub team: u8,
    pub home: Vec3,
    pub patrol_radius: f32,
    pub hp: f32,
    pub max_hp: f32,
    pub alive: bool,
    pub carcass_ticks: u16,
    pub respawn_ticks: u16,
    pub attack_cooldown: u8,
    pub phase: u16,
    pub yaw_byte: u8,
    pub weapon: u8,
    pub shot_seq: u8,
}

pub struct SandboxState {
    pub chunks: ChunkWorld,
    pub players: BTreeMap<PlayerId, Survivor>,
    pub npcs: BTreeMap<u16, NpcActor>,
    pub saved_players: BTreeMap<String, SavedPlayer>,
    /// Persistent chest contents by coordinate; an empty entry means looted, never refilled.
    pub chests: ChestMap,
    chest_revs: BTreeMap<BlockPos, u32>,
    pub known_chunks: BTreeMap<PlayerId, BTreeSet<ChunkCoord>>,
    pub tick_counter: u32,
    pub weather: u8,
    pub wind_pct: u8,
    pub settlement_tier: u8,
    pub ships_anchored: u8,
    pub harbor_pts: u16,
    pub shipyard_pts: u16,
    pub town_pts: u16,
    world_entities_dirty: bool,
    view_radius_chunks: i32,
    max_chunks_per_tick: usize,
    max_hp: f32,
    max_stamina: f32,
    player_height: f32,
    pending_payloads: BTreeMap<PlayerId, Vec<Vec<u8>>>,
}

impl SandboxState {
    /// Builds an atomic save snapshot containing only dirty chunks and player states
    /// (merging currently online players over offline `saved_players`).
    pub fn to_world_save(&self, world: &World) -> WorldSave {
        let mut saved_players = self.saved_players.clone();
        for s in self.players.values() {
            if s.persist_profile
                && let Some(ent) = world.get(s.entity)
            {
                saved_players.insert(
                    s.name.clone(),
                    SavedPlayer {
                        position: [ent.position.x, ent.position.y, ent.position.z],
                        hp: s.hp,
                        stamina: s.stamina,
                        hunger: s.hunger,
                        bed_pos: s.bed_pos,
                        tool_durability: s.tool_durability.clone(),
                        inventory: s.inventory.clone(),
                    },
                );
            }
        }
        WorldSave {
            schema_version: WorldSave::SCHEMA_VERSION,
            map_hash: self.chunks.map().map_or(0, SandboxMap::content_hash),
            world_seed: self.chunks.world_seed,
            dirty_chunks: self.chunks.dirty_chunks(),
            saved_players,
            chests: self.chests.clone(),
        }
    }

    /// Saves dirty chunks and player states off the tick loop using atomic temp-file + rename.
    pub fn save_to_file(&self, world: &World, path: &Path) -> Result<(), ChunkError> {
        self.to_world_save(world).save_to_file(path)
    }

    fn apply_world_save(&mut self, save: WorldSave) -> Result<(), ChunkError> {
        let Some(map) = self.chunks.map() else {
            return Err(ChunkError::MissingMap);
        };
        let expected_hash = map.content_hash();
        if save.map_hash != expected_hash {
            return Err(ChunkError::MapHashMismatch {
                saved: save.map_hash,
                expected: expected_hash,
            });
        }
        let expected_seed = self.chunks.world_seed;
        if save.world_seed != expected_seed {
            return Err(ChunkError::WorldSeedMismatch {
                saved: save.world_seed,
                expected: expected_seed,
            });
        }
        self.chunks.load_saved_chunks(&save.dirty_chunks)?;
        self.saved_players = save.saved_players;
        self.chests = save.chests;
        self.chest_revs.clear();
        self.recompute_settlement();
        self.world_entities_dirty = true;
        Ok(())
    }

    /// Restores dirty chunks and saved players from raw encoded `WorldSave` bytes.
    pub fn restore_from_bytes(&mut self, bytes: &[u8]) -> Result<(), ChunkError> {
        let save = WorldSave::decode(bytes)?;
        self.apply_world_save(save)
    }

    /// Restores dirty chunks and saved player states from disk.
    pub fn load_from_file(&mut self, path: &Path) -> Result<(), ChunkError> {
        let save = WorldSave::load_from_file(path)?;
        self.apply_world_save(save)
    }

    pub fn recompute_settlement(&mut self) -> bool {
        let (harbor, shipyard, town) = self.chunks.settlement_points();
        let (tier, ships) = if harbor >= 14 && shipyard >= 8 && town >= 22 {
            (4, 3)
        } else if harbor >= 10 && town >= 12 {
            (3, 2)
        } else if harbor >= 10 && shipyard >= 4 {
            (2, 2)
        } else if harbor >= 6 {
            (1, 1)
        } else {
            (0, 0)
        };
        let tier_changed = tier != self.settlement_tier;
        self.harbor_pts = harbor;
        self.shipyard_pts = shipyard;
        self.town_pts = town;
        self.settlement_tier = tier;
        self.ships_anchored = ships;
        if tier_changed {
            self.world_entities_dirty = true;
        }
        tier_changed
    }

    /// Resets per-player chunk streaming after a reconnect while preserving `last_action_seq`
    /// so retried actions are re-acked rather than applied twice.
    pub fn reset_player_stream(&mut self, pid: PlayerId) {
        self.known_chunks.insert(pid, BTreeSet::new());
        self.pending_payloads.insert(pid, Vec::new());
        if let Some(s) = self.players.get_mut(&pid) {
            s.last_vitals_sent = None;
        }
        self.enqueue_inventory_sync(pid);
        self.enqueue_island_state(pid);
        self.enqueue_vitals_if_changed(pid);
        self.enqueue_roster(pid);
    }

    fn enqueue_msg(&mut self, pid: PlayerId, msg: &WorldMsg) {
        self.pending_payloads
            .entry(pid)
            .or_default()
            .push(msg.encode());
    }

    fn enqueue_vitals_if_changed(&mut self, pid: PlayerId) {
        let Some(s) = self.players.get(&pid) else {
            return;
        };
        let hunger_pct = s.hunger.clamp(0.0, 100.0).round() as u8;
        let armor_pct = armor_reduction_pct(&s.inventory);
        let has_bed = s.bed_pos.is_some();
        let mut durability = Vec::new();
        for (&item, &qty) in &s.inventory {
            if qty > 0
                && let Some(max_d) = tool_max_durability(item)
            {
                let cur = s
                    .tool_durability
                    .get(&item)
                    .copied()
                    .unwrap_or(max_d)
                    .min(max_d);
                durability.push((item, cur, max_d));
            }
        }
        let snapshot = (hunger_pct, armor_pct, has_bed, durability.clone());
        if s.last_vitals_sent.as_ref() == Some(&snapshot) {
            return;
        }
        if let Some(s_mut) = self.players.get_mut(&pid) {
            s_mut.last_vitals_sent = Some(snapshot);
        }
        self.enqueue_msg(
            pid,
            &WorldMsg::PlayerVitals {
                hunger: hunger_pct,
                armor_pct,
                bed_set: has_bed,
                durabilities: durability,
            },
        );
    }

    fn build_roster_msg(&self) -> WorldMsg {
        let players = self
            .players
            .iter()
            .map(|(pid, s)| (pid.0, s.display_name.clone()))
            .collect();
        WorldMsg::PlayerRoster { players }
    }

    fn enqueue_roster(&mut self, pid: PlayerId) {
        let msg = self.build_roster_msg();
        self.enqueue_msg(pid, &msg);
    }

    fn broadcast_roster(&mut self) {
        let msg = self.build_roster_msg();
        let pids: Vec<PlayerId> = self.players.keys().copied().collect();
        for pid in pids {
            self.enqueue_msg(pid, &msg);
        }
    }

    fn broadcast_chat(&mut self, from_pid: PlayerId, sender: String, text: String) {
        let msg = WorldMsg::ChatMessage {
            sender_id: from_pid.0,
            sender_name: sender,
            text,
        };
        let pids: Vec<PlayerId> = self.players.keys().copied().collect();
        for pid in pids {
            self.enqueue_msg(pid, &msg);
        }
    }

    fn enqueue_event_notice(&mut self, pid: PlayerId, kind: u8, text: impl Into<String>) {
        self.enqueue_msg(
            pid,
            &WorldMsg::EventNotice {
                kind,
                text: text.into(),
            },
        );
    }

    fn broadcast_event_notice(&mut self, kind: u8, text: impl Into<String>) {
        let msg = WorldMsg::EventNotice {
            kind,
            text: text.into(),
        };
        let pids: Vec<PlayerId> = self.players.keys().copied().collect();
        for pid in pids {
            self.enqueue_msg(pid, &msg);
        }
    }

    fn enqueue_island_state(&mut self, pid: PlayerId) {
        let (sheltered, debris_seq) = self
            .players
            .get(&pid)
            .map_or((false, 0), |s| (s.sheltered, s.debris_seq));
        let msg = WorldMsg::IslandState {
            weather: self.weather,
            wind_pct: self.wind_pct,
            settlement_tier: self.settlement_tier,
            ships_anchored: self.ships_anchored,
            harbor_pts: self.harbor_pts,
            shipyard_pts: self.shipyard_pts,
            town_pts: self.town_pts,
            sheltered,
            time_permille: island_time_permille(self.tick_counter),
            debris_seq,
        };
        self.enqueue_msg(pid, &msg);
    }

    fn broadcast_island_state(&mut self) {
        let pids: Vec<PlayerId> = self.players.keys().copied().collect();
        for pid in pids {
            self.enqueue_island_state(pid);
        }
    }

    fn enqueue_inventory_sync(&mut self, pid: PlayerId) {
        let Some(items) = self.players.get(&pid).map(|s| {
            s.inventory
                .iter()
                .map(|(&k, &v)| (k, v))
                .collect::<Vec<_>>()
        }) else {
            return;
        };
        self.enqueue_msg(pid, &WorldMsg::InventorySync { items });
    }

    fn enqueue_chest_sync(&mut self, pid: PlayerId, pos: BlockPos) {
        let items = self
            .chests
            .get(&pos)
            .map(|c| c.iter().map(|(&k, &v)| (k, v)).collect())
            .unwrap_or_default();
        let rev = self.chest_revs.get(&pos).copied().unwrap_or(0);
        let ticket = self.players.get(&pid).map_or(0, |s| s.chest_ticket);
        self.enqueue_msg(
            pid,
            &WorldMsg::ChestSync {
                pos,
                rev,
                ticket,
                items,
            },
        );
    }

    fn chest_viewers(&self, pos: BlockPos) -> usize {
        self.players
            .values()
            .filter(|s| s.open_chest == Some(pos))
            .count()
    }

    fn broadcast_chest_lid(&mut self, pos: BlockPos, open: bool) {
        if let Some((coord, ..)) = world_to_chunk(pos.0, pos.1, pos.2) {
            self.broadcast_block_delta(coord, &WorldMsg::ChestLid { pos, open });
        }
    }

    /// Single place that changes a viewer's chest: the first viewer opens the lid for nearby
    /// clients and the last one closes it.
    fn set_open_chest(&mut self, pid: PlayerId, new: Option<BlockPos>) {
        let Some(s) = self.players.get_mut(&pid) else {
            return;
        };
        let old = std::mem::replace(&mut s.open_chest, new);
        if old == new {
            return;
        }
        if let Some(pos) = old
            && self.chest_viewers(pos) == 0
        {
            self.broadcast_chest_lid(pos, false);
        }
        if let Some(pos) = new
            && self.chest_viewers(pos) == 1
        {
            self.broadcast_chest_lid(pos, true);
        }
    }

    /// Clears the player's open chest and tells the client; always replies so a rejected open
    /// also clears the client's pending target.
    fn close_chest(&mut self, pid: PlayerId) {
        if let Some(ticket) = self.players.get(&pid).map(|s| s.chest_ticket) {
            self.set_open_chest(pid, None);
            self.enqueue_msg(pid, &WorldMsg::ChestClosed { ticket });
        }
    }

    fn broadcast_block_delta(&mut self, coord: ChunkCoord, msg: &WorldMsg) {
        let bytes = msg.encode();
        for (&pid, known) in &self.known_chunks {
            if known.contains(&coord) {
                self.pending_payloads
                    .entry(pid)
                    .or_default()
                    .push(bytes.clone());
            }
        }
    }

    fn stream_chunks_for_player(&mut self, pid: PlayerId, center: ChunkCoord) {
        let view = self.view_radius_chunks;
        let unload = view + 1;

        let known = self.known_chunks.entry(pid).or_default();
        known.retain(|c| c.chebyshev_dist(center) <= unload);

        let mut missing = Vec::new();
        for dz in -view..=view {
            for dx in -view..=view {
                let coord = ChunkCoord {
                    cx: center.cx + dx,
                    cz: center.cz + dz,
                };
                if !known.contains(&coord) {
                    missing.push(coord);
                }
            }
        }
        missing.sort_by_key(|&c| (c.dist_sq(center), c));

        let budget = self.max_chunks_per_tick;
        let mut to_send = Vec::with_capacity(budget.min(missing.len()));
        for coord in missing.into_iter().take(budget) {
            self.chunks.ensure_chunk(coord);
            if let Some(snap) = self.chunks.chunk_snapshot(coord) {
                to_send.push((coord, snap.encode()));
            }
        }
        let open_lids: BTreeSet<BlockPos> =
            self.players.values().filter_map(|s| s.open_chest).collect();
        let known = self.known_chunks.entry(pid).or_default();
        let queue = self.pending_payloads.entry(pid).or_default();
        for (coord, bytes) in to_send {
            known.insert(coord);
            queue.push(bytes);
            // Late joiners and returning viewers learn about lids already open in the chunk.
            for &pos in &open_lids {
                if world_to_chunk(pos.0, pos.1, pos.2).is_some_and(|(c, ..)| c == coord) {
                    queue.push(WorldMsg::ChestLid { pos, open: true }.encode());
                }
            }
        }
    }
}

fn pos_to_chunk(pos: Vec3) -> ChunkCoord {
    let size = CHUNK_SIZE as i32;
    ChunkCoord {
        cx: (pos.x.floor() as i32).div_euclid(size),
        cz: (pos.z.floor() as i32).div_euclid(size),
    }
}

pub struct SandboxRules;

pub const RULES_VERSION: u16 = 9;

impl GameRules for SandboxRules {
    const VERSION: u16 = RULES_VERSION;

    type Input = SandboxInput;
    type Event = SandboxEvent;
    type Config = SandboxConfig;
    type State = SandboxState;

    fn init(_map: &MapData, cfg: &Self::Config, _world: &mut World) -> Self::State {
        let view_radius = cfg.view_radius_chunks.clamp(1, 6);
        let max_chunks = cfg.max_chunks_per_tick.clamp(1, 8);
        let caves = chunks::CaveConfig {
            size_pct: cfg.cave_size_pct,
            density_pct: cfg.cave_density_pct,
        };
        SandboxState {
            chunks: match &cfg.map {
                Some(m) => ChunkWorld::empty_with_map(cfg.world_seed, m.clone()).with_caves(caves),
                None => ChunkWorld::empty(cfg.world_seed).with_caves(caves),
            },
            players: BTreeMap::new(),
            npcs: BTreeMap::new(),
            saved_players: BTreeMap::new(),
            chests: ChestMap::new(),
            chest_revs: BTreeMap::new(),
            known_chunks: BTreeMap::new(),
            tick_counter: 0,
            weather: WEATHER_CLEAR,
            wind_pct: 12,
            settlement_tier: 0,
            ships_anchored: 0,
            harbor_pts: 0,
            shipyard_pts: 0,
            town_pts: 0,
            world_entities_dirty: true,
            view_radius_chunks: view_radius,
            max_chunks_per_tick: max_chunks,
            max_hp: cfg.max_hp.max(1.0),
            max_stamina: cfg.max_stamina.max(1.0),
            player_height: cfg.player_height,
            pending_payloads: BTreeMap::new(),
        }
    }

    fn sanitize(input: &mut Self::Input, cfg: &Self::Config) {
        input.buttons &= BTN_JUMP;
        match input.action {
            SandboxAction::None => {}
            SandboxAction::PlaceBlock { wy, block, .. } => {
                if !(0..CHUNK_HEIGHT as i32).contains(&wy) || !BlockId(block).is_placeable() {
                    input.action = SandboxAction::None;
                }
            }
            SandboxAction::BreakBlock { wy, tool, .. } => {
                if !(0..CHUNK_HEIGHT as i32).contains(&wy)
                    || !matches!(tool, 0 | ITEM_TOOL | ITEM_SHOVEL | ITEM_PICKAXE)
                {
                    input.action = SandboxAction::None;
                }
            }
            SandboxAction::OpenChest { wy, .. } => {
                if !(0..CHUNK_HEIGHT as i32).contains(&wy) {
                    input.action = SandboxAction::None;
                }
            }
            SandboxAction::ChestTransfer { wy, item, qty, .. } => {
                if !(0..CHUNK_HEIGHT as i32).contains(&wy) || item == 0 || qty == 0 {
                    input.action = SandboxAction::None;
                }
            }
            SandboxAction::CloseChest => {}
            SandboxAction::Craft { recipe_id } => {
                if !cfg.recipes.iter().any(|r| r.id == recipe_id) {
                    input.action = SandboxAction::None;
                }
            }
            SandboxAction::Attack { weapon, .. } => {
                if !matches!(weapon, 0 | ITEM_CUTLASS | ITEM_FLINTLOCK | ITEM_TOOL) {
                    input.action = SandboxAction::None;
                }
            }
            SandboxAction::ConsumeItem { item_id } => {
                if item_id != BlockId::COCONUT.0 && item_id != ITEM_PROVISIONS {
                    input.action = SandboxAction::None;
                }
            }
            SandboxAction::HarvestCarcass { .. } => {}
            SandboxAction::ToggleDoor { wy, .. }
            | SandboxAction::Smelt { wy, .. }
            | SandboxAction::SetBed { wy, .. } => {
                if !(0..CHUNK_HEIGHT as i32).contains(&wy) {
                    input.action = SandboxAction::None;
                }
            }
            SandboxAction::SendChat { len, .. } => {
                if len == 0 || (len as usize) > MAX_CHAT_BYTES {
                    input.action = SandboxAction::None;
                }
            }
        }
    }

    fn on_join(st: &mut Self::State, world: &mut World, p: PlayerId, data: &JoinData) {
        let Some(map) = st.chunks.map().cloned() else {
            return;
        };
        let name_already_online =
            !data.name.is_empty() && st.players.values().any(|s| s.name == data.name);
        let restored = if !data.name.is_empty() && !name_already_online {
            st.saved_players.get(&data.name).cloned()
        } else {
            None
        };

        let (spawn_pos, hp, stamina, hunger, bed_pos, tool_durability, inventory) =
            if let Some(saved) = restored {
                let mut pos = Vec3::from_array(saved.position);
                if !pos.is_finite() {
                    pos = Vec3::from_array(map.player_spawn.fallback_pos);
                }
                let center = pos_to_chunk(pos);
                st.chunks.ensure_radius(center, 1);
                let foot_y = pos.y.floor() as i32;
                if !(0..CHUNK_HEIGHT as i32 - 1).contains(&foot_y)
                    || is_body_blocked(&st.chunks, pos.x, pos.y, pos.z, st.player_height)
                {
                    pos.y = st
                        .chunks
                        .surface_y(pos.x.floor() as i32, pos.z.floor() as i32);
                }
                let hp = if saved.hp.is_finite() && saved.hp > 0.0 {
                    saved.hp.min(st.max_hp)
                } else {
                    st.max_hp
                };
                let stamina = if saved.stamina.is_finite() && saved.stamina >= 0.0 {
                    saved.stamina.min(st.max_stamina)
                } else {
                    st.max_stamina
                };
                let hunger = if saved.hunger.is_finite() {
                    saved.hunger.clamp(0.0, 100.0)
                } else {
                    100.0
                };
                (
                    pos,
                    hp,
                    stamina,
                    hunger,
                    saved.bed_pos,
                    saved.tool_durability,
                    saved.inventory,
                )
            } else {
                let slot = (p.0.wrapping_sub(1)) as i32;
                let spawn_x = map.player_spawn.origin[0] + slot * map.player_spawn.slot_step[0];
                let spawn_z = map.player_spawn.origin[1] + slot * map.player_spawn.slot_step[1];
                let center = pos_to_chunk(Vec3::new(spawn_x as f32, 0.0, spawn_z as f32));
                st.chunks.ensure_radius(center, 1);
                let spawn_y = st.chunks.surface_y(spawn_x, spawn_z);
                (
                    Vec3::new(spawn_x as f32 + 0.5, spawn_y, spawn_z as f32 + 0.5),
                    st.max_hp,
                    st.max_stamina,
                    100.0,
                    None,
                    BTreeMap::new(),
                    BTreeMap::from([
                        (BlockId::WOOD.0, 8),
                        (BlockId::STONE.0, 4),
                        (BlockId::COCONUT.0, 2),
                    ]),
                )
            };

        let entity = world.spawn(Entity {
            position: spawn_pos,
            velocity: Vec3::ZERO,
            rotation: Quat::IDENTITY,
            owner: Some(p),
            replication: Replication::REPLICATED,
        });

        let display_name = sanitize_display_name(&data.name, p);
        let sheltered = is_player_sheltered(&st.chunks, spawn_pos);
        st.players.insert(
            p,
            Survivor {
                entity,
                name: data.name.clone(),
                display_name: display_name.clone(),
                persist_profile: !data.name.is_empty() && !name_already_online,
                hp,
                stamina,
                hunger,
                alive: true,
                sheltered,
                vy: 0.0,
                peak_fall_vy: 0.0,
                on_ground: true,
                yaw_byte: yaw_to_byte(map.player_spawn.initial_yaw),
                equipped_weapon: 0,
                shot_seq: 0,
                attack_cooldown: 0,
                respawn_ticks: 0,
                spawn_protect_ticks: 100,
                debris_seq: 0,
                last_action_seq: 0,
                last_chat_tick: 0,
                bed_pos,
                tool_durability,
                dig: None,
                open_chest: None,
                chest_ticket: 0,
                last_vitals_sent: None,
                inventory,
            },
        );
        st.known_chunks.insert(p, BTreeSet::new());
        st.pending_payloads.insert(p, Vec::new());

        st.enqueue_inventory_sync(p);
        st.enqueue_island_state(p);
        st.enqueue_vitals_if_changed(p);
        st.stream_chunks_for_player(p, pos_to_chunk(spawn_pos));
        st.broadcast_roster();
        st.broadcast_event_notice(
            EVENT_NOTICE_JOIN,
            format!("{display_name} landed on the island"),
        );
    }

    fn on_leave(st: &mut Self::State, world: &mut World, p: PlayerId) {
        st.set_open_chest(p, None);
        if let Some(survivor) = st.players.remove(&p) {
            let display_name = survivor.display_name.clone();
            if survivor.persist_profile
                && let Some(ent) = world.get(survivor.entity)
            {
                st.saved_players.insert(
                    survivor.name,
                    SavedPlayer {
                        position: [ent.position.x, ent.position.y, ent.position.z],
                        hp: survivor.hp,
                        stamina: survivor.stamina,
                        hunger: survivor.hunger,
                        bed_pos: survivor.bed_pos,
                        tool_durability: survivor.tool_durability,
                        inventory: survivor.inventory,
                    },
                );
            }
            world.despawn(survivor.entity);
            st.broadcast_roster();
            st.broadcast_event_notice(
                EVENT_NOTICE_LEAVE,
                format!("{display_name} left the island"),
            );
        }
        st.known_chunks.remove(&p);
        st.pending_payloads.remove(&p);
    }

    fn step(st: &mut Self::State, ctx: &mut StepCtx<'_, Self>, cfg: &Self::Config) {
        if st.chunks.map().is_none() {
            return;
        }
        st.tick_counter = st.tick_counter.wrapping_add(1);
        let prev_weather = st.weather;
        step_weather(st);
        if st.world_entities_dirty {
            reconcile_world_entities(st, ctx.world);
        }

        let player_ids: Vec<PlayerId> = st.players.keys().copied().collect();
        let mut active_centers = Vec::with_capacity(player_ids.len());
        for pid in &player_ids {
            let pid = *pid;
            let input = ctx.inputs.get(&pid).copied().unwrap_or_default();
            if let Some(pos) = st
                .players
                .get(&pid)
                .and_then(|s| ctx.world.get(s.entity))
                .map(|e| e.position)
            {
                st.chunks.ensure_radius(pos_to_chunk(pos), 1);
            }
            let prev_debris = st.players.get(&pid).map_or(0, |s| s.debris_seq);
            step_player_status_and_movement(st, ctx.world, pid, input, ctx.dt, cfg);
            if st
                .players
                .get(&pid)
                .is_some_and(|s| s.debris_seq != prev_debris)
            {
                st.enqueue_island_state(pid);
            }
            let is_alive = st.players.get(&pid).is_some_and(|s| s.alive);
            let viewing = st.players.get(&pid).and_then(|s| s.open_chest);
            if let Some(chest) = viewing {
                let pos = st
                    .players
                    .get(&pid)
                    .and_then(|s| ctx.world.get(s.entity))
                    .map(|e| e.position);
                // Slack over `reach_distance` so walking jitter at the edge does not flicker.
                if !is_alive
                    || !pos.is_some_and(|p| chest_in_reach(st, chest, p, cfg.reach_distance + 1.0))
                {
                    st.close_chest(pid);
                }
            }
            // Death or a neutral (no-action) input tick is the release barrier of a hold.
            if (!is_alive || matches!(input.action, SandboxAction::None))
                && let Some(s) = st.players.get_mut(&pid)
            {
                s.dig = None;
            }
            if !matches!(input.action, SandboxAction::None) && input.action_seq != 0 {
                let last_seq = st.players.get(&pid).map(|s| s.last_action_seq);
                if let Some(last) = last_seq {
                    if is_newer_seq(input.action_seq, last) {
                        if let Some(s) = st.players.get_mut(&pid) {
                            s.last_action_seq = input.action_seq;
                        }
                        let is_swing = matches!(input.action, SandboxAction::BreakBlock { .. });
                        if !is_swing && let Some(s) = st.players.get_mut(&pid) {
                            s.dig = None;
                        }
                        if is_alive {
                            apply_action(st, ctx, pid, input.action, cfg);
                        }
                        // Held swings are fire-and-forget: no reliable ack flood.
                        if !is_swing {
                            st.enqueue_msg(
                                pid,
                                &WorldMsg::ActionAck {
                                    seq: input.action_seq,
                                },
                            );
                        }
                    } else if input.action_seq == last
                        && !matches!(input.action, SandboxAction::BreakBlock { .. })
                    {
                        st.enqueue_msg(
                            pid,
                            &WorldMsg::ActionAck {
                                seq: input.action_seq,
                            },
                        );
                    }
                }
            }
            if let Some(pos) = st
                .players
                .get(&pid)
                .and_then(|s| ctx.world.get(s.entity))
                .map(|e| e.position)
            {
                let center = pos_to_chunk(pos);
                st.stream_chunks_for_player(pid, center);
                active_centers.push(center);
            }
        }

        step_npcs(st, ctx.world, ctx.dt);
        for pid in &player_ids {
            st.enqueue_vitals_if_changed(*pid);
        }

        if st.weather != prev_weather || st.tick_counter.is_multiple_of(20) {
            st.broadcast_island_state();
        }
        if !active_centers.is_empty() {
            st.chunks
                .unload_distant_chunks(&active_centers, st.view_radius_chunks + 1);
        }
    }

    /// Layout (24 bytes LE, pinned with `sdk-godot` & `sdk-unity`):
    /// `x: f32, y: f32, z: f32, owner: u32, hp: u8, stamina: u8, flags: u8, kind: u8, yaw_byte: u8, weapon: u8, shot_seq: u8, team: u8`
    fn write_entity(st: &Self::State, world: &World, e: EntityId, w: &mut FieldWriter) {
        let Some(ent) = world.get(e) else {
            return;
        };
        w.write_f32(ent.position.x);
        w.write_f32(ent.position.y);
        w.write_f32(ent.position.z);
        if let Some((&pid, s)) = st.players.iter().find(|(_, s)| s.entity == e) {
            w.write_u32(pid.0);
            w.write_u8(s.hp.clamp(0.0, 255.0).round() as u8);
            w.write_u8(s.stamina.clamp(0.0, 255.0).round() as u8);
            let flags = u8::from(s.alive) | (u8::from(s.sheltered) << 1);
            w.write_u8(flags);
            w.write_u8(ENTITY_PLAYER);
            w.write_u8(s.yaw_byte);
            w.write_u8(s.equipped_weapon);
            w.write_u8(s.shot_seq);
            w.write_u8(TEAM_NASSAU);
        } else if let Some(npc) = st.npcs.values().find(|n| n.entity == e) {
            w.write_u32(0);
            w.write_u8(npc.hp.clamp(0.0, 255.0).round() as u8);
            w.write_u8(100);
            let flags = u8::from(npc.alive)
                | (if !npc.alive && npc.carcass_ticks > 0 {
                    FLAG_CARCASS
                } else {
                    0
                });
            w.write_u8(flags);
            w.write_u8(npc.kind);
            w.write_u8(npc.yaw_byte);
            w.write_u8(npc.weapon);
            w.write_u8(npc.shot_seq);
            w.write_u8(npc.team);
        } else {
            w.write_u32(0);
            w.write_u8(0);
            w.write_u8(0);
            w.write_u8(0);
            w.write_u8(0);
            w.write_u8(0);
            w.write_u8(0);
            w.write_u8(0);
            w.write_u8(0);
        }
    }

    fn drain_client_payloads(st: &mut Self::State, p: PlayerId) -> Vec<Vec<u8>> {
        st.pending_payloads
            .get_mut(&p)
            .map(std::mem::take)
            .unwrap_or_default()
    }

    fn on_reconnect(st: &mut Self::State, p: PlayerId) {
        st.reset_player_stream(p);
    }

    fn snapshot_state(st: &Self::State, world: &World) -> Option<Vec<u8>> {
        Some(st.to_world_save(world).encode())
    }

    fn restore_state(st: &mut Self::State, bytes: &[u8]) -> Result<(), String> {
        st.restore_from_bytes(bytes).map_err(|e| e.to_string())
    }
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct EntityFields {
    pub x: f32,
    pub y: f32,
    pub z: f32,
    pub owner: u32,
    pub hp: f32,
    pub stamina: f32,
    pub alive: bool,
    pub sheltered: bool,
    pub carcass: bool,
    pub kind: u8,
    pub yaw: f32,
    pub weapon: u8,
    pub shot_seq: u8,
    pub team: u8,
}

pub fn read_entity(r: &mut sim::FieldReader<'_>) -> Option<EntityFields> {
    let x = r.read_f32()?;
    let y = r.read_f32()?;
    let z = r.read_f32()?;
    let owner = r.read_u32()?;
    let hp = f32::from(r.read_u8()?);
    let stamina = f32::from(r.read_u8()?);
    let flags = r.read_u8()?;
    let kind = r.read_u8()?;
    let yaw_byte = r.read_u8()?;
    let weapon = r.read_u8()?;
    let shot_seq = r.read_u8()?;
    let team = r.read_u8()?;
    Some(EntityFields {
        x,
        y,
        z,
        owner,
        hp,
        stamina,
        alive: (flags & FLAG_ALIVE) != 0,
        sheltered: (flags & FLAG_SHELTERED) != 0,
        carcass: (flags & FLAG_CARCASS) != 0,
        kind,
        yaw: byte_to_yaw(yaw_byte),
        weapon,
        shot_seq,
        team,
    })
}

fn yaw_to_byte(yaw: f32) -> u8 {
    let wrapped = yaw.rem_euclid(std::f32::consts::TAU);
    ((wrapped / std::f32::consts::TAU) * 256.0).floor() as u8
}

fn byte_to_yaw(b: u8) -> f32 {
    (f32::from(b) / 256.0) * std::f32::consts::TAU
}

fn is_newer_seq(seq: u16, last: u16) -> bool {
    let diff = seq.wrapping_sub(last);
    diff > 0 && diff < 32_768
}

fn is_player_sheltered(chunks: &ChunkWorld, pos: Vec3) -> bool {
    let bx = pos.x.floor() as i32;
    let by = pos.y.floor() as i32;
    let bz = pos.z.floor() as i32;
    let is_cover = |blk: BlockId| blk.is_solid() && blk != BlockId::LEAVES;
    if (2..=7).any(|dy| is_cover(chunks.get_block(bx, by + dy, bz))) {
        return true;
    }
    // 4-walled enclosure (open-top windbreak/fort) protects against horizontal storm debris.
    [(1, 0), (-1, 0), (0, 1), (0, -1)]
        .into_iter()
        .all(|(dx, dz)| {
            (1..=4).any(|d| is_cover(chunks.get_block(bx + dx * d, by + 1, bz + dz * d)))
        })
}

fn step_weather(st: &mut SandboxState) {
    let tp = island_time_permille(st.tick_counter);
    let (weather, wind_pct) = if !is_island_night(tp) {
        if (920..955).contains(&tp) {
            (WEATHER_CLEARING, 20)
        } else {
            (WEATHER_CLEAR, 14)
        }
    } else if tp < 735 {
        let pct = 28 + (((tp - 680) * 40) / 55) as u8;
        (WEATHER_SQUALL, pct)
    } else if tp < 885 {
        (WEATHER_HURRICANE, 95)
    } else {
        (WEATHER_CLEARING, 22)
    };
    let ended_hurricane = st.weather == WEATHER_HURRICANE && weather == WEATHER_CLEARING;
    st.weather = weather;
    st.wind_pct = wind_pct;

    // Wash up a shipwreck flotsam chest on a preset sandbar spot after a nocturnal hurricane passes.
    if ended_hurricane && let Some(map) = st.chunks.map().cloned() {
        for &[wx, wy, wz] in &map.flotsam_spots {
            if st.chunks.is_within_bounds(wx, wy, wz)
                && !st.chests.contains_key(&(wx, wy, wz))
                && st.chunks.get_block(wx, wy, wz) == BlockId::AIR
                && let Some(delta) = st.chunks.set_block(wx, wy, wz, BlockId::CHEST, false)
            {
                if let Some((coord, _, _, _)) = world_to_chunk(wx, wy, wz) {
                    st.broadcast_block_delta(coord, &delta);
                }
                break;
            }
        }
    }
}

fn reconcile_world_entities(st: &mut SandboxState, world: &mut World) {
    let Some(map) = st.chunks.map().cloned() else {
        return;
    };
    st.world_entities_dirty = false;
    let seed = st.chunks.world_seed;
    let tier = st.settlement_tier;

    for spec in &map.npcs {
        let slot = spec.slot;
        if tier < spec.min_tier {
            if let Some(removed) = st.npcs.remove(&slot) {
                world.despawn(removed.entity);
            }
            continue;
        }
        if st.npcs.contains_key(&slot) {
            continue;
        }
        let hy = npc_target_y(&st.chunks, &map, seed, spec.kind, spec.x, spec.z);
        let home = Vec3::new(spec.x, hy, spec.z);
        let entity = world.spawn(Entity {
            position: home,
            velocity: Vec3::ZERO,
            rotation: Quat::IDENTITY,
            owner: None,
            replication: Replication::REPLICATED,
        });
        let night_now = is_island_night(island_time_permille(st.tick_counter));
        let start_alive = spec.kind != ENTITY_NATIVE || night_now;
        st.npcs.insert(
            slot,
            NpcActor {
                entity,
                kind: spec.kind,
                team: spec.team,
                home,
                patrol_radius: spec.radius,
                hp: spec.max_hp,
                max_hp: spec.max_hp,
                alive: start_alive,
                carcass_ticks: 0,
                respawn_ticks: if start_alive { 0 } else { 20 },
                attack_cooldown: 0,
                phase: slot.wrapping_mul(37),
                yaw_byte: (slot as u8).wrapping_mul(29),
                weapon: spec.weapon,
                shot_seq: 0,
            },
        );
    }
}

fn npc_target_y(chunks: &ChunkWorld, map: &SandboxMap, seed: u64, kind: u8, x: f32, z: f32) -> f32 {
    if kind == ENTITY_FISH {
        return SEA_LEVEL as f32 - 0.35;
    }
    let wx = x.floor() as i32;
    let wz = z.floor() as i32;
    let ground = if chunks.is_chunk_loaded(pos_to_chunk(Vec3::new(x, 0.0, z))) {
        chunks.ground_surface_y(wx, wz)
    } else {
        chunks::island_ground_y(wx, wz, seed, map)
    };
    if kind == ENTITY_PARROT {
        ground.max(SEA_LEVEL as f32) + 4.2
    } else {
        ground
    }
}

const GOAT_WANDER_TICKS: u32 = 160;
const GOAT_MAX_STEP_UP: f32 = 1.5;

fn mix64(mut v: u64) -> u64 {
    v = (v ^ (v >> 30)).wrapping_mul(0xBF58_476D_1CE4_E5B9);
    v = (v ^ (v >> 27)).wrapping_mul(0x94D0_49BB_1331_11EB);
    v ^ (v >> 31)
}

/// Dry, non-stream ground a goat may stand on (lowland or slope).
fn goat_can_stand(
    chunks: &ChunkWorld,
    map: &SandboxMap,
    seed: u64,
    x: f32,
    z: f32,
    body_height: f32,
) -> bool {
    let (wx, wz) = (x.floor() as i32, z.floor() as i32);
    let (_, biome) = island_column_info(wx, wz, seed, map);
    if biome == IslandBiome::Stream || map.stream_flow_dir(wx, wz).is_some() {
        return false;
    }
    let y = npc_target_y(chunks, map, seed, ENTITY_GOAT, x, z);
    y >= (SEA_LEVEL + 2) as f32
        && chunks.get_block(wx, y.floor() as i32, wz) != BlockId::WATER
        && !is_body_blocked(chunks, x, y, z, body_height)
}

/// Deterministic wander target: a fresh dry spot within the patrol radius every `GOAT_WANDER_TICKS`.
#[allow(clippy::too_many_arguments)]
fn goat_waypoint(
    chunks: &ChunkWorld,
    map: &SandboxMap,
    seed: u64,
    slot: u16,
    phase: u16,
    home: Vec3,
    radius: f32,
    body_height: f32,
) -> Vec3 {
    let epoch = u64::from(u32::from(phase) / GOAT_WANDER_TICKS);
    for attempt in 0..6u64 {
        let h = mix64(seed ^ (u64::from(slot) << 48) ^ (epoch << 8) ^ attempt);
        let angle = (h & 0xFFFF) as f32 / 65536.0 * std::f32::consts::TAU;
        let dist = radius * (0.3 + 0.7 * ((h >> 16) & 0xFFFF) as f32 / 65536.0);
        let (x, z) = (home.x + angle.cos() * dist, home.z + angle.sin() * dist);
        if goat_can_stand(chunks, map, seed, x, z, body_height) {
            return Vec3::new(x, home.y, z);
        }
    }
    home
}

fn step_npcs(st: &mut SandboxState, world: &mut World, dt: f32) {
    let Some(map) = st.chunks.map().cloned() else {
        return;
    };
    let seed = st.chunks.world_seed;
    let is_night = is_island_night(island_time_permille(st.tick_counter));
    let player_targets: Vec<(PlayerId, Vec3, u16)> = st
        .players
        .iter()
        .filter(|(_, s)| s.alive)
        .filter_map(|(&pid, s)| {
            world
                .get(s.entity)
                .map(|e| (pid, e.position, s.spawn_protect_ticks))
        })
        .collect();

    let mut player_damage: Vec<(PlayerId, f32)> = Vec::new();
    let slots: Vec<u16> = st.npcs.keys().copied().collect();

    for slot in slots {
        let Some(npc) = st.npcs.get_mut(&slot) else {
            continue;
        };
        npc.attack_cooldown = npc.attack_cooldown.saturating_sub(1);

        // Hostile island natives strictly emerge at night and retreat into jungle caves at dawn.
        if npc.kind == ENTITY_NATIVE && !is_night {
            npc.alive = false;
            npc.carcass_ticks = 0;
            npc.respawn_ticks = 20;
            continue;
        }

        if !npc.alive {
            if npc.carcass_ticks > 0 {
                npc.carcass_ticks = npc.carcass_ticks.saturating_sub(1);
                if let Some(ent) = world.get_mut(npc.entity) {
                    ent.velocity = Vec3::ZERO;
                }
                continue;
            }
            npc.respawn_ticks = npc.respawn_ticks.saturating_sub(1);
            if npc.respawn_ticks == 0 {
                npc.alive = true;
                npc.hp = npc.max_hp;
                let hy = npc_target_y(&st.chunks, &map, seed, npc.kind, npc.home.x, npc.home.z);
                if let Some(ent) = world.get_mut(npc.entity) {
                    ent.position = Vec3::new(npc.home.x, hy, npc.home.z);
                    ent.velocity = Vec3::ZERO;
                }
            }
            continue;
        }

        let Some(cur_pos) = world.get(npc.entity).map(|e| e.position) else {
            continue;
        };
        // Skip horizontal movement when an NPC's chunk is unloaded so unloaded chunks stay unloaded.
        if !st.chunks.is_chunk_loaded(pos_to_chunk(cur_pos)) {
            continue;
        }

        npc.phase = npc.phase.wrapping_add(1);
        let angle = (f32::from(npc.phase) * 0.035) % std::f32::consts::TAU;
        let mut goal = if npc.kind == ENTITY_GOAT {
            let wp = goat_waypoint(
                &st.chunks,
                &map,
                seed,
                slot,
                npc.phase,
                npc.home,
                npc.patrol_radius,
                st.player_height,
            );
            // Graze in place once the waypoint is reached.
            if (wp.x - cur_pos.x).hypot(wp.z - cur_pos.z) < 0.5 {
                cur_pos
            } else {
                Vec3::new(wp.x, cur_pos.y, wp.z)
            }
        } else {
            Vec3::new(
                npc.home.x + angle.cos() * npc.patrol_radius,
                cur_pos.y,
                npc.home.z + angle.sin() * npc.patrol_radius,
            )
        };
        let mut face_override: Option<Vec3> = None;
        let mut speed = match npc.kind {
            ENTITY_FISH => 2.2,
            ENTITY_CRAB => 1.1,
            ENTITY_BOAR => 2.0,
            ENTITY_GOAT => 1.8,
            ENTITY_PARROT => 2.8,
            ENTITY_NATIVE => 2.6,
            ENTITY_PIRATE_NPC => 1.7,
            ENTITY_LADY_NPC => 1.2,
            _ => 1.5,
        };

        if npc.kind == ENTITY_NATIVE {
            let mut closest: Option<(PlayerId, Vec3, f32)> = None;
            for &(pid, ppos, protect_ticks) in &player_targets {
                if protect_ticks > 0 {
                    continue;
                }
                // Keep immediate spawn beach cove safe unless native was pulled right to its edge.
                if ppos.x >= map.spawn_cove.native_safe_x[0]
                    && ppos.x <= map.spawn_cove.native_safe_x[1]
                    && ppos.z >= map.spawn_cove.native_safe_z[0]
                    && ppos.z <= map.spawn_cove.native_safe_z[1]
                {
                    continue;
                }
                let d = cur_pos.distance(ppos);
                if d <= 16.0
                    && cur_pos.distance(npc.home) <= 28.0
                    && closest.is_none_or(|(_, _, best_d)| d < best_d)
                {
                    closest = Some((pid, ppos, d));
                }
            }
            if let Some((pid, ppos, dist)) = closest {
                let to_player = Vec3::new(ppos.x - cur_pos.x, 0.0, ppos.z - cur_pos.z);
                let horiz = to_player.length();
                let face = if horiz > 0.05 {
                    to_player / horiz
                } else {
                    Vec3::new(1.0, 0.0, 0.0)
                };
                face_override = Some(face);
                let strafe_sign = if slot.is_multiple_of(2) { 1.0 } else { -1.0 };
                let tangent = Vec3::new(-face.z * strafe_sign, 0.0, face.x * strafe_sign);
                // Maintain a 1.85 m spear-thrust standoff instead of gluing inside the player camera.
                if horiz > 2.05 {
                    goal = ppos - face * 1.85 + tangent * 0.35;
                    speed = 3.5;
                } else if horiz < 1.55 {
                    goal = ppos - face * 1.95;
                    speed = 2.6;
                } else {
                    goal = cur_pos + tangent * 1.5;
                    speed = 1.65;
                }
                if dist <= 2.45 && npc.attack_cooldown == 0 {
                    npc.attack_cooldown = 26;
                    npc.shot_seq = npc.shot_seq.wrapping_add(1);
                    player_damage.push((pid, 12.0));
                }
            }
        }

        let delta = Vec3::new(goal.x - cur_pos.x, 0.0, goal.z - cur_pos.z);
        if let Some(face) = face_override {
            npc.yaw_byte = yaw_to_byte(face.x.atan2(-face.z));
        }
        if delta.length_squared() > 0.02 {
            let dir = delta.normalize();
            if face_override.is_none() {
                npc.yaw_byte = yaw_to_byte(dir.x.atan2(-dir.z));
            }
            let mut nx = cur_pos.x + dir.x * speed * dt;
            let mut nz = cur_pos.z + dir.z * speed * dt;
            // Enforce horizontal separation from living players so terrestrial actors never clip cameras.
            if npc.kind != ENTITY_PARROT && npc.kind != ENTITY_FISH {
                for &(_, ppos, _) in &player_targets {
                    let sep = Vec3::new(nx - ppos.x, 0.0, nz - ppos.z);
                    let d = sep.length();
                    let min_sep = if npc.kind == ENTITY_NATIVE {
                        1.55
                    } else {
                        1.15
                    };
                    if d < min_sep {
                        let push_dir = if d > 0.01 {
                            sep / d
                        } else {
                            Vec3::new(1.0, 0.0, 0.0)
                        };
                        nx = ppos.x + push_dir.x * min_sep;
                        nz = ppos.z + push_dir.z * min_sep;
                    }
                }
            }
            let ny = if npc.kind == ENTITY_PARROT {
                npc_target_y(&st.chunks, &map, seed, npc.kind, nx, nz) + (angle * 2.0).sin() * 0.45
            } else {
                npc_target_y(&st.chunks, &map, seed, npc.kind, nx, nz)
            };
            let valid_terrain = match npc.kind {
                ENTITY_FISH => {
                    let (h, _) =
                        island_column_info(nx.floor() as i32, nz.floor() as i32, seed, &map);
                    h < SEA_LEVEL
                }
                ENTITY_PARROT => true,
                ENTITY_GOAT => {
                    goat_can_stand(&st.chunks, &map, seed, nx, nz, st.player_height)
                        && (ny - cur_pos.y).abs() <= GOAT_MAX_STEP_UP
                }
                ENTITY_CRAB => {
                    ny >= (SEA_LEVEL - 1) as f32
                        && !is_body_blocked(&st.chunks, nx, ny, nz, st.player_height)
                }
                _ => {
                    let dry_land = ny >= (SEA_LEVEL + 1) as f32
                        && st.chunks.get_block(
                            nx.floor() as i32,
                            ny.floor() as i32,
                            nz.floor() as i32,
                        ) != BlockId::WATER;
                    dry_land && !is_body_blocked(&st.chunks, nx, ny, nz, st.player_height)
                }
            };
            if valid_terrain && let Some(ent) = world.get_mut(npc.entity) {
                ent.position = Vec3::new(nx, ny, nz);
                ent.velocity = Vec3::new(dir.x * speed, 0.0, dir.z * speed);
            } else if !valid_terrain && npc.kind == ENTITY_GOAT {
                // Blocked en route: roll the next waypoint instead of standing still.
                let next_epoch = u32::from(npc.phase) / GOAT_WANDER_TICKS + 1;
                npc.phase = (next_epoch * GOAT_WANDER_TICKS) as u16;
            }
        }
    }

    // Friendly Pirate Crew NPCs defend against nearby hostile Natives.
    let pirate_positions: Vec<(u16, Vec3)> = st
        .npcs
        .iter()
        .filter(|(_, n)| n.alive && n.kind == ENTITY_PIRATE_NPC && n.attack_cooldown == 0)
        .filter_map(|(&s, n)| world.get(n.entity).map(|e| (s, e.position)))
        .collect();
    for (p_slot, p_pos) in pirate_positions {
        let target_native = st
            .npcs
            .iter()
            .filter(|(_, n)| n.alive && n.kind == ENTITY_NATIVE)
            .filter_map(|(&ns, n)| {
                world.get(n.entity).and_then(|e| {
                    let d = p_pos.distance(e.position);
                    (d <= 12.0).then_some((ns, e.position))
                })
            })
            .next();
        if let Some((n_slot, n_pos)) = target_native {
            if let Some(pirate) = st.npcs.get_mut(&p_slot) {
                pirate.attack_cooldown = 20;
                pirate.shot_seq = pirate.shot_seq.wrapping_add(1);
                let dir = (n_pos - p_pos).normalize_or_zero();
                pirate.yaw_byte = yaw_to_byte(dir.x.atan2(-dir.z));
            }
            if let Some(native) = st.npcs.get_mut(&n_slot) {
                native.hp -= 25.0;
                if native.hp <= 0.0 {
                    native.hp = 0.0;
                    native.alive = false;
                    native.respawn_ticks = 300;
                }
            }
        }
    }

    for (pid, dmg) in player_damage {
        let died = if let Some(s) = st.players.get_mut(&pid)
            && s.alive
        {
            let armor = armor_reduction_pct(&s.inventory);
            let mitigated = dmg * (1.0 - f32::from(armor) / 100.0);
            s.hp = (s.hp - mitigated).max(0.0);
            s.hp <= 0.0
        } else {
            false
        };
        if died {
            kill_player(st, world, pid, "slain on the island");
        }
    }
}

/// Decrements durability on an owned tool/weapon; breaks one item and notifies the owner at 0.
fn consume_tool_durability(st: &mut SandboxState, pid: PlayerId, item: u8) {
    let Some(max_d) = tool_max_durability(item) else {
        return;
    };
    let mut broke = false;
    if let Some(s) = st.players.get_mut(&pid) {
        let qty = s.inventory.get(&item).copied().unwrap_or(0);
        if qty == 0 {
            return;
        }
        let cur = s.tool_durability.get(&item).copied().unwrap_or(max_d);
        if cur <= 1 {
            broke = true;
            if qty == 1 {
                s.inventory.remove(&item);
                s.tool_durability.remove(&item);
            } else {
                s.inventory.insert(item, qty - 1);
                s.tool_durability.insert(item, max_d);
            }
        } else {
            s.tool_durability.insert(item, cur - 1);
        }
    }
    if broke {
        st.enqueue_inventory_sync(pid);
        st.enqueue_event_notice(pid, EVENT_NOTICE_TOOL_BROKE, "Your tool broke!");
    }
    st.enqueue_vitals_if_changed(pid);
}

fn find_grave_pos(st: &SandboxState, death_pos: Vec3) -> Option<BlockPos> {
    let bx = death_pos.x.floor() as i32;
    let by = (death_pos.y.floor() as i32).clamp(1, CHUNK_HEIGHT as i32 - 2);
    let bz = death_pos.z.floor() as i32;
    let can_place = |x: i32, y: i32, z: i32| -> bool {
        if !st.chunks.is_within_bounds(x, y, z) || y <= 0 || y >= CHUNK_HEIGHT as i32 - 1 {
            return false;
        }
        if st.chests.contains_key(&(x, y, z)) {
            return false;
        }
        st.chunks.get_block(x, y, z) == BlockId::AIR
    };
    if can_place(bx, by, bz) {
        return Some((bx, by, bz));
    }
    for radius in 1i32..=2 {
        for dy in [0, 1, -1] {
            for dx in -radius..=radius {
                for dz in -radius..=radius {
                    if dx.abs() != radius && dz.abs() != radius {
                        continue;
                    }
                    let (cx, cy, cz) = (bx + dx, by + dy, bz + dz);
                    if can_place(cx, cy, cz) {
                        return Some((cx, cy, cz));
                    }
                }
            }
        }
    }
    None
}

/// Idempotent death handler shared by every lethal source (NPCs, hurricane, hunger, fall).
fn kill_player(st: &mut SandboxState, world: &mut World, pid: PlayerId, cause: &str) {
    let Some(is_alive) = st.players.get(&pid).map(|s| s.alive) else {
        return;
    };
    if !is_alive {
        return;
    }
    st.close_chest(pid);
    let (entity, display_name, has_loot) = {
        let Some(s) = st.players.get_mut(&pid) else {
            return;
        };
        s.alive = false;
        s.hp = 0.0;
        s.respawn_ticks = 60;
        s.peak_fall_vy = 0.0;
        s.dig = None;
        (s.entity, s.display_name.clone(), !s.inventory.is_empty())
    };
    let death_pos = if let Some(ent) = world.get_mut(entity) {
        ent.velocity = Vec3::ZERO;
        Some(ent.position)
    } else {
        None
    };

    let mut grave_coords = None;
    if has_loot && let Some(pos) = death_pos {
        st.chunks.ensure_radius(pos_to_chunk(pos), 1);
        if let Some(gpos) = find_grave_pos(st, pos)
            && let Some(delta) = st
                .chunks
                .set_block(gpos.0, gpos.1, gpos.2, BlockId::GRAVE, false)
        {
            if let Some(s) = st.players.get_mut(&pid) {
                let dropped = std::mem::take(&mut s.inventory);
                s.tool_durability.clear();
                st.chests.insert(gpos, dropped);
                st.chest_revs.insert(gpos, 0);
            }
            if let Some((coord, _, _, _)) = world_to_chunk(gpos.0, gpos.1, gpos.2) {
                st.broadcast_block_delta(coord, &delta);
            }
            st.enqueue_inventory_sync(pid);
            grave_coords = Some(gpos);
        }
    }

    let notice = if let Some((gx, gy, gz)) = grave_coords {
        format!("{display_name} {cause} (grave at {gx}, {gy}, {gz})")
    } else {
        format!("{display_name} {cause}")
    };
    st.broadcast_event_notice(EVENT_NOTICE_DEATH, notice);
    st.enqueue_vitals_if_changed(pid);
}

fn step_player_status_and_movement(
    st: &mut SandboxState,
    world: &mut World,
    pid: PlayerId,
    input: SandboxInput,
    dt: f32,
    cfg: &SandboxConfig,
) {
    let max_hp = st.max_hp;
    let max_stamina = st.max_stamina;
    let weather = st.weather;
    let tick_counter = st.tick_counter;

    let Some(survivor) = st.players.get_mut(&pid) else {
        return;
    };
    survivor.attack_cooldown = survivor.attack_cooldown.saturating_sub(1);
    survivor.spawn_protect_ticks = survivor.spawn_protect_ticks.saturating_sub(1);

    if !survivor.alive {
        survivor.respawn_ticks = survivor.respawn_ticks.saturating_sub(1);
        if survivor.respawn_ticks == 0
            && let Some(map) = st.chunks.map().cloned()
        {
            let bed_candidate = survivor.bed_pos;
            let mut respawn_pos = None;
            let mut bed_cleared = false;
            if let Some((bx, by, bz)) = bed_candidate {
                st.chunks
                    .ensure_radius(pos_to_chunk(Vec3::new(bx as f32, by as f32, bz as f32)), 1);
                if st.chunks.get_block(bx, by, bz) == BlockId::BED
                    && !st.chunks.get_block(bx, by + 1, bz).is_solid()
                    && !st.chunks.get_block(bx, by + 2, bz).is_solid()
                {
                    respawn_pos =
                        Some(Vec3::new(bx as f32 + 0.5, (by + 1) as f32, bz as f32 + 0.5));
                } else {
                    bed_cleared = true;
                }
            }
            let final_pos = if let Some(pos) = respawn_pos {
                pos
            } else {
                let slot = (pid.0.wrapping_sub(1)) as i32;
                let spawn_x = map.player_spawn.origin[0] + slot * map.player_spawn.slot_step[0];
                let spawn_z = map.player_spawn.origin[1] + slot * map.player_spawn.slot_step[1];
                st.chunks.ensure_radius(
                    pos_to_chunk(Vec3::new(spawn_x as f32, 0.0, spawn_z as f32)),
                    1,
                );
                let sy = st.chunks.surface_y(spawn_x, spawn_z);
                Vec3::new(spawn_x as f32 + 0.5, sy, spawn_z as f32 + 0.5)
            };
            if let Some(survivor) = st.players.get_mut(&pid) {
                survivor.hp = max_hp;
                survivor.stamina = max_stamina;
                survivor.hunger = 100.0;
                survivor.alive = true;
                survivor.spawn_protect_ticks = 100;
                survivor.vy = 0.0;
                survivor.peak_fall_vy = 0.0;
                survivor.on_ground = true;
                if bed_cleared {
                    survivor.bed_pos = None;
                }
                if let Some(ent) = world.get_mut(survivor.entity) {
                    ent.position = final_pos;
                    ent.velocity = Vec3::ZERO;
                }
            }
            if bed_cleared {
                st.enqueue_event_notice(
                    pid,
                    EVENT_NOTICE_BED,
                    "Your bed was obstructed or missing; respawned on shore.",
                );
            }
            st.enqueue_vitals_if_changed(pid);
        }
        return;
    }

    let Some(ent) = world.get_mut(survivor.entity) else {
        return;
    };

    survivor.sheltered = is_player_sheltered(&st.chunks, ent.position);
    let armor = armor_reduction_pct(&survivor.inventory);
    let armor_mul = 1.0 - f32::from(armor) / 100.0;
    let mut wind_push = Vec3::ZERO;
    let mut died_cause: Option<&'static str> = None;
    if weather == WEATHER_HURRICANE && !survivor.sheltered {
        wind_push = Vec3::new(-0.95, 0.0, -0.60);
        survivor.stamina = (survivor.stamina - 3.0 * dt).max(0.0);
        // Nocturnal hurricane hurls flying storm debris (splintered planks, fronds, coconuts)
        // at unsheltered survivors, dealing discrete HP hits + gust knockback.
        if survivor.spawn_protect_ticks == 0
            && tick_counter
                .wrapping_add(pid.0.wrapping_mul(17))
                .is_multiple_of(80)
        {
            survivor.hp = (survivor.hp - 9.0 * armor_mul).max(0.0);
            survivor.debris_seq = survivor.debris_seq.wrapping_add(1);
            survivor.vy = survivor.vy.max(1.8);
            survivor.peak_fall_vy = 0.0;
            survivor.on_ground = false;
            if survivor.hp <= 0.0 {
                died_cause = Some("struck by storm debris");
            }
        }
        if died_cause.is_none() && survivor.spawn_protect_ticks == 0 && survivor.stamina <= 5.0 {
            survivor.hp = (survivor.hp - 1.5 * dt * armor_mul).max(0.0);
            if survivor.hp <= 0.0 {
                died_cause = Some("exhausted in the hurricane");
            }
        }
    } else {
        survivor.stamina = (survivor.stamina + 4.0 * dt).min(max_stamina);
    }

    // Hunger drain, passive HP regeneration while well-fed, and starvation damage at 0%.
    if died_cause.is_none() {
        let moving = input.move_x != 0 || input.move_z != 0;
        let drain_rate = if moving { 0.10 } else { 0.05 };
        survivor.hunger = (survivor.hunger - drain_rate * dt).max(0.0);
        if survivor.hunger > 60.0 && survivor.hp < max_hp {
            survivor.hp = (survivor.hp + 0.6 * dt).min(max_hp);
        } else if survivor.hunger <= 0.0 && survivor.spawn_protect_ticks == 0 {
            survivor.hp = (survivor.hp - 1.2 * dt).max(0.0);
            if survivor.hp <= 0.0 {
                died_cause = Some("starved");
            }
        }
    }

    if let Some(cause) = died_cause {
        kill_player(st, world, pid, cause);
        return;
    }

    let move_vec = Vec3::new(f32::from(input.move_x), 0.0, f32::from(input.move_z));
    let dir = if move_vec.length_squared() > 0.0 {
        let norm = move_vec.normalize();
        survivor.yaw_byte = yaw_to_byte(norm.x.atan2(-norm.z));
        norm
    } else {
        Vec3::ZERO
    };

    // Distinguish shallow wading (mountain stream & ankle/waist-deep surf) from deep swimming.
    let bx_cur = ent.position.x.floor() as i32;
    let by_cur = ent.position.y.floor() as i32;
    let bz_cur = ent.position.z.floor() as i32;
    let foot_block = st.chunks.get_block(bx_cur, by_cur, bz_cur);
    let in_water = foot_block == BlockId::WATER;
    let shallow_bed_below = st
        .chunks
        .get_block(bx_cur, (ent.position.y - 0.15).floor() as i32, bz_cur)
        .is_solid();
    let upper_not_water =
        st.chunks
            .get_block(bx_cur, (ent.position.y + 1.05).floor() as i32, bz_cur)
            != BlockId::WATER;
    let deep_swim = in_water && !(shallow_bed_below && upper_not_water);

    let stream_drift = if in_water {
        st.chunks
            .map()
            .and_then(|m| m.stream_flow_dir(bx_cur, bz_cur))
            .map_or(Vec3::ZERO, |(fx, fz)| Vec3::new(fx * 1.45, 0.0, fz * 1.45))
    } else {
        Vec3::ZERO
    };

    let speed_mul = if deep_swim {
        0.78
    } else if in_water {
        0.88
    } else {
        1.0
    };

    let step_vel_x = dir.x * cfg.move_speed * speed_mul + wind_push.x + stream_drift.x;
    let step_vel_z = dir.z * cfg.move_speed * speed_mul + wind_push.z + stream_drift.z;
    let next_x = ent.position.x + step_vel_x * dt;
    let next_z = ent.position.z + step_vel_z * dt;

    let player_height = st.player_height;
    if !is_body_blocked(
        &st.chunks,
        next_x,
        ent.position.y,
        ent.position.z,
        player_height,
    ) {
        ent.position.x = next_x;
    } else if dir.length_squared() > 0.0 {
        if survivor.on_ground
            && !is_body_blocked(
                &st.chunks,
                next_x,
                ent.position.y + 1.0,
                ent.position.z,
                player_height,
            )
        {
            ent.position.x = next_x;
            ent.position.y += 1.0;
        } else if in_water {
            // Let swimmers climb smoothly onto shallow surf shelves and dry beaches (`y <= 17`).
            for step_up in [1.0f32, 2.0f32, 3.0f32] {
                let cand_y = ent.position.y.floor() + step_up;
                if cand_y <= (SEA_LEVEL + 2) as f32
                    && !is_body_blocked(&st.chunks, next_x, cand_y, ent.position.z, player_height)
                {
                    ent.position.x = next_x;
                    ent.position.y = cand_y;
                    survivor.vy = 0.0;
                    survivor.on_ground = true;
                    break;
                }
            }
        }
    }
    if !is_body_blocked(
        &st.chunks,
        ent.position.x,
        ent.position.y,
        next_z,
        player_height,
    ) {
        ent.position.z = next_z;
    } else if dir.length_squared() > 0.0 {
        if survivor.on_ground
            && !is_body_blocked(
                &st.chunks,
                ent.position.x,
                ent.position.y + 1.0,
                next_z,
                player_height,
            )
        {
            ent.position.z = next_z;
            ent.position.y += 1.0;
        } else if in_water {
            for step_up in [1.0f32, 2.0f32, 3.0f32] {
                let cand_y = ent.position.y.floor() + step_up;
                if cand_y <= (SEA_LEVEL + 2) as f32
                    && !is_body_blocked(&st.chunks, ent.position.x, cand_y, next_z, player_height)
                {
                    ent.position.z = next_z;
                    ent.position.y = cand_y;
                    survivor.vy = 0.0;
                    survivor.on_ground = true;
                    break;
                }
            }
        }
    }

    let still_deep_swim = deep_swim
        && st.chunks.get_block(
            ent.position.x.floor() as i32,
            ent.position.y.floor() as i32,
            ent.position.z.floor() as i32,
        ) == BlockId::WATER;

    if (input.buttons & BTN_JUMP) != 0 {
        if still_deep_swim {
            survivor.vy = 4.2;
            survivor.on_ground = false;
        } else if survivor.on_ground {
            survivor.vy = cfg.jump_speed;
            survivor.on_ground = false;
        }
    }

    if still_deep_swim && (input.buttons & BTN_JUMP) == 0 {
        let target_float_y = SEA_LEVEL as f32 - 0.55;
        if ent.position.y < target_float_y {
            survivor.vy = (survivor.vy + 12.0 * dt).min(2.8);
        } else {
            survivor.vy = (survivor.vy - cfg.gravity * 0.35 * dt).max(-2.2);
        }
    } else {
        survivor.vy -= cfg.gravity * dt;
    }

    if in_water || still_deep_swim {
        survivor.peak_fall_vy = 0.0;
    } else if survivor.vy < survivor.peak_fall_vy {
        survivor.peak_fall_vy = survivor.vy;
    }

    let next_y = ent.position.y + survivor.vy * dt;
    let bx = ent.position.x.floor() as i32;
    let bz = ent.position.z.floor() as i32;
    let below_y = next_y.floor() as i32;
    let head_y = (next_y + player_height - 0.001).floor() as i32;

    let mut fall_died = false;
    if survivor.vy <= 0.0 && st.chunks.get_block(bx, below_y, bz).is_solid() {
        let peak_fall = survivor.peak_fall_vy;
        let landed_in_water = st.chunks.get_block(bx, below_y + 1, bz) == BlockId::WATER;
        ent.position.y = (below_y + 1) as f32;
        survivor.vy = 0.0;
        survivor.peak_fall_vy = 0.0;
        survivor.on_ground = true;
        if !landed_in_water && !in_water && peak_fall < -11.5 && survivor.spawn_protect_ticks == 0 {
            let raw_dmg = ((-peak_fall - 11.5) * 8.0).clamp(4.0, 95.0);
            let dmg = raw_dmg * armor_mul;
            survivor.hp = (survivor.hp - dmg).max(0.0);
            if survivor.hp <= 0.0 {
                fall_died = true;
            }
        }
    } else if survivor.vy > 0.0 && st.chunks.get_block(bx, head_y, bz).is_solid() {
        ent.position.y = (head_y as f32 - player_height).max(0.0);
        survivor.vy = 0.0;
        survivor.on_ground = false;
    } else {
        ent.position.y = next_y.max(0.0);
        survivor.on_ground = false;
    }

    ent.velocity = Vec3::new(step_vel_x, survivor.vy, step_vel_z);
    if fall_died {
        kill_player(st, world, pid, "fell from a great height");
    }
}

fn body_y_range(y: f32, body_height: f32) -> (i32, i32) {
    (y.floor() as i32, (y + body_height - 0.001).floor() as i32)
}

fn is_body_blocked(chunks: &ChunkWorld, x: f32, y: f32, z: f32, body_height: f32) -> bool {
    let bx = x.floor() as i32;
    let bz = z.floor() as i32;
    let (foot_y, head_y) = body_y_range(y, body_height);
    (foot_y..=head_y).any(|by| chunks.get_block(bx, by, bz).is_solid())
}

/// Deterministic first-time contents of the chest at `(wx, wz)`; created once, then persisted.
fn initial_chest_loot(wx: i32, wz: i32) -> BTreeMap<u8, u32> {
    let mut loot = BTreeMap::from([
        (ITEM_CUTLASS, 1),
        (ITEM_FLINTLOCK, 1),
        (ITEM_TOOL, 2),
        (ITEM_SHOVEL, 1),
        (ITEM_PICKAXE, 1),
        (ITEM_PROVISIONS, 2),
    ]);
    let extras: [(BlockId, u32); 3] = match (wx + wz).rem_euclid(3) {
        0 => [(BlockId::ORE, 4), (BlockId::PLANKS, 8), (BlockId::TORCH, 4)],
        1 => [
            (BlockId::PLANKS, 16),
            (BlockId::SAIL, 2),
            (BlockId::WOOD, 6),
        ],
        _ => [
            (BlockId::COCONUT, 4),
            (BlockId::TORCH, 6),
            (BlockId::THATCH, 8),
        ],
    };
    loot.extend(extras.map(|(block, qty)| (block.0, qty)));
    loot
}

fn chest_in_reach(st: &SandboxState, pos: BlockPos, player_pos: Vec3, reach: f32) -> bool {
    let (wx, wy, wz) = pos;
    st.chunks.is_within_bounds(wx, wy, wz)
        && matches!(
            st.chunks.get_block(wx, wy, wz),
            BlockId::CHEST | BlockId::GRAVE
        )
        && player_pos.distance(Vec3::new(wx as f32 + 0.5, wy as f32 + 0.5, wz as f32 + 0.5))
            <= reach
}

/// Moves `qty` of `item` from `src` to `dst` atomically; `false` (nothing moved) if `src` lacks
/// the stack or `dst` would overflow.
fn move_stack(
    src: &mut BTreeMap<u8, u32>,
    dst: &mut BTreeMap<u8, u32>,
    item: u8,
    qty: u32,
) -> bool {
    let have = src.get(&item).copied().unwrap_or(0);
    let Some(new_dst) = dst.get(&item).copied().unwrap_or(0).checked_add(qty) else {
        return false;
    };
    if qty == 0 || have < qty {
        return false;
    }
    if have == qty {
        src.remove(&item);
    } else {
        src.insert(item, have - qty);
    }
    dst.insert(item, new_dst);
    true
}

fn apply_action(
    st: &mut SandboxState,
    ctx: &mut StepCtx<'_, SandboxRules>,
    pid: PlayerId,
    action: SandboxAction,
    cfg: &SandboxConfig,
) {
    let Some(player_pos) = st
        .players
        .get(&pid)
        .and_then(|s| ctx.world.get(s.entity))
        .map(|e| e.position)
    else {
        return;
    };

    match action {
        SandboxAction::None => {}
        SandboxAction::PlaceBlock { wx, wy, wz, block } => {
            let blk = BlockId(block);
            if !blk.is_placeable() || !st.chunks.is_within_bounds(wx, wy, wz) {
                return;
            }
            let target = Vec3::new(wx as f32 + 0.5, wy as f32 + 0.5, wz as f32 + 0.5);
            if player_pos.distance(target) > cfg.reach_distance {
                return;
            }
            let existing = st.chunks.get_block(wx, wy, wz);
            if existing != BlockId::AIR && existing != BlockId::WATER {
                return;
            }
            if blk.is_solid()
                && st.players.values().any(|s| {
                    ctx.world.get(s.entity).is_some_and(|e| {
                        let (fy, hy) = body_y_range(e.position.y, st.player_height);
                        e.position.x.floor() as i32 == wx
                            && e.position.z.floor() as i32 == wz
                            && (fy..=hy).contains(&wy)
                    })
                })
            {
                return;
            }
            if !st
                .chunks
                .has_structural_support(wx, wy, wz, cfg.max_support_distance)
            {
                return;
            }
            // Atomic inventory check + decrement.
            let Some(s) = st.players.get_mut(&pid) else {
                return;
            };
            let count = s.inventory.get(&block).copied().unwrap_or(0);
            if count == 0 {
                return;
            }
            if count == 1 {
                s.inventory.remove(&block);
            } else {
                s.inventory.insert(block, count - 1);
            }

            if let Some(delta) = st.chunks.set_block(wx, wy, wz, blk, true) {
                if let Some((coord, _, _, _)) = world_to_chunk(wx, wy, wz) {
                    st.broadcast_block_delta(coord, &delta);
                }
                st.enqueue_inventory_sync(pid);
                ctx.emit(SandboxEvent::BlockChanged {
                    wx,
                    wy,
                    wz,
                    block,
                    by: pid,
                });
                if st.recompute_settlement() {
                    ctx.emit(SandboxEvent::SettlementTierChanged {
                        tier: st.settlement_tier,
                        ships_anchored: st.ships_anchored,
                    });
                    st.broadcast_island_state();
                }
            }
        }
        SandboxAction::BreakBlock {
            wx,
            wy,
            wz,
            tool,
            hold,
        } => {
            let target = Vec3::new(wx as f32 + 0.5, wy as f32 + 0.5, wz as f32 + 0.5);
            let in_bounds = st.chunks.is_within_bounds(wx, wy, wz);
            let existing = if in_bounds {
                st.chunks.get_block(wx, wy, wz)
            } else {
                BlockId::AIR
            };
            let owns_tool = tool == 0
                || st
                    .players
                    .get(&pid)
                    .is_some_and(|s| s.inventory.get(&tool).copied().unwrap_or(0) > 0);
            if !in_bounds
                || wy == 0
                || player_pos.distance(target) > cfg.reach_distance
                || !existing.is_breakable()
                || (existing.needs_pickaxe() && tool != ITEM_PICKAXE)
                || !owns_tool
            {
                if let Some(s) = st.players.get_mut(&pid) {
                    s.dig = None;
                }
                return;
            }
            let now = st.tick_counter;
            let needed = (break_seconds(existing, tool) / ctx.dt).ceil() as u32;
            let Some(s) = st.players.get_mut(&pid) else {
                return;
            };
            let pos = (wx, wy, wz);
            let prev = s.dig.filter(|d| {
                let elapsed = now.wrapping_sub(d.last_tick);
                d.pos == pos
                    && d.block == existing
                    && d.tool == tool
                    && d.hold == hold
                    && (1..=BREAK_GAP_TICKS).contains(&elapsed)
            });
            if s.dig.is_some_and(|d| d.last_tick == now) {
                return;
            }
            let ticks = prev.map_or(0, |d| d.ticks + now.wrapping_sub(d.last_tick));
            if ticks < needed {
                s.dig = Some(DigProgress {
                    pos,
                    block: existing,
                    tool,
                    hold,
                    last_tick: now,
                    ticks,
                });
                return;
            }
            s.dig = None;
            if let Some(delta) = st.chunks.set_block(wx, wy, wz, BlockId::AIR, false) {
                if let Some((coord, _, _, _)) = world_to_chunk(wx, wy, wz) {
                    st.broadcast_block_delta(coord, &delta);
                }
                if let Some(drop) = existing.drop_item()
                    && let Some(s) = st.players.get_mut(&pid)
                {
                    s.shot_seq = s.shot_seq.wrapping_add(1);
                    let slot = s.inventory.entry(drop.0).or_insert(0);
                    *slot = slot.saturating_add(1);
                    st.enqueue_inventory_sync(pid);
                }
                if tool != 0 {
                    consume_tool_durability(st, pid, tool);
                }
                ctx.emit(SandboxEvent::BlockChanged {
                    wx,
                    wy,
                    wz,
                    block: BlockId::AIR.0,
                    by: pid,
                });
                let collapsed = st
                    .chunks
                    .collapse_unsupported((wx, wy, wz), cfg.max_support_distance);
                for msg in collapsed {
                    if let WorldMsg::BlockDelta { wx, wy, wz, .. } = msg {
                        ctx.emit(SandboxEvent::StructureCollapsed { wx, wy, wz });
                        if let Some((coord, _, _, _)) = world_to_chunk(wx, wy, wz) {
                            st.broadcast_block_delta(coord, &msg);
                        }
                    }
                }
                if st.recompute_settlement() {
                    ctx.emit(SandboxEvent::SettlementTierChanged {
                        tier: st.settlement_tier,
                        ships_anchored: st.ships_anchored,
                    });
                    st.broadcast_island_state();
                }
            }
        }
        SandboxAction::Craft { recipe_id } => {
            let Some(recipe) = cfg.recipes.iter().find(|r| r.id == recipe_id) else {
                return;
            };
            if recipe.requires_workbench && !has_nearby_workbench(&st.chunks, player_pos, 6) {
                return;
            }
            let Some(s) = st.players.get_mut(&pid) else {
                return;
            };
            let has_all = recipe
                .inputs
                .iter()
                .all(|&(mat, need)| s.inventory.get(&mat).copied().unwrap_or(0) >= need);
            if !has_all {
                return;
            }
            for &(mat, need) in &recipe.inputs {
                let left = s.inventory.get(&mat).copied().unwrap_or(0) - need;
                if left == 0 {
                    s.inventory.remove(&mat);
                } else {
                    s.inventory.insert(mat, left);
                }
            }
            let out_slot = s.inventory.entry(recipe.output_block).or_insert(0);
            *out_slot = out_slot.saturating_add(recipe.output_count);
            st.enqueue_inventory_sync(pid);
            ctx.emit(SandboxEvent::Crafted {
                player: pid,
                recipe_id,
            });
        }
        SandboxAction::OpenChest { wx, wy, wz, ticket } => {
            let pos = (wx, wy, wz);
            if let Some(s) = st.players.get_mut(&pid) {
                s.chest_ticket = ticket;
            }
            if !chest_in_reach(st, pos, player_pos, cfg.reach_distance) {
                st.close_chest(pid);
                return;
            }
            let block = st.chunks.get_block(wx, wy, wz);
            if block == BlockId::CHEST {
                st.chests
                    .entry(pos)
                    .or_insert_with(|| initial_chest_loot(wx, wz));
            } else if !st.chests.contains_key(&pos) {
                st.close_chest(pid);
                return;
            }
            st.set_open_chest(pid, Some(pos));
            st.enqueue_chest_sync(pid, pos);
            ctx.emit(SandboxEvent::ChestOpened {
                player: pid,
                wx,
                wy,
                wz,
            });
        }
        SandboxAction::CloseChest => st.close_chest(pid),
        SandboxAction::ChestTransfer {
            wx,
            wy,
            wz,
            item,
            qty,
            to_chest,
            rev,
        } => {
            let pos = (wx, wy, wz);
            let is_open = st
                .players
                .get(&pid)
                .is_some_and(|s| s.open_chest == Some(pos));
            if !is_open || !chest_in_reach(st, pos, player_pos, cfg.reach_distance + 1.0) {
                st.close_chest(pid);
                return;
            }
            let block = st.chunks.get_block(wx, wy, wz);
            if block == BlockId::GRAVE && to_chest {
                st.enqueue_chest_sync(pid, pos);
                st.enqueue_inventory_sync(pid);
                return;
            }
            let current_rev = st.chest_revs.get(&pos).copied().unwrap_or(0);
            let moved = rev == current_rev
                && match (st.chests.get_mut(&pos), st.players.get_mut(&pid)) {
                    (Some(chest), Some(s)) => {
                        let (src, dst) = if to_chest {
                            (&mut s.inventory, chest)
                        } else {
                            (chest, &mut s.inventory)
                        };
                        move_stack(src, dst, item, qty)
                    }
                    _ => false,
                };
            if !moved {
                // Stale or invalid: nothing changed, hand the actor the authoritative view.
                st.enqueue_chest_sync(pid, pos);
                st.enqueue_inventory_sync(pid);
                return;
            }
            st.chest_revs.insert(pos, current_rev.wrapping_add(1));
            st.enqueue_inventory_sync(pid);
            let viewers: Vec<PlayerId> = st
                .players
                .iter()
                .filter(|(_, s)| s.open_chest == Some(pos))
                .map(|(&p, _)| p)
                .collect();
            let grave_emptied =
                block == BlockId::GRAVE && st.chests.get(&pos).is_none_or(BTreeMap::is_empty);
            if grave_emptied {
                st.chests.remove(&pos);
                st.chest_revs.remove(&pos);
                for viewer in viewers {
                    st.close_chest(viewer);
                }
                if let Some(delta) = st.chunks.set_block(wx, wy, wz, BlockId::AIR, false) {
                    if let Some((coord, _, _, _)) = world_to_chunk(wx, wy, wz) {
                        st.broadcast_block_delta(coord, &delta);
                    }
                    let collapsed = st
                        .chunks
                        .collapse_unsupported(pos, cfg.max_support_distance);
                    for msg in collapsed {
                        if let WorldMsg::BlockDelta { wx, wy, wz, .. } = msg {
                            ctx.emit(SandboxEvent::StructureCollapsed { wx, wy, wz });
                            if let Some((coord, _, _, _)) = world_to_chunk(wx, wy, wz) {
                                st.broadcast_block_delta(coord, &msg);
                            }
                        }
                    }
                }
            } else {
                for viewer in viewers {
                    st.enqueue_chest_sync(viewer, pos);
                }
            }
        }
        SandboxAction::Attack {
            weapon,
            yaw_mrad,
            pitch_mrad,
        } => {
            let eff_weapon = {
                let Some(s) = st.players.get_mut(&pid) else {
                    return;
                };
                if s.attack_cooldown > 0 {
                    return;
                }
                let chosen = if weapon != 0 && s.inventory.get(&weapon).copied().unwrap_or(0) > 0 {
                    weapon
                } else {
                    0
                };
                let cd = match chosen {
                    ITEM_FLINTLOCK => 16,
                    ITEM_CUTLASS => 9,
                    _ => 10,
                };
                s.attack_cooldown = cd;
                s.equipped_weapon = chosen;
                s.yaw_byte = yaw_to_byte(f32::from(yaw_mrad) * 0.001);
                s.shot_seq = s.shot_seq.wrapping_add(1);
                chosen
            };

            let (max_range, damage, hit_radius) = match eff_weapon {
                ITEM_FLINTLOCK => (26.0f32, 65.0f32, 0.95f32),
                ITEM_CUTLASS => (3.9, 40.0, 1.25),
                ITEM_TOOL => (3.6, 26.0, 1.15),
                _ => (3.1, 15.0, 1.1),
            };

            let yaw = f32::from(yaw_mrad) * 0.001;
            let pitch = (f32::from(pitch_mrad) * 0.001).clamp(-1.5, 1.5);
            let aim_dir = Vec3::new(
                yaw.sin() * pitch.cos(),
                pitch.sin(),
                -yaw.cos() * pitch.cos(),
            )
            .normalize_or_zero();
            let eye = player_pos + Vec3::new(0.0, 1.52, 0.0);

            let mut best_hit: Option<(u16, f32)> = None;
            for (&slot, npc) in &st.npcs {
                if !npc.alive || npc.team == TEAM_NASSAU {
                    continue;
                }
                let Some(ent) = ctx.world.get(npc.entity) else {
                    continue;
                };
                let center = ent.position + Vec3::new(0.0, 0.75, 0.0);
                let to_target = center - eye;
                let along = to_target.dot(aim_dir);
                if along < -0.3 || along > max_range {
                    continue;
                }
                let perp_sq = (to_target - aim_dir * along.max(0.0)).length_squared();
                if perp_sq > hit_radius * hit_radius {
                    continue;
                }
                if eff_weapon == ITEM_FLINTLOCK && !has_line_of_sight(&st.chunks, eye, center) {
                    continue;
                }
                if best_hit.is_none_or(|(_, best_d)| along < best_d) {
                    best_hit = Some((slot, along));
                }
            }

            if let Some((hit_slot, _)) = best_hit {
                let mut loot: Vec<(u8, u32)> = Vec::new();
                let mut downed_pos_fix: Option<(EntityId, u8)> = None;
                if let Some(npc) = st.npcs.get_mut(&hit_slot) {
                    npc.hp -= damage;
                    if npc.hp <= 0.0 {
                        npc.hp = 0.0;
                        npc.alive = false;
                        npc.respawn_ticks = 300;
                        match npc.kind {
                            ENTITY_FISH | ENTITY_CRAB | ENTITY_BOAR | ENTITY_GOAT
                            | ENTITY_PARROT => {
                                // Hunted wildlife remains visible as a downed carcass to harvest.
                                npc.carcass_ticks = 600;
                                downed_pos_fix = Some((npc.entity, npc.kind));
                            }
                            ENTITY_NATIVE => {
                                npc.carcass_ticks = 0;
                                loot.push((BlockId::ORE.0, 2));
                                loot.push((BlockId::COCONUT.0, 1));
                                loot.push((ITEM_PROVISIONS, 1));
                            }
                            _ => {}
                        }
                    }
                }
                if let Some((ent_id, kind)) = downed_pos_fix {
                    let seed = st.chunks.world_seed;
                    if let Some(ent) = ctx.world.get_mut(ent_id) {
                        ent.velocity = Vec3::ZERO;
                        if kind == ENTITY_FISH {
                            ent.position.y = SEA_LEVEL as f32 - 0.12;
                        } else if kind == ENTITY_PARROT
                            && let Some(map) = st.chunks.map()
                        {
                            ent.position.y = st
                                .chunks
                                .ground_surface_y(
                                    ent.position.x.floor() as i32,
                                    ent.position.z.floor() as i32,
                                )
                                .max(chunks::island_ground_y(
                                    ent.position.x.floor() as i32,
                                    ent.position.z.floor() as i32,
                                    seed,
                                    map,
                                ));
                        }
                    }
                }
                if !loot.is_empty() {
                    if let Some(s) = st.players.get_mut(&pid) {
                        for (item, qty) in loot {
                            *s.inventory.entry(item).or_insert(0) += qty;
                        }
                    }
                    st.enqueue_inventory_sync(pid);
                }
                if eff_weapon != 0 {
                    consume_tool_durability(st, pid, eff_weapon);
                }
            }
        }
        SandboxAction::HarvestCarcass {
            yaw_mrad,
            pitch_mrad,
        } => {
            let yaw = f32::from(yaw_mrad) * 0.001;
            let pitch = (f32::from(pitch_mrad) * 0.001).clamp(-1.5, 1.5);
            let aim_dir = Vec3::new(
                yaw.sin() * pitch.cos(),
                pitch.sin(),
                -yaw.cos() * pitch.cos(),
            )
            .normalize_or_zero();
            let eye = player_pos + Vec3::new(0.0, 1.45, 0.0);

            let mut best_carcass: Option<(u16, f32)> = None;
            for (&slot, npc) in &st.npcs {
                if npc.alive || npc.carcass_ticks == 0 {
                    continue;
                }
                let Some(ent) = ctx.world.get(npc.entity) else {
                    continue;
                };
                let dist = player_pos.distance(ent.position);
                if dist > 4.2 {
                    continue;
                }
                let to_c = (ent.position + Vec3::new(0.0, 0.35, 0.0)) - eye;
                let along = to_c.dot(aim_dir);
                let in_cone =
                    along > 0.0 && (to_c - aim_dir * along).length_squared() <= 1.65 * 1.65;
                if !in_cone && dist > 2.4 {
                    continue;
                }
                if best_carcass.is_none_or(|(_, best_d)| dist < best_d) {
                    best_carcass = Some((slot, dist));
                }
            }

            if let Some((slot, _)) = best_carcass {
                let mut loot: Vec<(u8, u32)> = Vec::new();
                if let Some(npc) = st.npcs.get_mut(&slot) {
                    npc.carcass_ticks = 0;
                    match npc.kind {
                        ENTITY_FISH => loot.push((ITEM_PROVISIONS, 2)),
                        ENTITY_CRAB => loot.push((ITEM_PROVISIONS, 1)),
                        ENTITY_BOAR => {
                            loot.push((ITEM_PROVISIONS, 3));
                            loot.push((BlockId::THATCH.0, 2));
                        }
                        ENTITY_GOAT => {
                            loot.push((ITEM_PROVISIONS, 2));
                            loot.push((BlockId::THATCH.0, 2));
                        }
                        ENTITY_PARROT => {
                            loot.push((ITEM_PROVISIONS, 1));
                            loot.push((BlockId::COCONUT.0, 2));
                        }
                        _ => {}
                    }
                }
                if let Some(s) = st.players.get_mut(&pid) {
                    s.shot_seq = s.shot_seq.wrapping_add(1);
                    for (item, qty) in loot {
                        let slot = s.inventory.entry(item).or_insert(0);
                        *slot = slot.saturating_add(qty);
                    }
                }
                st.enqueue_inventory_sync(pid);
            }
        }
        SandboxAction::ConsumeItem { item_id } => {
            let (heal_hp, heal_stam, heal_hunger) = match item_id {
                x if x == BlockId::COCONUT.0 => (22.0, 38.0, 25.0),
                ITEM_PROVISIONS => (48.0, 60.0, 55.0),
                _ => return,
            };
            let max_hp = st.max_hp;
            let max_stamina = st.max_stamina;
            let Some(s) = st.players.get_mut(&pid) else {
                return;
            };
            let qty = s.inventory.get(&item_id).copied().unwrap_or(0);
            if qty == 0 || (s.hp >= max_hp && s.stamina >= max_stamina && s.hunger >= 99.5) {
                return;
            }
            if qty == 1 {
                s.inventory.remove(&item_id);
            } else {
                s.inventory.insert(item_id, qty - 1);
            }
            s.hp = (s.hp + heal_hp).min(max_hp);
            s.stamina = (s.stamina + heal_stam).min(max_stamina);
            s.hunger = (s.hunger + heal_hunger).min(100.0);
            st.enqueue_inventory_sync(pid);
            st.enqueue_vitals_if_changed(pid);
        }
        SandboxAction::ToggleDoor { wx, wy, wz } => {
            if !st.chunks.is_within_bounds(wx, wy, wz) {
                return;
            }
            let target = Vec3::new(wx as f32 + 0.5, wy as f32 + 0.5, wz as f32 + 0.5);
            if player_pos.distance(target) > cfg.reach_distance {
                return;
            }
            let cur = st.chunks.get_block(wx, wy, wz);
            let next = match cur {
                BlockId::DOOR_CLOSED => BlockId::DOOR_OPEN,
                BlockId::DOOR_OPEN => BlockId::DOOR_CLOSED,
                _ => return,
            };
            // Collect stacked door blocks (1-tall or 2-tall doorway) matching `cur`.
            let mut cells = vec![(wx, wy, wz)];
            for dy in [-1, 1] {
                let ny = wy + dy;
                if (0..CHUNK_HEIGHT as i32).contains(&ny) && st.chunks.get_block(wx, ny, wz) == cur
                {
                    cells.push((wx, ny, wz));
                }
            }
            if next == BlockId::DOOR_CLOSED {
                let occupied = cells.iter().any(|&(cx, cy, cz)| {
                    let player_in_cell = st.players.values().any(|s| {
                        ctx.world.get(s.entity).is_some_and(|e| {
                            let (fy, hy) = body_y_range(e.position.y, st.player_height);
                            e.position.x.floor() as i32 == cx
                                && e.position.z.floor() as i32 == cz
                                && (fy..=hy).contains(&cy)
                        })
                    });
                    let npc_in_cell = st.npcs.values().any(|n| {
                        n.alive
                            && ctx.world.get(n.entity).is_some_and(|e| {
                                let (fy, hy) = body_y_range(e.position.y, st.player_height);
                                e.position.x.floor() as i32 == cx
                                    && e.position.z.floor() as i32 == cz
                                    && (fy..=hy).contains(&cy)
                            })
                    });
                    player_in_cell || npc_in_cell
                });
                if occupied {
                    return;
                }
            }
            for (cx, cy, cz) in cells {
                let was_placed = st.chunks.is_placed(cx, cy, cz);
                if let Some(delta) = st.chunks.set_block(cx, cy, cz, next, was_placed)
                    && let Some((coord, _, _, _)) = world_to_chunk(cx, cy, cz)
                {
                    st.broadcast_block_delta(coord, &delta);
                }
            }
        }
        SandboxAction::Smelt { wx, wy, wz } => {
            if !st.chunks.is_within_bounds(wx, wy, wz)
                || st.chunks.get_block(wx, wy, wz) != BlockId::FURNACE
            {
                return;
            }
            let target = Vec3::new(wx as f32 + 0.5, wy as f32 + 0.5, wz as f32 + 0.5);
            if player_pos.distance(target) > cfg.reach_distance {
                return;
            }
            let outcome = {
                let Some(s) = st.players.get_mut(&pid) else {
                    return;
                };
                let ore = s.inventory.get(&BlockId::ORE.0).copied().unwrap_or(0);
                let wood = s.inventory.get(&BlockId::WOOD.0).copied().unwrap_or(0);
                let planks = s.inventory.get(&BlockId::PLANKS.0).copied().unwrap_or(0);
                let coconuts = s.inventory.get(&BlockId::COCONUT.0).copied().unwrap_or(0);
                if ore >= 1 && (wood >= 1 || planks >= 1) {
                    let fuel = if wood >= 1 {
                        BlockId::WOOD.0
                    } else {
                        BlockId::PLANKS.0
                    };
                    if ore == 1 {
                        s.inventory.remove(&BlockId::ORE.0);
                    } else {
                        s.inventory.insert(BlockId::ORE.0, ore - 1);
                    }
                    let f_left = s
                        .inventory
                        .get(&fuel)
                        .copied()
                        .unwrap_or(0)
                        .saturating_sub(1);
                    if f_left == 0 {
                        s.inventory.remove(&fuel);
                    } else {
                        s.inventory.insert(fuel, f_left);
                    }
                    let out = s.inventory.entry(ITEM_IRON_INGOT).or_insert(0);
                    *out = out.saturating_add(1);
                    Some("Smelted 1 Iron Ingot")
                } else if coconuts >= 2 {
                    if coconuts == 2 {
                        s.inventory.remove(&BlockId::COCONUT.0);
                    } else {
                        s.inventory.insert(BlockId::COCONUT.0, coconuts - 2);
                    }
                    let out = s.inventory.entry(ITEM_PROVISIONS).or_insert(0);
                    *out = out.saturating_add(1);
                    Some("Cooked 1 Provisions")
                } else {
                    None
                }
            };
            if let Some(msg) = outcome {
                st.enqueue_inventory_sync(pid);
                st.enqueue_event_notice(pid, EVENT_NOTICE_SMELT, msg);
            } else {
                st.enqueue_event_notice(
                    pid,
                    EVENT_NOTICE_SMELT,
                    "Furnace needs 1 Ore + 1 Wood/Planks, or 2 Coconuts",
                );
            }
        }
        SandboxAction::SetBed { wx, wy, wz } => {
            if !st.chunks.is_within_bounds(wx, wy, wz)
                || st.chunks.get_block(wx, wy, wz) != BlockId::BED
            {
                return;
            }
            let target = Vec3::new(wx as f32 + 0.5, wy as f32 + 0.5, wz as f32 + 0.5);
            if player_pos.distance(target) > cfg.reach_distance {
                return;
            }
            if let Some(s) = st.players.get_mut(&pid) {
                s.bed_pos = Some((wx, wy, wz));
            }
            st.enqueue_vitals_if_changed(pid);
            st.enqueue_event_notice(
                pid,
                EVENT_NOTICE_BED,
                format!("Respawn bed set at ({wx}, {wy}, {wz})"),
            );
        }
        SandboxAction::SendChat { len, bytes } => {
            let Some(text) = sanitize_chat_text(&bytes, len) else {
                return;
            };
            let now = st.tick_counter;
            let (sender, allowed) = {
                let Some(s) = st.players.get_mut(&pid) else {
                    return;
                };
                if s.last_chat_tick != 0
                    && now.saturating_sub(s.last_chat_tick) < CHAT_COOLDOWN_TICKS
                {
                    (s.display_name.clone(), false)
                } else {
                    s.last_chat_tick = now;
                    (s.display_name.clone(), true)
                }
            };
            if allowed {
                st.broadcast_chat(pid, sender, text);
            } else {
                st.enqueue_event_notice(
                    pid,
                    EVENT_NOTICE_RATE_LIMIT,
                    "Slow down! Chat is rate-limited.",
                );
            }
        }
    }
}

fn has_nearby_workbench(chunks: &ChunkWorld, pos: Vec3, radius: i32) -> bool {
    let bx = pos.x.floor() as i32;
    let by = pos.y.floor() as i32;
    let bz = pos.z.floor() as i32;
    for dz in -radius..=radius {
        for dy in -2..=3 {
            for dx in -radius..=radius {
                if chunks.get_block(bx + dx, by + dy, bz + dz) == BlockId::WORKBENCH {
                    return true;
                }
            }
        }
    }
    false
}

fn has_line_of_sight(chunks: &ChunkWorld, from: Vec3, to: Vec3) -> bool {
    let delta = to - from;
    let dist = delta.length();
    if dist <= 0.4 {
        return true;
    }
    let steps = (dist * 3.0).ceil() as i32;
    for i in 1..steps {
        let t = (i as f32) / (steps as f32);
        let p = from + delta * t;
        if chunks
            .get_block(p.x.floor() as i32, p.y.floor() as i32, p.z.floor() as i32)
            .is_solid()
        {
            return false;
        }
    }
    true
}

#[cfg(test)]
mod tests {
    use std::time::{SystemTime, UNIX_EPOCH};

    use sim::Sim;

    use super::*;
    use crate::chunks::{ChunkCoord, decode_rle, encode_rle, world_to_chunk};

    #[test]
    fn write_read_entity_roundtrip() {
        let mut sim =
            Sim::<SandboxRules>::new(&MapData::default(), SandboxConfig::test_fixture(), 7, 30);
        sim.join(PlayerId(1), &JoinData::default());
        let id = sim.state.players[&PlayerId(1)].entity;
        let mut w = FieldWriter::default();
        sim.write_entity(id, &mut w);
        let mut r = sim::FieldReader::new(w.as_bytes());
        let f = read_entity(&mut r).expect("decoded");
        assert!(r.is_empty());
        assert_eq!(f.owner, 1);
        assert!(f.hp > 0.0);
        assert!(f.alive);
        assert!(read_entity(&mut sim::FieldReader::new(&w.as_bytes()[..8])).is_none());
    }

    #[test]
    fn negative_world_coords_map_with_euclidean_division() {
        let (coord, lx, ly, lz) = world_to_chunk(-1, 3, -17).expect("in bounds");
        assert_eq!(coord, ChunkCoord { cx: -1, cz: -2 });
        assert_eq!((lx, ly, lz), (15, 3, 15));
        assert!(world_to_chunk(0, -1, 0).is_none());
        assert!(world_to_chunk(0, CHUNK_HEIGHT as i32, 0).is_none());
    }

    #[test]
    fn rle_round_trips_and_stays_under_budget() {
        let world = ChunkWorld::new(42, 0, SandboxMap::test_fixture());
        let snap = world.all_snapshots().pop().expect("one chunk");
        let encoded = snap.encode();
        assert!(
            encoded.len() < 16_384,
            "encoded 64Y chunk snapshot must stay under 16 KB (got {} B)",
            encoded.len()
        );
        let WorldMsg::ChunkSnapshot { rle_blocks, .. } = snap else {
            panic!("expected snapshot");
        };
        let decoded = decode_rle(&rle_blocks).expect("valid rle");
        assert_eq!(decoded.len(), chunks::CHUNK_VOLUME);
        assert_eq!(encode_rle(&decoded), rle_blocks);

        assert!(decode_rle(&[1]).is_err());
        assert!(decode_rle(&[0, 1]).is_err());
    }

    #[test]
    fn two_players_replicate_block_change_and_persist_across_restart() {
        let cfg = SandboxConfig::test_fixture();
        let mut sim = Sim::<SandboxRules>::new(&MapData::default(), cfg.clone(), 7, 20);
        let p1 = PlayerId(1);
        let p2 = PlayerId(2);
        sim.join(
            p1,
            &JoinData {
                name: "alice".into(),
            },
        );
        sim.join(p2, &JoinData { name: "bob".into() });

        // Both players receive initial InventorySync + nearest ChunkSnapshots; apply p2's messages to a client mirror.
        let mut p2_mirror = ChunkWorld::empty(0);
        let mut saw_inv = false;
        for raw in sim.drain_client_payloads(p2) {
            let msg = WorldMsg::decode(&raw).expect("valid msg");
            if matches!(msg, WorldMsg::InventorySync { .. }) {
                saw_inv = true;
            }
            p2_mirror.apply_msg(msg).expect("apply snapshot");
        }
        assert!(saw_inv, "join must emit InventorySync");
        let _ = sim.drain_client_payloads(p1);

        let wy = sim.state.chunks.surface_y(0, 1) as i32;
        let place_input = SandboxInput {
            action_seq: 1,
            action: SandboxAction::PlaceBlock {
                wx: 0,
                wy,
                wz: 1,
                block: BlockId::WOOD.0,
            },
            ..Default::default()
        };
        let events = sim.tick(BTreeMap::from([(p1, place_input)]));
        assert!(matches!(
            events.as_slice(),
            [SandboxEvent::BlockChanged {
                wx: 0,
                wz: 1,
                block,
                ..
            }] if *block == BlockId::WOOD.0
        ));

        // Player 1 receives BlockDelta + InventorySync + ActionAck; Player 2 receives BlockDelta (+ streamed chunks).
        let p1_msgs: Vec<WorldMsg> = sim
            .drain_client_payloads(p1)
            .into_iter()
            .map(|b| WorldMsg::decode(&b).expect("p1 msg"))
            .collect();
        assert!(
            p1_msgs
                .iter()
                .any(|m| matches!(m, WorldMsg::ActionAck { seq: 1 }))
        );
        assert!(
            p1_msgs
                .iter()
                .any(|m| matches!(m, WorldMsg::InventorySync { .. }))
        );

        let p2_msgs: Vec<WorldMsg> = sim
            .drain_client_payloads(p2)
            .into_iter()
            .map(|b| WorldMsg::decode(&b).expect("p2 msg"))
            .collect();
        assert!(
            p2_msgs
                .iter()
                .any(|m| matches!(m, WorldMsg::BlockDelta { wx: 0, wz: 1, .. }))
        );
        for msg in p2_msgs {
            p2_mirror.apply_msg(msg).expect("apply delta");
        }
        assert_eq!(p2_mirror.get_block(0, wy, 1), BlockId::WOOD);

        // Save dirty chunks + players to temp file, restart server with a different config seed,
        // and verify saved seed + dirty chunk + player inventory/position persist.
        let unique = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .expect("clock")
            .as_nanos();
        let save_path = std::env::temp_dir().join(format!("popgun_sandbox_{unique}.bin"));
        assert_eq!(sim.state.chunks.dirty_chunks().len(), 1);
        sim.state
            .save_to_file(&sim.world, &save_path)
            .expect("save");

        let mut alt_cfg = cfg.clone();
        alt_cfg.world_seed = 999_999;
        let mut wrong_seed = Sim::<SandboxRules>::new(&MapData::default(), alt_cfg, 7, 20);
        assert!(matches!(
            wrong_seed.state.load_from_file(&save_path),
            Err(ChunkError::WorldSeedMismatch { .. })
        ));

        let mut restarted = Sim::<SandboxRules>::new(&MapData::default(), cfg, 7, 20);
        restarted.state.load_from_file(&save_path).expect("load");
        let _ = std::fs::remove_file(&save_path);

        assert_eq!(restarted.state.chunks.world_seed, 0x504f_5047_554e_0001);
        assert_eq!(restarted.state.chunks.get_block(0, wy, 1), BlockId::WOOD);
        assert!(restarted.state.chunks.is_placed(0, wy, 1));
        restarted.join(
            p1,
            &JoinData {
                name: "alice".into(),
            },
        );
        assert_eq!(
            restarted.state.players[&p1].inventory.get(&BlockId::WOOD.0),
            Some(&7),
            "inventory should persist across restart by player name"
        );
    }

    #[test]
    fn dynamic_chunk_streaming_streams_new_chunks_as_player_walks() {
        let cfg = SandboxConfig {
            view_radius_chunks: 1,
            max_chunks_per_tick: 2,
            ..SandboxConfig::test_fixture()
        };
        let mut sim = Sim::<SandboxRules>::new(&MapData::default(), cfg, 13, 20);
        let p1 = PlayerId(1);
        sim.join(
            p1,
            &JoinData {
                name: "walker".into(),
            },
        );
        let _ = sim.drain_client_payloads(p1);

        // Teleport player across chunk border into chunk (3, 0) and tick.
        let ent_id = sim.state.players[&p1].entity;
        if let Some(ent) = sim.world.get_mut(ent_id) {
            ent.position.x = 50.5;
        }
        sim.tick(BTreeMap::new());
        let msgs: Vec<WorldMsg> = sim
            .drain_client_payloads(p1)
            .into_iter()
            .map(|b| WorldMsg::decode(&b).expect("msg"))
            .collect();
        assert!(
            msgs.iter().any(|m| matches!(
                m,
                WorldMsg::ChunkSnapshot {
                    coord: ChunkCoord { cx: 3, cz: 0 },
                    ..
                }
            )),
            "walking into chunk (3, 0) must stream its snapshot"
        );
    }

    #[test]
    fn repeated_input_with_same_action_seq_does_not_duplicate_craft() {
        let cfg = SandboxConfig::test_fixture();
        let mut sim = Sim::<SandboxRules>::new(&MapData::default(), cfg, 11, 20);
        let p1 = PlayerId(1);
        sim.join(
            p1,
            &JoinData {
                name: "crafter".into(),
            },
        );

        let craft_input = SandboxInput {
            action_seq: 1,
            action: SandboxAction::Craft { recipe_id: 0 },
            ..Default::default()
        };
        // Simulate 5 repeated ticks of the same packet under network jitter.
        for _ in 0..5 {
            sim.tick(BTreeMap::from([(p1, craft_input)]));
        }
        let inv = &sim.state.players[&p1].inventory;
        assert_eq!(inv.get(&BlockId::WOOD.0), Some(&6));
        assert_eq!(inv.get(&BlockId::WALL.0), Some(&1));

        // Insufficient materials must fail atomically without mutating inventory.
        for seq in 2..=6u16 {
            sim.tick(BTreeMap::from([(
                p1,
                SandboxInput {
                    action_seq: seq,
                    action: SandboxAction::Craft { recipe_id: 1 },
                    ..Default::default()
                },
            )]));
        }
        let inv = &sim.state.players[&p1].inventory;
        assert_eq!(inv.get(&BlockId::WORKBENCH.0), Some(&1));
        assert_eq!(inv.get(&BlockId::WOOD.0), Some(&2));
        assert_eq!(inv.get(&BlockId::STONE.0), Some(&2));
    }

    #[test]
    fn valheim_structural_stability_collapses_unsupported_bridge() {
        let cfg = SandboxConfig {
            max_support_distance: 2,
            ..SandboxConfig::test_fixture()
        };
        let mut sim = Sim::<SandboxRules>::new(&MapData::default(), cfg, 9, 20);
        let p1 = PlayerId(1);
        sim.join(p1, &JoinData::default());

        let base_y = sim.state.chunks.surface_y(0, 1) as i32;
        // Place pillar at (0, base_y, 1) and cantilever at (1, base_y, 1) -> supported (dist 1 & 2).
        sim.tick(BTreeMap::from([(
            p1,
            SandboxInput {
                action_seq: 1,
                action: SandboxAction::PlaceBlock {
                    wx: 0,
                    wy: base_y,
                    wz: 1,
                    block: BlockId::WOOD.0,
                },
                ..Default::default()
            },
        )]));
        // Elevate cantilever above air: place pillar top at (0, base_y + 1, 1) and overhang at (1, base_y + 1, 1).
        sim.tick(BTreeMap::from([(
            p1,
            SandboxInput {
                action_seq: 2,
                action: SandboxAction::PlaceBlock {
                    wx: 0,
                    wy: base_y + 1,
                    wz: 1,
                    block: BlockId::WOOD.0,
                },
                ..Default::default()
            },
        )]));
        // Attempting to place floating block beyond max_support_distance=2 must be rejected.
        sim.tick(BTreeMap::from([(
            p1,
            SandboxInput {
                action_seq: 3,
                action: SandboxAction::PlaceBlock {
                    wx: 1,
                    wy: base_y + 1,
                    wz: 1,
                    block: BlockId::WOOD.0,
                },
                ..Default::default()
            },
        )]));
        assert_eq!(sim.state.chunks.get_block(1, base_y + 1, 1), BlockId::AIR);

        // Break lower pillar (0, base_y, 1) -> upper pillar (0, base_y + 1, 1) loses ground support and collapses.
        let events = hold_break(&mut sim, p1, (0, base_y, 1), 0, 1, 4);
        assert_eq!(sim.state.chunks.get_block(0, base_y + 1, 1), BlockId::AIR);
        assert!(
            events
                .iter()
                .any(|e| matches!(e, SandboxEvent::StructureCollapsed { wx: 0, wz: 1, .. }))
        );
    }

    #[test]
    fn jumping_into_ceiling_stops_upward_velocity_and_clamps_height() {
        let mut sim =
            Sim::<SandboxRules>::new(&MapData::default(), SandboxConfig::test_fixture(), 5, 20);
        let p1 = PlayerId(1);
        sim.join(p1, &JoinData::default());

        let ent_id = sim.state.players[&p1].entity;
        let start = sim.world.get(ent_id).expect("player").position;
        let bx = start.x.floor() as i32;
        let bz = start.z.floor() as i32;
        let ceiling_y = start.y.floor() as i32 + 2;
        sim.state
            .chunks
            .set_block(bx, ceiling_y, bz, BlockId::STONE, true);

        let jump = SandboxInput {
            buttons: BTN_JUMP,
            ..Default::default()
        };
        let player_height = sim.state.player_height;
        for _ in 0..8 {
            sim.tick(BTreeMap::from([(p1, jump)]));
            let pos = sim.world.get(ent_id).expect("player").position;
            assert!(
                pos.y + player_height <= ceiling_y as f32 + 1e-4,
                "player head {} clipped through ceiling at {}",
                pos.y + player_height,
                ceiling_y
            );
        }
    }

    #[test]
    fn place_block_rejects_solid_overlap_with_player_body_but_allows_torch() {
        let mut sim =
            Sim::<SandboxRules>::new(&MapData::default(), SandboxConfig::test_fixture(), 5, 20);
        let p1 = PlayerId(1);
        sim.join(p1, &JoinData::default());
        sim.state
            .players
            .get_mut(&p1)
            .expect("player")
            .inventory
            .insert(BlockId::TORCH.0, 2);

        let ent_id = sim.state.players[&p1].entity;
        let pos = sim.world.get(ent_id).expect("player").position;
        let bx = pos.x.floor() as i32;
        let by = pos.y.floor() as i32;
        let bz = pos.z.floor() as i32;

        // Placing solid wood inside own feet voxel must be rejected.
        sim.tick(BTreeMap::from([(
            p1,
            SandboxInput {
                action_seq: 1,
                action: SandboxAction::PlaceBlock {
                    wx: bx,
                    wy: by,
                    wz: bz,
                    block: BlockId::WOOD.0,
                },
                ..Default::default()
            },
        )]));
        assert_eq!(sim.state.chunks.get_block(bx, by, bz), BlockId::AIR);
        assert_eq!(
            sim.state.players[&p1].inventory.get(&BlockId::WOOD.0),
            Some(&8)
        );

        // Placing non-solid torch at feet voxel is allowed.
        sim.tick(BTreeMap::from([(
            p1,
            SandboxInput {
                action_seq: 2,
                action: SandboxAction::PlaceBlock {
                    wx: bx,
                    wy: by,
                    wz: bz,
                    block: BlockId::TORCH.0,
                },
                ..Default::default()
            },
        )]));
        assert_eq!(sim.state.chunks.get_block(bx, by, bz), BlockId::TORCH);
    }

    #[test]
    fn replay_determinism_identical_world_hash() {
        let run = || {
            let cfg = SandboxConfig::test_fixture();
            let mut sim = Sim::<SandboxRules>::new(&MapData::default(), cfg, 1234, 20);
            let p1 = PlayerId(1);
            sim.join(p1, &JoinData { name: "det".into() });
            let wy = sim.state.chunks.surface_y(0, 1) as i32;
            for t in 1..=20u16 {
                let action = if t == 5 {
                    SandboxAction::PlaceBlock {
                        wx: 0,
                        wy,
                        wz: 1,
                        block: BlockId::WOOD.0,
                    }
                } else if t == 10 {
                    SandboxAction::Craft { recipe_id: 0 }
                } else {
                    SandboxAction::None
                };
                sim.tick(BTreeMap::from([(
                    p1,
                    SandboxInput {
                        move_x: 1,
                        move_z: 0,
                        buttons: 0,
                        action_seq: t,
                        action,
                    },
                )]));
            }
            sim.state.chunks.state_hash()
        };
        assert_eq!(run(), run());
    }

    #[test]
    fn tropical_spawn_columns_remain_unobstructed() {
        for seed in [9u64, 1234u64, 42u64] {
            let mut sim = Sim::<SandboxRules>::new(
                &MapData::default(),
                SandboxConfig::test_fixture(),
                seed,
                20,
            );
            sim.state
                .chunks
                .ensure_radius(ChunkCoord { cx: 0, cz: 0 }, 1);
            for (wx, wz) in [(0, 0), (2, 0), (0, 1)] {
                let y = sim.state.chunks.surface_y(wx, wz) as i32;
                assert_eq!(sim.state.chunks.get_block(wx, y - 1, wz), BlockId::SAND);
                assert!(
                    !sim.state.chunks.get_block(wx, y, wz).is_solid(),
                    "seed {seed} spawn ({wx},{y},{wz}) feet blocked"
                );
                assert!(
                    !sim.state.chunks.get_block(wx, y + 1, wz).is_solid(),
                    "seed {seed} spawn ({wx},{y},{wz}) head blocked"
                );
            }
        }
    }

    #[test]
    fn caribbean_island_has_reef_jungle_mountain_stream_palms_and_shipwreck() {
        let seed = 0x504f_5047_554e_0001;
        let map = SandboxMap::test_fixture();
        let (beach_h, beach_b) = island_column_info(0, 0, seed, &map);
        assert_eq!((beach_h, beach_b), (SEA_LEVEL + 1, IslandBiome::Beach));

        let (peak_h, peak_b) =
            island_column_info(map.island.center[0], map.island.center[1], seed, &map);
        assert_eq!(peak_b, IslandBiome::Mountain);
        assert!(
            peak_h >= 38,
            "central island mountain peak was only {peak_h}"
        );

        let (jungle_h, jungle_b) = island_column_info(-24, -24, seed, &map);
        assert_eq!(jungle_b, IslandBiome::Jungle);
        assert!(jungle_h > SEA_LEVEL + 2);

        let (_, stream_b) = island_column_info(-16, 2, seed, &map);
        assert_eq!(stream_b, IslandBiome::Stream);

        // Reef ring around island (~90m from center (-46, -46) -> e.g. (20, 18)).
        let (reef_h, reef_b) = island_column_info(18, 18, seed, &map);
        assert_eq!(reef_b, IslandBiome::CoralReef);
        assert!(reef_h < SEA_LEVEL);

        // Shipwreck chests, cannon, and tattered sail exist across chunk boundaries.
        let mut world = ChunkWorld::empty_with_map(seed, map);
        world.ensure_radius(ChunkCoord { cx: 0, cz: 0 }, 3);
        let s = SEA_LEVEL as i32;
        assert_eq!(world.get_block(12, s + 3, 12), BlockId::CHEST);
        assert_eq!(world.get_block(16, s + 2, 12), BlockId::CHEST);
        assert_eq!(world.get_block(21, s + 2, 12), BlockId::CHEST);
        assert_eq!(world.get_block(15, s + 2, 10), BlockId::CANNON);
        assert_eq!(world.get_block(19, s + 5, 12), BlockId::SAIL);
    }

    fn goat_track(seed: u64, ticks: usize) -> Vec<Vec<Vec3>> {
        let mut sim =
            Sim::<SandboxRules>::new(&MapData::default(), SandboxConfig::test_fixture(), seed, 20);
        sim.join(
            PlayerId(1),
            &JoinData {
                name: "herd".into(),
            },
        );
        sim.tick(BTreeMap::new());
        let goats: Vec<u16> = sim
            .state
            .npcs
            .iter()
            .filter(|(_, n)| n.kind == ENTITY_GOAT)
            .map(|(&slot, _)| slot)
            .collect();
        let mut tracks = vec![Vec::new(); goats.len()];
        for cz in -6..=0 {
            for cx in -7..=0 {
                sim.state.chunks.ensure_chunk(ChunkCoord { cx, cz });
            }
        }
        for _ in 0..ticks {
            sim.tick(BTreeMap::new());
            for (track, slot) in tracks.iter_mut().zip(&goats) {
                let ent = sim.state.npcs[slot].entity;
                track.push(sim.world.get(ent).expect("goat").position);
            }
        }
        tracks
    }

    #[test]
    fn goats_roam_dry_lowland_and_slope_deterministically() {
        let map = SandboxMap::test_fixture();
        for seed in [1, 7, 42] {
            let tracks = goat_track(seed, 900);
            assert_eq!(
                tracks,
                goat_track(seed, 900),
                "seed {seed} must be deterministic"
            );
            assert_eq!(tracks.len(), 2);
            for track in &tracks {
                let mut cells = BTreeSet::new();
                for p in track {
                    let (wx, wz) = (p.x.floor() as i32, p.z.floor() as i32);
                    let (_, biome) = island_column_info(wx, wz, seed, &map);
                    assert_ne!(
                        biome,
                        IslandBiome::Stream,
                        "seed {seed}: goat in stream at {p:?}"
                    );
                    assert!(
                        map.stream_flow_dir(wx, wz).is_none(),
                        "seed {seed}: goat in stream at {p:?}"
                    );
                    assert!(
                        p.y >= (SEA_LEVEL + 2) as f32,
                        "seed {seed}: goat not dry at {p:?}"
                    );
                    cells.insert((wx / 2, wz / 2));
                }
                assert!(
                    cells.len() >= 8,
                    "seed {seed}: goat roams {} spots",
                    cells.len()
                );
            }
            let low = tracks[0][0].y.max(tracks[0][tracks[0].len() - 1].y);
            let up = tracks[1][0].y.min(tracks[1][tracks[1].len() - 1].y);
            assert!(
                up > low + 3.0,
                "seed {seed}: slope goat {up} vs lowland {low}"
            );
        }
    }

    #[test]
    fn goat_respawns_on_dry_ground_near_home() {
        for seed in [1, 7, 42] {
            let mut sim = Sim::<SandboxRules>::new(
                &MapData::default(),
                SandboxConfig::test_fixture(),
                seed,
                20,
            );
            sim.join(
                PlayerId(1),
                &JoinData {
                    name: "herd".into(),
                },
            );
            sim.tick(BTreeMap::new());
            for cz in -6..=0 {
                for cx in -7..=0 {
                    sim.state.chunks.ensure_chunk(ChunkCoord { cx, cz });
                }
            }
            let goats: Vec<u16> = sim
                .state
                .npcs
                .iter()
                .filter(|(_, n)| n.kind == ENTITY_GOAT)
                .map(|(&slot, _)| slot)
                .collect();
            for slot in goats {
                let npc = sim.state.npcs.get_mut(&slot).expect("npc");
                npc.alive = false;
                npc.carcass_ticks = 0;
                npc.respawn_ticks = 1;
                let home = npc.home;
                sim.tick(BTreeMap::new());
                let npc = &sim.state.npcs[&slot];
                assert!(npc.alive);
                let pos = sim.world.get(npc.entity).expect("goat").position;
                assert!(
                    goat_can_stand(
                        &sim.state.chunks,
                        sim.state.chunks.map().expect("map"),
                        seed,
                        pos.x,
                        pos.z,
                        sim.state.player_height,
                    ),
                    "seed {seed}: {pos:?}"
                );
                assert!((pos.x - home.x).abs() < 9.0 && (pos.z - home.z).abs() < 9.0);
            }
        }
    }

    #[test]
    fn shipwreck_chest_combat_hurricane_and_nassau_settlement_tiers() {
        let mut sim =
            Sim::<SandboxRules>::new(&MapData::default(), SandboxConfig::test_fixture(), 7, 20);
        let p1 = PlayerId(1);
        sim.join(
            p1,
            &JoinData {
                name: "jack".into(),
            },
        );
        sim.tick(BTreeMap::new());
        assert!(sim.state.npcs.len() >= 13, "fauna & natives must spawn");

        // Move castaway onto shipwreck quarterdeck and loot Captain's chest at CHEST_POS.
        let ent_id = sim.state.players[&p1].entity;
        sim.state
            .chunks
            .ensure_radius(ChunkCoord { cx: 1, cz: 1 }, 1);
        sim.world.get_mut(ent_id).expect("ent").position =
            Vec3::new(11.5, CHEST_POS.1 as f32, 12.5);
        act(&mut sim, p1, 1, open_chest(CHEST_POS));
        assert_eq!(
            sim.state
                .chunks
                .get_block(CHEST_POS.0, CHEST_POS.1, CHEST_POS.2),
            BlockId::CHEST
        );
        let (rev, items) = latest_chest_sync(&mut sim, p1).expect("chest sync");
        assert_eq!(rev, 0);
        assert_eq!(items.get(&ITEM_PICKAXE), Some(&1));
        assert_eq!(items.get(&ITEM_CUTLASS), Some(&1));

        // Build Harbor Pier + Shipyard + Town structures -> unlock Tier 4 ("Second Nassau": 3 ships + Pirates + Ladies).
        let build_y = SEA_LEVEL as i32 + 2;
        for z in 0..14 {
            sim.state
                .chunks
                .set_block(2, build_y, z, BlockId::PLANKS, true);
        }
        sim.state
            .chunks
            .set_block(3, build_y, 0, BlockId::WORKBENCH, true);
        sim.state
            .chunks
            .set_block(3, build_y, 1, BlockId::WORKBENCH, true);
        sim.state
            .chunks
            .set_block(3, build_y, 2, BlockId::SAIL, true);
        sim.state
            .chunks
            .set_block(3, build_y, 3, BlockId::CANNON, true);
        for x in 0..18 {
            sim.state
                .chunks
                .set_block(x - 2, build_y, -2, BlockId::WALL, true);
        }
        assert!(sim.state.recompute_settlement());
        assert_eq!(sim.state.settlement_tier, 4);
        assert_eq!(sim.state.ships_anchored, 3);
        sim.tick(BTreeMap::new());
        assert!(
            sim.state.npcs.values().any(|n| n.kind == ENTITY_PIRATE_NPC),
            "pirate crew NPC must arrive"
        );
        assert!(
            sim.state.npcs.values().any(|n| n.kind == ENTITY_LADY_NPC),
            "18th-century period ladies must arrive"
        );
    }

    const CHEST_POS: BlockPos = (12, SEA_LEVEL as i32 + 3, 12);

    fn open_chest(pos: BlockPos) -> SandboxAction {
        SandboxAction::OpenChest {
            wx: pos.0,
            wy: pos.1,
            wz: pos.2,
            ticket: 1,
        }
    }

    fn transfer(item: u8, qty: u32, to_chest: bool, rev: u32) -> SandboxAction {
        SandboxAction::ChestTransfer {
            wx: CHEST_POS.0,
            wy: CHEST_POS.1,
            wz: CHEST_POS.2,
            item,
            qty,
            to_chest,
            rev,
        }
    }

    fn act(sim: &mut Sim<SandboxRules>, p: PlayerId, seq: u16, action: SandboxAction) {
        sim.tick(BTreeMap::from([(
            p,
            SandboxInput {
                action_seq: seq,
                action,
                ..Default::default()
            },
        )]));
    }

    /// Drains `p`'s payloads, keeping only chest messages in arrival order.
    fn drain_chest_msgs(sim: &mut Sim<SandboxRules>, p: PlayerId) -> Vec<WorldMsg> {
        sim.drain_client_payloads(p)
            .into_iter()
            .map(|b| WorldMsg::decode(&b).expect("msg"))
            .filter(|m| matches!(m, WorldMsg::ChestSync { .. } | WorldMsg::ChestClosed { .. }))
            .collect()
    }

    fn latest_chest_sync(
        sim: &mut Sim<SandboxRules>,
        p: PlayerId,
    ) -> Option<(u32, BTreeMap<u8, u32>)> {
        drain_chest_msgs(sim, p)
            .into_iter()
            .rev()
            .find_map(|m| match m {
                WorldMsg::ChestSync { rev, items, .. } => Some((rev, items.into_iter().collect())),
                _ => None,
            })
    }

    fn chest_sim_with_two_players() -> (Sim<SandboxRules>, PlayerId, PlayerId) {
        let mut sim =
            Sim::<SandboxRules>::new(&MapData::default(), SandboxConfig::test_fixture(), 7, 20);
        let (p1, p2) = (PlayerId(1), PlayerId(2));
        sim.join(p1, &JoinData::default());
        sim.join(p2, &JoinData::default());
        sim.state
            .chunks
            .ensure_radius(ChunkCoord { cx: 1, cz: 1 }, 1);
        for (p, x) in [(p1, 11.5), (p2, 13.5)] {
            let ent = sim.state.players[&p].entity;
            sim.world.get_mut(ent).expect("ent").position = Vec3::new(x, CHEST_POS.1 as f32, 12.5);
        }
        (sim, p1, p2)
    }

    #[test]
    fn chest_two_way_transfer_is_transactional_and_rejects_stale_views() {
        let (mut sim, p1, p2) = chest_sim_with_two_players();
        act(&mut sim, p1, 1, open_chest(CHEST_POS));
        act(&mut sim, p2, 1, open_chest(CHEST_POS));
        let (rev, _) = latest_chest_sync(&mut sim, p2).expect("p2 view");
        assert_eq!(rev, 0);

        // p1 withdraws the pickaxe; both viewers (and only viewers) get the new revision.
        let _ = drain_chest_msgs(&mut sim, p1);
        act(&mut sim, p1, 2, transfer(ITEM_PICKAXE, 1, false, 0));
        assert_eq!(
            sim.state.players[&p1].inventory.get(&ITEM_PICKAXE),
            Some(&1)
        );
        let (rev1, items) = latest_chest_sync(&mut sim, p1).expect("p1 sync");
        assert_eq!((rev1, items.contains_key(&ITEM_PICKAXE)), (1, false));
        let (rev2, _) = latest_chest_sync(&mut sim, p2).expect("p2 sync");
        assert_eq!(rev2, 1);

        // p2 still holds the old revision: rejected, no duplicate, and receives a fresh view.
        act(&mut sim, p2, 2, transfer(ITEM_CUTLASS, 1, false, 0));
        assert_eq!(sim.state.players[&p2].inventory.get(&ITEM_CUTLASS), None);
        assert_eq!(latest_chest_sync(&mut sim, p2).map(|v| v.0), Some(1));
        // With the fresh revision it succeeds; asking for more than exists never goes through.
        act(&mut sim, p2, 3, transfer(ITEM_CUTLASS, 2, false, 1));
        assert_eq!(sim.state.players[&p2].inventory.get(&ITEM_CUTLASS), None);
        act(&mut sim, p2, 4, transfer(ITEM_CUTLASS, 1, false, 1));
        assert_eq!(
            sim.state.players[&p2].inventory.get(&ITEM_CUTLASS),
            Some(&1)
        );
        // Depositing something the bag does not own is rejected.
        act(&mut sim, p2, 5, transfer(ITEM_FLINTLOCK, 1, true, 2));
        assert_eq!(sim.state.chests[&CHEST_POS].get(&ITEM_FLINTLOCK), Some(&1));

        // Whole stack back into the chest; a chest-outsider (not opened) cannot transfer at all.
        act(&mut sim, p2, 6, transfer(ITEM_CUTLASS, 1, true, 2));
        assert_eq!(sim.state.chests[&CHEST_POS].get(&ITEM_CUTLASS), Some(&1));
        let (p1_bag, chest) = (
            &sim.state.players[&p1].inventory,
            &sim.state.chests[&CHEST_POS],
        );
        assert_eq!(p1_bag.get(&ITEM_PICKAXE), Some(&1));
        assert_eq!(chest.get(&ITEM_PICKAXE), None);
        act(&mut sim, p1, 3, SandboxAction::CloseChest);
        assert_eq!(sim.state.players[&p1].open_chest, None);
        act(&mut sim, p1, 4, transfer(ITEM_PICKAXE, 1, true, 3));
        assert_eq!(sim.state.chests[&CHEST_POS].get(&ITEM_PICKAXE), None);
    }

    #[test]
    fn chest_closes_on_distance_and_death_and_rejects_far_open() {
        let (mut sim, p1, p2) = chest_sim_with_two_players();
        act(&mut sim, p1, 1, open_chest(CHEST_POS));
        act(&mut sim, p2, 1, open_chest(CHEST_POS));
        let _ = drain_chest_msgs(&mut sim, p1);
        let ent = sim.state.players[&p1].entity;
        sim.world.get_mut(ent).expect("ent").position = Vec3::new(40.5, CHEST_POS.1 as f32, 12.5);
        sim.tick(BTreeMap::new());
        assert_eq!(sim.state.players[&p1].open_chest, None);
        assert!(
            drain_chest_msgs(&mut sim, p1)
                .iter()
                .any(|m| matches!(m, WorldMsg::ChestClosed { ticket: 1 }))
        );
        act(&mut sim, p1, 2, open_chest(CHEST_POS));
        assert_eq!(sim.state.players[&p1].open_chest, None);

        sim.state.players.get_mut(&p2).expect("p2").alive = false;
        sim.tick(BTreeMap::new());
        assert_eq!(sim.state.players[&p2].open_chest, None);

        // A chest block that vanished closes the view of the remaining viewer.
        let (mut sim, p1, _) = chest_sim_with_two_players();
        act(&mut sim, p1, 1, open_chest(CHEST_POS));
        sim.state
            .chunks
            .set_block(CHEST_POS.0, CHEST_POS.1, CHEST_POS.2, BlockId::AIR, false);
        sim.tick(BTreeMap::new());
        assert_eq!(sim.state.players[&p1].open_chest, None);
    }

    fn drain_lid_msgs(sim: &mut Sim<SandboxRules>, p: PlayerId) -> Vec<bool> {
        sim.drain_client_payloads(p)
            .into_iter()
            .filter_map(|b| match WorldMsg::decode(&b).expect("msg") {
                WorldMsg::ChestLid { pos, open } if pos == CHEST_POS => Some(open),
                _ => None,
            })
            .collect()
    }

    #[test]
    fn lid_opens_for_first_viewer_closes_for_last_and_replays_to_late_joiners() {
        let (mut sim, p1, p2) = chest_sim_with_two_players();
        sim.tick(BTreeMap::new());
        let _ = (drain_lid_msgs(&mut sim, p1), drain_lid_msgs(&mut sim, p2));

        act(&mut sim, p1, 1, open_chest(CHEST_POS));
        assert_eq!(drain_lid_msgs(&mut sim, p2), [true]);
        act(&mut sim, p2, 1, open_chest(CHEST_POS));
        assert!(drain_lid_msgs(&mut sim, p1).contains(&true));
        let _ = drain_lid_msgs(&mut sim, p2);

        act(&mut sim, p1, 2, SandboxAction::CloseChest);
        assert!(
            !drain_lid_msgs(&mut sim, p2).contains(&false),
            "p2 still views it"
        );
        act(&mut sim, p2, 2, SandboxAction::CloseChest);
        assert_eq!(drain_lid_msgs(&mut sim, p1), [false]);

        act(&mut sim, p1, 3, open_chest(CHEST_POS));
        let p3 = PlayerId(3);
        sim.join(p3, &JoinData::default());
        for _ in 0..4 {
            sim.tick(BTreeMap::new());
        }
        assert!(
            drain_lid_msgs(&mut sim, p3).contains(&true),
            "late join sees the open lid"
        );

        sim.leave(p1);
        assert!(
            drain_lid_msgs(&mut sim, p2).ends_with(&[false]),
            "disconnect of last viewer closes the lid"
        );
    }

    #[test]
    fn close_is_tagged_with_the_ticket_of_the_session_it_ends() {
        let (mut sim, p1, _) = chest_sim_with_two_players();
        act(&mut sim, p1, 1, open_chest(CHEST_POS));
        let _ = drain_chest_msgs(&mut sim, p1);
        act(&mut sim, p1, 2, SandboxAction::CloseChest);
        act(
            &mut sim,
            p1,
            3,
            SandboxAction::OpenChest {
                wx: CHEST_POS.0,
                wy: CHEST_POS.1,
                wz: CHEST_POS.2,
                ticket: 2,
            },
        );
        let tickets: Vec<(bool, u16)> = drain_chest_msgs(&mut sim, p1)
            .into_iter()
            .map(|m| match m {
                WorldMsg::ChestClosed { ticket } => (true, ticket),
                WorldMsg::ChestSync { ticket, .. } => (false, ticket),
                _ => unreachable!(),
            })
            .collect();
        assert_eq!(tickets, [(true, 1), (false, 2)]);
    }

    #[test]
    fn chests_persist_including_empty_and_v6_rejects_mismatches() {
        let (mut sim, p1, _) = chest_sim_with_two_players();
        act(&mut sim, p1, 1, open_chest(CHEST_POS));
        let items = sim.state.chests[&CHEST_POS].clone();
        let mut nonempty =
            Sim::<SandboxRules>::new(&MapData::default(), SandboxConfig::test_fixture(), 7, 20);
        let saved = sim.state.to_world_save(&sim.world).encode();
        nonempty.state.restore_from_bytes(&saved).expect("v6");
        assert_eq!(nonempty.state.chests[&CHEST_POS], items);
        for (seq, (&item, &qty)) in (2u16..).zip(items.iter()) {
            let rev = u32::from(seq - 2);
            act(&mut sim, p1, seq, transfer(item, qty, false, rev));
        }
        assert!(sim.state.chests[&CHEST_POS].is_empty());

        let bytes = sim.state.to_world_save(&sim.world).encode();
        let mut restored =
            Sim::<SandboxRules>::new(&MapData::default(), SandboxConfig::test_fixture(), 7, 20);
        restored.state.restore_from_bytes(&bytes).expect("v6");
        assert!(restored.state.chests[&CHEST_POS].is_empty());
        let p = PlayerId(1);
        restored.join(p, &JoinData::default());
        restored
            .state
            .chunks
            .ensure_radius(ChunkCoord { cx: 1, cz: 1 }, 1);
        let ent = restored.state.players[&p].entity;
        restored.world.get_mut(ent).expect("ent").position =
            Vec3::new(11.5, CHEST_POS.1 as f32, 12.5);
        act(&mut restored, p, 1, open_chest(CHEST_POS));
        assert!(
            restored.state.chests[&CHEST_POS].is_empty(),
            "never refilled"
        );

        // Unsupported schema versions are rejected (only v6 migration and v7 current are accepted).
        for bad_ver in [3u32, 4, 5, 8] {
            let mut bad = sim.state.to_world_save(&sim.world);
            bad.schema_version = bad_ver;
            let err = WorldSave::decode(&bitcode::encode(&bad)).unwrap_err();
            assert!(
                matches!(err, ChunkError::UnsupportedSchemaVersion(v, _) if v == bad_ver),
                "expected UnsupportedSchemaVersion({bad_ver}), got {err:?}"
            );
        }

        // Wrong map_hash -> hard error.
        let mut wrong_map_save = sim.state.to_world_save(&sim.world);
        wrong_map_save.map_hash ^= 1;
        let wrong_map_bytes = wrong_map_save.encode();
        let mut sim_map_err =
            Sim::<SandboxRules>::new(&MapData::default(), SandboxConfig::test_fixture(), 7, 20);
        assert!(matches!(
            sim_map_err.state.restore_from_bytes(&wrong_map_bytes),
            Err(ChunkError::MapHashMismatch { .. })
        ));

        // Wrong world_seed -> hard error.
        let mut alt_cfg = SandboxConfig::test_fixture();
        alt_cfg.world_seed ^= 1;
        let mut sim_seed_err = Sim::<SandboxRules>::new(&MapData::default(), alt_cfg, 7, 20);
        assert!(matches!(
            sim_seed_err.state.restore_from_bytes(&bytes),
            Err(ChunkError::WorldSeedMismatch { .. })
        ));

        // Missing map -> hard error on restore.
        let no_map_cfg = SandboxConfig {
            map: None,
            ..SandboxConfig::test_fixture()
        };
        let mut sim_no_map = Sim::<SandboxRules>::new(&MapData::default(), no_map_cfg, 7, 20);
        assert!(matches!(
            sim_no_map.state.restore_from_bytes(&bytes),
            Err(ChunkError::MissingMap)
        ));
    }

    #[test]
    fn rock_needs_selected_owned_pickaxe_and_starter_can_craft_one() {
        let mut sim =
            Sim::<SandboxRules>::new(&MapData::default(), SandboxConfig::test_fixture(), 33, 20);
        let p1 = PlayerId(1);
        sim.join(p1, &JoinData::default());
        let sy = sim.state.chunks.surface_y(0, 1) as i32;
        let rock = (0, sy, 1);
        for block in [BlockId::STONE, BlockId::ORE] {
            sim.state
                .chunks
                .set_block(rock.0, rock.1, rock.2, block, false);
            hold_break(&mut sim, p1, rock, 0, 1, 1);
            assert_eq!(sim.state.chunks.get_block(rock.0, rock.1, rock.2), block);
        }
        // Selecting a pickaxe that is not owned does not count either.
        hold_break(&mut sim, p1, rock, ITEM_PICKAXE, 2, 500);
        assert_eq!(
            sim.state.chunks.get_block(rock.0, rock.1, rock.2),
            BlockId::ORE
        );

        // Starter bag crafts a pickaxe (recipe 11) and a workbench, then breaks rock.
        act(&mut sim, p1, 900, SandboxAction::Craft { recipe_id: 11 });
        act(&mut sim, p1, 901, SandboxAction::Craft { recipe_id: 1 });
        let bag = &sim.state.players[&p1].inventory;
        assert_eq!(bag.get(&ITEM_PICKAXE), Some(&1));
        assert_eq!(bag.get(&BlockId::WORKBENCH.0), Some(&1));
        hold_break(&mut sim, p1, rock, ITEM_PICKAXE, 3, 1000);
        assert_eq!(
            sim.state.chunks.get_block(rock.0, rock.1, rock.2),
            BlockId::AIR
        );
    }

    #[test]
    fn bedrock_is_unbreakable_and_deep_caves_and_tunnels_work_in_3d() {
        let seed = 42;
        let map = SandboxMap::test_fixture();
        let mut world = ChunkWorld::empty_with_map(seed, map.clone());
        world.ensure_radius(ChunkCoord { cx: -3, cz: -3 }, 2);

        let mut cave_air_under_roof = 0usize;
        let mut deep_ore = 0usize;
        let mut max_rle_bytes = 0usize;
        for cz in -4..=-2 {
            for cx in -4..=-2 {
                let coord = ChunkCoord { cx, cz };
                let chunk = crate::chunks::Chunk::generate(coord, seed, &map);
                let rle = crate::chunks::encode_rle(&chunk.blocks);
                max_rle_bytes = max_rle_bytes.max(rle.len());
                assert_eq!(
                    crate::chunks::decode_rle(&rle).expect("rle decode"),
                    chunk.blocks
                );
                for lz in 0..CHUNK_SIZE as u8 {
                    for lx in 0..CHUNK_SIZE as u8 {
                        assert_eq!(
                            chunk.get(lx, 0, lz),
                            BlockId::BEDROCK,
                            "y=0 must always be bedrock"
                        );
                        let wx = cx * CHUNK_SIZE as i32 + lx as i32;
                        let wz = cz * CHUNK_SIZE as i32 + lz as i32;
                        let (h, _) = island_column_info(wx, wz, seed, &map);
                        assert!(
                            chunk.get(lx, h, lz).is_solid(),
                            "surface block must remain intact"
                        );
                        for ly in 2..h {
                            let b = chunk.get(lx, ly, lz);
                            if b == BlockId::AIR {
                                cave_air_under_roof += 1;
                            } else if b == BlockId::ORE && ly < SEA_LEVEL - 8 {
                                deep_ore += 1;
                            }
                        }
                    }
                }
            }
        }
        assert!(
            cave_air_under_roof > 500,
            "expected natural underground caves under island, got {cave_air_under_roof} air cells"
        );
        assert!(deep_ore > 100, "expected deep underground ore veins");
        assert!(
            max_rle_bytes < 16_000,
            "128-tall RLE chunk snapshot should stay compact, got {max_rle_bytes} bytes"
        );

        // Bedrock at y=0 cannot be broken even with an owned pickaxe right above it.
        let mut sim =
            Sim::<SandboxRules>::new(&MapData::default(), SandboxConfig::test_fixture(), seed, 20);
        let p1 = PlayerId(1);
        sim.join(p1, &JoinData::default());
        sim.state
            .players
            .get_mut(&p1)
            .expect("p1")
            .inventory
            .insert(ITEM_PICKAXE, 1);
        sim.state.chunks.set_block(0, 1, 0, BlockId::AIR, false);
        sim.state.chunks.set_block(0, 2, 0, BlockId::AIR, false);
        let ent = sim.state.players[&p1].entity;
        sim.world.get_mut(ent).expect("ent").position = Vec3::new(0.5, 1.0, 0.5);
        hold_break(&mut sim, p1, (0, 0, 0), ITEM_PICKAXE, 1, 1);
        assert_eq!(
            sim.state.chunks.get_block(0, 0, 0),
            BlockId::BEDROCK,
            "bedrock at y=0 must never break"
        );
        assert!(break_seconds(BlockId::BEDROCK, ITEM_PICKAXE).is_infinite());

        // Digging a horizontal tunnel under a solid roof preserves the roof and allows 3D movement.
        sim.state.chunks.set_block(1, 1, 0, BlockId::STONE, false);
        sim.state.chunks.set_block(1, 2, 0, BlockId::STONE, false);
        sim.state.chunks.set_block(1, 3, 0, BlockId::STONE, false);
        hold_break(&mut sim, p1, (1, 1, 0), ITEM_PICKAXE, 2, 500);
        hold_break(&mut sim, p1, (1, 2, 0), ITEM_PICKAXE, 3, 1000);
        assert_eq!(sim.state.chunks.get_block(1, 1, 0), BlockId::AIR);
        assert_eq!(sim.state.chunks.get_block(1, 2, 0), BlockId::AIR);
        assert_eq!(
            sim.state.chunks.get_block(1, 3, 0),
            BlockId::STONE,
            "tunnel roof must stay intact"
        );
    }

    /// Holds LMB on `pos` with a fresh `action_seq` every tick starting at `seq`; stops once the
    /// block is gone and returns every emitted event.
    fn hold_break(
        sim: &mut Sim<SandboxRules>,
        p: PlayerId,
        pos: (i32, i32, i32),
        tool: u8,
        hold: u16,
        mut seq: u16,
    ) -> Vec<SandboxEvent> {
        let mut events = Vec::new();
        for _ in 0..400 {
            events.extend(sim.tick(BTreeMap::from([(
                p,
                SandboxInput {
                    action_seq: seq,
                    action: SandboxAction::BreakBlock {
                        wx: pos.0,
                        wy: pos.1,
                        wz: pos.2,
                        tool,
                        hold,
                    },
                    ..Default::default()
                },
            )])));
            seq += 1;
            if sim.state.chunks.get_block(pos.0, pos.1, pos.2) == BlockId::AIR {
                break;
            }
        }
        events
    }

    fn swing(
        sim: &mut Sim<SandboxRules>,
        p: PlayerId,
        pos: (i32, i32, i32),
        tool: u8,
        hold: u16,
        seq: u16,
    ) {
        sim.tick(BTreeMap::from([(
            p,
            SandboxInput {
                action_seq: seq,
                action: SandboxAction::BreakBlock {
                    wx: pos.0,
                    wy: pos.1,
                    wz: pos.2,
                    tool,
                    hold,
                },
                ..Default::default()
            },
        )]));
    }

    #[test]
    fn break_needs_hold_and_matching_tool_is_faster() {
        let mut sim =
            Sim::<SandboxRules>::new(&MapData::default(), SandboxConfig::test_fixture(), 31, 20);
        let p1 = PlayerId(1);
        sim.join(p1, &JoinData::default());
        let sy = sim.state.chunks.surface_y(0, 1) as i32;
        let dirt = (0, sy, 1);
        sim.state
            .chunks
            .set_block(dirt.0, dirt.1, dirt.2, BlockId::DIRT, false);
        sim.state
            .players
            .get_mut(&p1)
            .expect("p1")
            .inventory
            .insert(ITEM_SHOVEL, 1);
        // Quick taps never break, and a stale repeated seq adds nothing.
        for seq in [1, 1, 1] {
            swing(&mut sim, p1, dirt, 0, 1, seq);
        }
        assert_eq!(
            sim.state.chunks.get_block(dirt.0, dirt.1, dirt.2),
            BlockId::DIRT
        );
        sim.state.players.get_mut(&p1).expect("p1").dig = None;
        let t0 = sim.state.tick_counter;
        hold_break(&mut sim, p1, dirt, 0, 1, 10);
        let hand = sim.state.tick_counter - t0;
        sim.state
            .chunks
            .set_block(dirt.0, dirt.1, dirt.2, BlockId::DIRT, false);
        let t0 = sim.state.tick_counter;
        hold_break(&mut sim, p1, dirt, ITEM_SHOVEL, 2, 600);
        let shovel = sim.state.tick_counter - t0;
        assert!(shovel * 2 < hand, "shovel {shovel} vs hand {hand}");

        // Rapid re-press without any neutral tick or gap starts a new hold and resets progress.
        sim.state
            .chunks
            .set_block(dirt.0, dirt.1, dirt.2, BlockId::DIRT, false);
        swing(&mut sim, p1, dirt, 0, 3, 900);
        swing(&mut sim, p1, dirt, 0, 3, 901);
        assert_eq!(sim.state.players[&p1].dig.map(|d| d.ticks), Some(1));
        swing(&mut sim, p1, dirt, 0, 4, 902);
        assert_eq!(sim.state.players[&p1].dig.map(|d| d.ticks), Some(0));
        // A neutral tick also resets progress for the same hold id.
        swing(&mut sim, p1, dirt, 0, 4, 903);
        sim.tick(BTreeMap::new());
        swing(&mut sim, p1, dirt, 0, 4, 904);
        assert_eq!(sim.state.players[&p1].dig.map(|d| d.ticks), Some(0));

        // A gap longer than the jitter window drops progress; unowned tools never count.
        sim.state
            .chunks
            .set_block(dirt.0, dirt.1, dirt.2, BlockId::DIRT, false);
        sim.state.players.get_mut(&p1).expect("p1").dig = None;
        let start = sim.state.tick_counter;
        for seq in 1000..1005 {
            swing(&mut sim, p1, dirt, ITEM_SHOVEL, 5, seq);
        }
        for _ in 0..8 {
            sim.tick(BTreeMap::new());
        }
        swing(&mut sim, p1, dirt, ITEM_SHOVEL, 5, 1005);
        assert_eq!(
            sim.state.players[&p1].dig.map(|d| d.ticks),
            Some(0),
            "start {start}"
        );
        sim.state
            .players
            .get_mut(&p1)
            .expect("p1")
            .inventory
            .remove(&ITEM_SHOVEL);
        swing(&mut sim, p1, dirt, ITEM_SHOVEL, 5, 1006);
        assert!(sim.state.players[&p1].dig.is_none());
    }

    #[test]
    fn tool_bonus_does_not_duplicate_placed_blocks_and_dead_actions_ack() {
        let cfg = SandboxConfig::test_fixture();
        let mut sim = Sim::<SandboxRules>::new(&MapData::default(), cfg, 29, 20);
        let p1 = PlayerId(1);
        sim.join(p1, &JoinData::default());
        let _ = sim.drain_client_payloads(p1);

        // Give a salvage pickaxe and place + break STONE at (0, sy, 1).
        sim.state
            .players
            .get_mut(&p1)
            .expect("p1")
            .inventory
            .insert(ITEM_PICKAXE, 1);
        let sy = sim.state.chunks.surface_y(0, 1) as i32;
        let stone_before = sim.state.players[&p1].inventory[&BlockId::STONE.0];
        sim.tick(BTreeMap::from([(
            p1,
            SandboxInput {
                action_seq: 1,
                action: SandboxAction::PlaceBlock {
                    wx: 0,
                    wy: sy,
                    wz: 1,
                    block: BlockId::STONE.0,
                },
                ..Default::default()
            },
        )]));
        hold_break(&mut sim, p1, (0, sy, 1), ITEM_PICKAXE, 1, 2);
        assert_eq!(
            sim.state.players[&p1].inventory[&BlockId::STONE.0],
            stone_before,
            "breaking a player-placed block with a pickaxe must return 1 item, never 2"
        );

        // While dead, queued actions must receive ActionAck without applying or replaying on respawn.
        {
            let s = sim.state.players.get_mut(&p1).expect("p1");
            s.alive = false;
            s.respawn_ticks = 2;
        }
        let coconuts_before = sim.state.players[&p1].inventory[&BlockId::COCONUT.0];
        let _ = sim.drain_client_payloads(p1);
        sim.tick(BTreeMap::from([(
            p1,
            SandboxInput {
                action_seq: 1000,
                action: SandboxAction::ConsumeItem {
                    item_id: BlockId::COCONUT.0,
                },
                ..Default::default()
            },
        )]));
        let acks: Vec<WorldMsg> = sim
            .drain_client_payloads(p1)
            .into_iter()
            .map(|b| WorldMsg::decode(&b).expect("msg"))
            .collect();
        assert!(
            acks.contains(&WorldMsg::ActionAck { seq: 1000 }),
            "dead player action must be acked immediately"
        );
        // Advance past respawn and resend seq 3 -> still must not consume coconut.
        for _ in 0..3 {
            sim.tick(BTreeMap::from([(
                p1,
                SandboxInput {
                    action_seq: 1000,
                    action: SandboxAction::ConsumeItem {
                        item_id: BlockId::COCONUT.0,
                    },
                    ..Default::default()
                },
            )]));
        }
        assert!(sim.state.players[&p1].alive);
        assert_eq!(
            sim.state.players[&p1].inventory[&BlockId::COCONUT.0],
            coconuts_before
        );
    }

    #[test]
    fn nocturnal_natives_hurricanes_debris_carcass_harvest_palm_felling_and_shore_exit() {
        let mut sim =
            Sim::<SandboxRules>::new(&MapData::default(), SandboxConfig::test_fixture(), 7, 20);
        let p1 = PlayerId(1);
        sim.join(
            p1,
            &JoinData {
                name: "anne".into(),
            },
        );
        sim.tick(BTreeMap::new());

        // 1. Daytime (`tick = 1`): natives stay hidden (`!alive`), weather is clear.
        assert!(!is_island_night(island_time_permille(
            sim.state.tick_counter
        )));
        assert_eq!(sim.state.weather, WEATHER_CLEAR);
        assert!(
            sim.state
                .npcs
                .values()
                .filter(|n| n.kind == ENTITY_NATIVE)
                .all(|n| !n.alive),
            "natives must remain hidden during daytime"
        );

        // 2. Swim out in deep lagoon water and walk back onto dry beach without getting stuck.
        let p_ent = sim.state.players[&p1].entity;
        sim.state
            .chunks
            .ensure_radius(ChunkCoord { cx: 1, cz: 1 }, 2);
        sim.world.get_mut(p_ent).expect("p_ent").position =
            Vec3::new(6.5, SEA_LEVEL as f32 - 0.55, 14.5);
        for _ in 0..80 {
            sim.tick(BTreeMap::from([(
                p1,
                SandboxInput {
                    move_x: -40,
                    move_z: -127,
                    ..Default::default()
                },
            )]));
        }
        let shore_pos = sim.world.get(p_ent).expect("p_ent").position;
        assert!(
            shore_pos.y >= (SEA_LEVEL + 1) as f32,
            "swimmer must step cleanly onto beach above SEA_LEVEL, got {shore_pos:?}"
        );

        // 3. Hunt a wild boar -> leaves visible `FLAG_CARCASS` (`carcass = true`), then harvest it!
        let boar_slot = *sim
            .state
            .npcs
            .iter()
            .find(|(_, n)| n.kind == ENTITY_BOAR)
            .expect("boar")
            .0;
        let boar_ent = sim.state.npcs[&boar_slot].entity;
        let boar_pos = sim.world.get(boar_ent).expect("boar_ent").position;
        sim.state.chunks.ensure_radius(pos_to_chunk(boar_pos), 1);
        sim.state
            .players
            .get_mut(&p1)
            .expect("p1")
            .inventory
            .insert(ITEM_FLINTLOCK, 1);
        sim.world.get_mut(p_ent).expect("p_ent").position =
            Vec3::new(boar_pos.x, boar_pos.y, boar_pos.z + 2.0);
        let provisions_before = sim.state.players[&p1]
            .inventory
            .get(&ITEM_PROVISIONS)
            .copied()
            .unwrap_or(0);
        sim.tick(BTreeMap::from([(
            p1,
            SandboxInput {
                action_seq: 1,
                action: SandboxAction::Attack {
                    weapon: ITEM_FLINTLOCK,
                    yaw_mrad: 0,
                    pitch_mrad: -250,
                },
                ..Default::default()
            },
        )]));
        assert!(!sim.state.npcs[&boar_slot].alive);
        assert!(sim.state.npcs[&boar_slot].carcass_ticks > 0);
        let mut w = FieldWriter::default();
        sim.write_entity(boar_ent, &mut w);
        let decoded = read_entity(&mut sim::FieldReader::new(w.as_bytes())).expect("decode boar");
        assert!(decoded.carcass && !decoded.alive);

        sim.tick(BTreeMap::from([(
            p1,
            SandboxInput {
                action_seq: 2,
                action: SandboxAction::HarvestCarcass {
                    yaw_mrad: 0,
                    pitch_mrad: -350,
                },
                ..Default::default()
            },
        )]));
        assert_eq!(sim.state.npcs[&boar_slot].carcass_ticks, 0);
        assert_eq!(
            sim.state.players[&p1].inventory.get(&ITEM_PROVISIONS),
            Some(&(provisions_before + 3))
        );

        // 4. Chop a single natural palm trunk block -> removes only that block, leaving the rest of the palm intact.
        sim.state
            .chunks
            .ensure_radius(ChunkCoord { cx: 0, cz: 0 }, 2);
        let mut palm_trunk: Option<(i32, i32, i32)> = None;
        let map = SandboxMap::test_fixture();
        'search: for wz in -28..=20 {
            for wx in -28..=8 {
                if map.is_wreck_footprint(wx, wz) {
                    continue;
                }
                for wy in (SEA_LEVEL as i32 + 1)..=(SEA_LEVEL as i32 + 11) {
                    if sim.state.chunks.get_block(wx, wy, wz) == BlockId::WOOD
                        && sim.state.chunks.get_block(wx, wy + 1, wz) == BlockId::WOOD
                        && sim.state.chunks.get_block(wx, wy + 2, wz) == BlockId::WOOD
                    {
                        palm_trunk = Some((wx, wy, wz));
                        break 'search;
                    }
                }
            }
        }
        let (tx, ty, tz) = palm_trunk.expect("natural palm trunk");
        let wood_before = sim.state.players[&p1].inventory[&BlockId::WOOD.0];
        sim.world.get_mut(p_ent).expect("p_ent").position =
            Vec3::new(tx as f32 + 1.2, ty as f32, tz as f32 + 0.5);
        hold_break(&mut sim, p1, (tx, ty, tz), 0, 1, 3);
        assert_eq!(sim.state.chunks.get_block(tx, ty, tz), BlockId::AIR);
        assert_eq!(
            sim.state.chunks.get_block(tx, ty + 1, tz),
            BlockId::WOOD,
            "chopping one palm block must leave the rest of the palm intact"
        );
        assert_eq!(
            sim.state.chunks.get_block(tx, ty + 2, tz),
            BlockId::WOOD,
            "upper palm trunk must remain intact"
        );
        assert_eq!(
            sim.state.players[&p1].inventory[&BlockId::WOOD.0],
            wood_before + 1
        );

        // 5. Advance into tropical night hurricane (`tp ~ 760`) -> natives emerge with melee standoff,
        // and unsheltered survivor takes flying storm debris hits (`debris_seq` increments).
        sim.state.tick_counter = DAY_MORNING_TICKS + (DAY_NIGHT_TICKS / 3);
        sim.state
            .players
            .get_mut(&p1)
            .expect("p1")
            .spawn_protect_ticks = 0;
        let native_home = sim
            .state
            .npcs
            .values()
            .find(|n| n.kind == ENTITY_NATIVE)
            .expect("native")
            .home;
        sim.state.chunks.ensure_radius(pos_to_chunk(native_home), 1);
        sim.world.get_mut(p_ent).expect("p_ent").position =
            Vec3::new(native_home.x + 3.0, native_home.y, native_home.z);
        let hp_before_storm = sim.state.players[&p1].hp;
        for _ in 0..85 {
            sim.tick(BTreeMap::new());
        }
        assert_eq!(sim.state.weather, WEATHER_HURRICANE);
        assert!(sim.state.players[&p1].debris_seq >= 1);
        assert!(sim.state.players[&p1].hp < hp_before_storm);
        let p_after = sim.world.get(p_ent).expect("p_ent").position;
        for n in sim
            .state
            .npcs
            .values()
            .filter(|n| n.kind == ENTITY_NATIVE && n.alive)
        {
            let npos = sim.world.get(n.entity).expect("native_ent").position;
            let horiz = Vec3::new(npos.x - p_after.x, 0.0, npos.z - p_after.z).length();
            assert!(
                horiz >= 1.45,
                "native must maintain spear standoff instead of sticking to player, got {horiz}"
            );
        }
    }

    #[test]
    fn four_wall_shelter_planks_craft_and_chest_hatchet() {
        let mut sim =
            Sim::<SandboxRules>::new(&MapData::default(), SandboxConfig::test_fixture(), 9, 20);
        let p1 = PlayerId(1);
        sim.join(
            p1,
            &JoinData {
                name: "builder".into(),
            },
        );
        sim.tick(BTreeMap::new());

        // 1. 4 walls at chest height shelter from hurricanes even without a roof.
        let ent = sim.state.players[&p1].entity;
        let pos = sim.world.get(ent).expect("ent").position;
        let (bx, by, bz) = (
            pos.x.floor() as i32,
            pos.y.floor() as i32,
            pos.z.floor() as i32,
        );
        sim.state.chunks.ensure_radius(pos_to_chunk(pos), 1);
        assert!(
            !is_player_sheltered(&sim.state.chunks, pos),
            "open air must not count as sheltered"
        );
        for (dx, dz) in [(2, 0), (-2, 0), (0, 2)] {
            sim.state
                .chunks
                .set_block(bx + dx, by + 1, bz + dz, BlockId::PLANKS, true);
        }
        assert!(
            !is_player_sheltered(&sim.state.chunks, pos),
            "only 3 walls without roof must not count as sheltered"
        );
        sim.state
            .chunks
            .set_block(bx, by + 1, bz - 2, BlockId::PLANKS, true);
        assert!(
            is_player_sheltered(&sim.state.chunks, pos),
            "4 walls without a roof must shelter from hurricanes"
        );

        // 2. Crafting Wood Planks (id 2) from 1 Palm Timber works by hand and planks can be placed.
        sim.state
            .players
            .get_mut(&p1)
            .expect("p1")
            .inventory
            .insert(BlockId::WOOD.0, 2);
        sim.tick(BTreeMap::from([(
            p1,
            SandboxInput {
                action_seq: 1,
                action: SandboxAction::Craft { recipe_id: 2 },
                ..Default::default()
            },
        )]));
        assert_eq!(
            sim.state.players[&p1].inventory.get(&BlockId::PLANKS.0),
            Some(&4),
            "1 Palm Timber must craft 4 Wood Planks without a workbench"
        );
        let place_pos = (bx + 1, by, bz);
        sim.state.chunks.set_block(
            place_pos.0,
            place_pos.1 - 1,
            place_pos.2,
            BlockId::SAND,
            false,
        );
        sim.state
            .chunks
            .set_block(place_pos.0, place_pos.1, place_pos.2, BlockId::AIR, false);
        sim.tick(BTreeMap::from([(
            p1,
            SandboxInput {
                action_seq: 2,
                action: SandboxAction::PlaceBlock {
                    wx: place_pos.0,
                    wy: place_pos.1,
                    wz: place_pos.2,
                    block: BlockId::PLANKS.0,
                },
                ..Default::default()
            },
        )]));
        assert_eq!(
            sim.state
                .chunks
                .get_block(place_pos.0, place_pos.1, place_pos.2),
            BlockId::PLANKS,
            "crafted Wood Planks must be placeable in the world"
        );

        // 3. Chests always contain hatchets (ITEM_TOOL) and a shovel (ITEM_SHOVEL).
        let loot = initial_chest_loot(12, 12);
        assert!(loot.get(&ITEM_TOOL).copied().unwrap_or(0) >= 2);
        assert_eq!(loot.get(&ITEM_SHOVEL), Some(&1));
    }

    #[test]
    fn day_is_much_longer_than_night_and_monotonic() {
        assert_eq!(island_time_permille(0), 0);
        assert_eq!(island_time_permille(DAY_MORNING_TICKS - 1), 679);
        assert_eq!(island_time_permille(DAY_MORNING_TICKS), 680);
        assert_eq!(
            island_time_permille(DAY_MORNING_TICKS + DAY_NIGHT_TICKS - 1),
            919
        );
        assert_eq!(
            island_time_permille(DAY_MORNING_TICKS + DAY_NIGHT_TICKS),
            920
        );
        assert_eq!(island_time_permille(DAY_CYCLE_TICKS - 1), 999);
        assert_eq!(island_time_permille(DAY_CYCLE_TICKS), 0);

        let night_ticks = (0..DAY_CYCLE_TICKS)
            .filter(|&t| is_island_night(island_time_permille(t)))
            .count() as u32;
        let day_ticks = DAY_CYCLE_TICKS - night_ticks;
        assert_eq!(night_ticks, DAY_NIGHT_TICKS);
        assert!(day_ticks >= night_ticks * 6);
    }

    #[test]
    fn food_restores_health_and_does_not_waste_when_full() {
        let mut sim =
            Sim::<SandboxRules>::new(&MapData::default(), SandboxConfig::test_fixture(), 11, 20);
        let p1 = PlayerId(1);
        sim.join(
            p1,
            &JoinData {
                name: "eater".into(),
            },
        );
        sim.tick(BTreeMap::new());

        let s = sim.state.players.get_mut(&p1).expect("p1");
        s.inventory.insert(BlockId::COCONUT.0, 2);
        s.inventory.insert(ITEM_PROVISIONS, 1);
        s.hp = 100.0;
        s.stamina = 100.0;

        // At full vitals, consuming food must not waste inventory.
        sim.tick(BTreeMap::from([(
            p1,
            SandboxInput {
                action_seq: 1,
                action: SandboxAction::ConsumeItem {
                    item_id: BlockId::COCONUT.0,
                },
                ..Default::default()
            },
        )]));
        assert_eq!(
            sim.state.players[&p1].inventory.get(&BlockId::COCONUT.0),
            Some(&2)
        );

        // When injured, coconut restores +22 HP and rations restore +48 HP (clamped to max_hp).
        sim.state.players.get_mut(&p1).expect("p1").hp = 40.0;
        sim.tick(BTreeMap::from([(
            p1,
            SandboxInput {
                action_seq: 2,
                action: SandboxAction::ConsumeItem {
                    item_id: BlockId::COCONUT.0,
                },
                ..Default::default()
            },
        )]));
        assert!((sim.state.players[&p1].hp - 62.0).abs() < 0.05);
        assert_eq!(
            sim.state.players[&p1].inventory.get(&BlockId::COCONUT.0),
            Some(&1)
        );

        sim.tick(BTreeMap::from([(
            p1,
            SandboxInput {
                action_seq: 3,
                action: SandboxAction::ConsumeItem {
                    item_id: ITEM_PROVISIONS,
                },
                ..Default::default()
            },
        )]));
        assert!((sim.state.players[&p1].hp - 100.0).abs() < 0.01);
        assert!(
            !sim.state.players[&p1]
                .inventory
                .contains_key(&ITEM_PROVISIONS)
        );
    }

    #[test]
    fn torches_never_extinguish_across_night_and_hurricane() {
        let mut sim =
            Sim::<SandboxRules>::new(&MapData::default(), SandboxConfig::test_fixture(), 13, 20);
        let p1 = PlayerId(1);
        sim.join(
            p1,
            &JoinData {
                name: "keeper".into(),
            },
        );
        sim.tick(BTreeMap::new());

        let pos = sim
            .world
            .get(sim.state.players[&p1].entity)
            .expect("ent")
            .position;
        let tpos = (
            pos.x.floor() as i32 + 1,
            pos.y.floor() as i32,
            pos.z.floor() as i32,
        );
        sim.state.chunks.ensure_radius(pos_to_chunk(pos), 1);
        sim.state
            .chunks
            .set_block(tpos.0, tpos.1 - 1, tpos.2, BlockId::SAND, false);
        sim.state
            .chunks
            .set_block(tpos.0, tpos.1, tpos.2, BlockId::TORCH, true);

        for tick in [
            0,
            DAY_MORNING_TICKS,
            DAY_MORNING_TICKS + DAY_NIGHT_TICKS / 3,
        ] {
            sim.state.tick_counter = tick;
            for _ in 0..30 {
                sim.tick(BTreeMap::new());
            }
            assert_eq!(
                sim.state.chunks.get_block(tpos.0, tpos.1, tpos.2),
                BlockId::TORCH,
                "torch must never go out at tick {tick}"
            );
        }
    }

    #[test]
    fn config_validate_fixture_and_invalid_cases() {
        let missing_cfg = SandboxConfig {
            map: None,
            ..SandboxConfig::test_fixture()
        };
        let missing = missing_cfg.validate().unwrap_err();
        assert!(
            missing.contains("map: missing"),
            "unexpected err: {missing}"
        );
        assert!(SandboxConfig::test_fixture().validate().is_ok());

        // Sim with map: None must be a safe no-op (never panic).
        let mut noop = Sim::<SandboxRules>::new(&MapData::default(), missing_cfg, 7, 20);
        noop.join(PlayerId(1), &JoinData { name: "x".into() });
        noop.tick(BTreeMap::new());

        let cfg = SandboxConfig {
            view_radius_chunks: 9,
            ..SandboxConfig::test_fixture()
        };
        let err = cfg.validate().unwrap_err();
        assert!(err.contains("view_radius_chunks"), "unexpected err: {err}");

        let mut cfg = SandboxConfig::test_fixture();
        cfg.recipes[0].output_block = 250;
        let err = cfg.validate().unwrap_err();
        assert!(
            err.contains("recipes[0].output_block"),
            "unexpected err: {err}"
        );

        let cfg = SandboxConfig {
            max_support_distance: 0,
            ..SandboxConfig::test_fixture()
        };
        let err = cfg.validate().unwrap_err();
        assert!(
            err.contains("max_support_distance"),
            "unexpected err: {err}"
        );
    }

    #[test]
    fn parity_golden_new_nassau_chunks_and_spawns() {
        const GOLDEN_CHUNK_HASH: u64 = 0x4147_2708_bce5_fa36;
        const GOLDEN_SPAWN_HASH: u64 = 0xba40_6de7_a89d_b3e5;

        let path =
            std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("../../maps/new-nassau.toml");
        let raw = std::fs::read_to_string(&path).expect("read maps/new-nassau.toml");
        let map = Arc::new(SandboxMap::from_toml(&raw).expect("parse maps/new-nassau.toml"));
        assert_eq!(map.name, "new-nassau");

        let mut h = sim::Fnv1a64::new();
        let seed = 42u64;
        let mut coords = Vec::with_capacity(66);
        for cz in -4..=3 {
            for cx in -4..=3 {
                coords.push(ChunkCoord { cx, cz });
            }
        }
        coords.push(ChunkCoord { cx: 15, cz: 15 });
        coords.push(ChunkCoord { cx: -15, cz: 10 });

        let t0 = std::time::Instant::now();
        for &coord in &coords[..64] {
            let chunk = chunks::Chunk::generate(coord, seed, &map);
            h.write_bytes(&chunk.blocks);
        }
        let elapsed_64 = t0.elapsed();
        for &coord in &coords[64..] {
            let chunk = chunks::Chunk::generate(coord, seed, &map);
            h.write_bytes(&chunk.blocks);
        }
        let chunk_hash = h.finish();
        assert_eq!(
            chunk_hash, GOLDEN_CHUNK_HASH,
            "chunk bytes diverged from golden parity hash"
        );

        // Player & NPC/animal spawn parity
        let cfg = SandboxConfig {
            map: Some(map.clone()),
            ..SandboxConfig::test_fixture()
        };
        let mut sim = Sim::<SandboxRules>::new(&MapData::default(), cfg, 42, 20);
        let p1 = PlayerId(1);
        let p2 = PlayerId(2);
        sim.join(p1, &JoinData { name: "a".into() });
        sim.join(p2, &JoinData { name: "b".into() });
        sim.tick(BTreeMap::new());
        sim.tick(BTreeMap::new());

        let mut sh = sim::Fnv1a64::new();
        for pid in [p1, p2] {
            let p = &sim.state.players[&pid];
            let e = sim.world.get(p.entity).unwrap();
            sh.write_f32(e.position.x);
            sh.write_f32(e.position.y);
            sh.write_f32(e.position.z);
            sh.write_f32(e.rotation.x);
            sh.write_f32(e.rotation.y);
            sh.write_f32(e.rotation.z);
            sh.write_f32(e.rotation.w);
        }
        for (&slot, npc) in &sim.state.npcs {
            let e = sim.world.get(npc.entity).unwrap();
            sh.write_u32(slot as u32);
            sh.write_u32(npc.kind as u32);
            sh.write_u32(npc.team as u32);
            sh.write_f32(e.position.x);
            sh.write_f32(e.position.y);
            sh.write_f32(e.position.z);
            sh.write_f32(npc.hp);
            sh.write_f32(npc.max_hp);
            sh.write_u32(npc.weapon as u32);
        }
        let spawn_hash = sh.finish();
        assert_eq!(
            spawn_hash, GOLDEN_SPAWN_HASH,
            "player/NPC spawns diverged from golden parity hash"
        );
        eprintln!(
            "AFTER chunk_hash=0x{chunk_hash:016x} spawn_hash=0x{spawn_hash:016x} gen64={:.2}ms map_hash=0x{:016x}",
            elapsed_64.as_secs_f64() * 1000.0,
            map.content_hash()
        );
    }

    #[test]
    fn settings_toml_covers_config_and_roundtrips() {
        let settings = config::settings::parse(SETTINGS_TOML).expect("parse sandbox settings.toml");
        let cfg = SandboxConfig::test_fixture();
        let toml::Value::Table(serialized) =
            toml::Value::try_from(&cfg).expect("serialize SandboxConfig to toml::Value")
        else {
            panic!("expected TOML table");
        };

        let setting_paths: std::collections::BTreeSet<String> =
            settings.iter().map(|s| s.path.clone()).collect();
        assert_eq!(settings.len(), setting_paths.len());
        let config_paths: std::collections::BTreeSet<String> = serialized.keys().cloned().collect();
        assert_eq!(setting_paths, config_paths);

        let checked =
            config::settings::check(&settings, &serialized).expect("settings.toml coverage check");
        assert!(
            checked.unknown.is_empty(),
            "unexpected unknown keys: {:?}",
            checked.unknown
        );

        let basic: Vec<&str> = settings
            .iter()
            .filter(|s| s.level == config::settings::Level::Basic)
            .map(|s| s.path.as_str())
            .collect();
        assert_eq!(
            basic,
            vec![
                "world_seed",
                "cave_size_pct",
                "cave_density_pct",
                "world_radius_chunks",
                "max_hp",
                "max_stamina"
            ]
        );

        let rendered = toml::to_string_pretty(&cfg).expect("render SandboxConfig");
        assert!(
            rendered.contains("world_seed = \"5786932313498451969\""),
            "expected world_seed serialized as decimal string, got:\n{rendered}"
        );
        let mut parsed: SandboxConfig = toml::from_str(&rendered).expect("re-parse");
        parsed.map = cfg.map.clone();
        assert_eq!(parsed, cfg);
    }

    #[test]
    fn world_seed_serde_accepts_string_and_nonneg_int_and_rejects_bad() {
        let settings = config::settings::parse(SETTINGS_TOML).expect("parse sandbox settings.toml");
        let base_toml = toml::to_string(&config::settings::defaults_table(&settings))
            .expect("serialize defaults table");
        let rest: String = base_toml
            .lines()
            .filter(|l| !l.starts_with("world_seed = "))
            .map(|l| format!("{l}\n"))
            .collect();

        let from_str: SandboxConfig =
            toml::from_str(&format!("world_seed = \"18446744073709551615\"\n{rest}"))
                .expect("u64::MAX string");
        assert_eq!(from_str.world_seed, u64::MAX);

        let from_int: SandboxConfig =
            toml::from_str(&format!("world_seed = 42\n{rest}")).expect("non-negative TOML integer");
        assert_eq!(from_int.world_seed, 42);

        assert!(toml::from_str::<SandboxConfig>(&format!("world_seed = -1\n{rest}")).is_err());
        assert!(toml::from_str::<SandboxConfig>(&format!("world_seed = \"+42\"\n{rest}")).is_err());
        assert!(toml::from_str::<SandboxConfig>(&format!("world_seed = \"abc\"\n{rest}")).is_err());
        assert!(
            toml::from_str::<SandboxConfig>(&format!(
                "world_seed = \"18446744073709551616\"\n{rest}"
            ))
            .is_err()
        );
    }

    #[test]
    fn settings_toml_numeric_bounds_pass_validate() {
        let settings = config::settings::parse(SETTINGS_TOML).expect("parse sandbox settings.toml");
        let base_defaults = config::settings::defaults_table(&settings);
        let map = SandboxMap::test_fixture();

        for s in &settings {
            let (Some(min), Some(max)) = (s.min, s.max) else {
                continue;
            };
            let is_int = matches!(s.default, toml::Value::Integer(_));
            for (bound_name, bound_val) in [("min", min), ("max", max)] {
                let mut table = base_defaults.clone();
                let val = if is_int {
                    toml::Value::Integer(bound_val as i64)
                } else {
                    toml::Value::Float(bound_val)
                };
                table.insert(s.path.clone(), val);
                let checked = config::settings::check(&settings, &table).unwrap_or_else(|e| {
                    panic!("{} {bound_name}={bound_val} failed check: {e}", s.path)
                });
                assert!(checked.unknown.is_empty());
                let mut cfg: SandboxConfig = toml::Value::Table(checked.table)
                    .try_into()
                    .unwrap_or_else(|e| {
                        panic!("deserialize {} at {bound_name}={bound_val}: {e}", s.path)
                    });
                cfg.map = Some(map.clone());
                cfg.validate().unwrap_or_else(|e| {
                    panic!("validate {} at {bound_name}={bound_val}: {e}", s.path)
                });
            }
        }
    }

    #[test]
    fn cave_config_scales_size_density_and_preserves_existing_world_saves() {
        let seed = 42;
        let map = SandboxMap::test_fixture();
        let count_cave_air = |caves: chunks::CaveConfig| -> usize {
            let mut total = 0usize;
            for cz in -4..=-1 {
                for cx in -4..=-1 {
                    let coord = ChunkCoord { cx, cz };
                    let chunk = chunks::Chunk::generate_with_caves(coord, seed, &map, caves);
                    for lz in 0..CHUNK_SIZE as u8 {
                        for lx in 0..CHUNK_SIZE as u8 {
                            let wx = cx * CHUNK_SIZE as i32 + lx as i32;
                            let wz = cz * CHUNK_SIZE as i32 + lz as i32;
                            let (h, _) = island_column_info(wx, wz, seed, &map);
                            for ly in 2..h {
                                if chunk.get(lx, ly, lz) == BlockId::AIR {
                                    total += 1;
                                }
                            }
                        }
                    }
                }
            }
            total
        };

        let disabled_density = count_cave_air(chunks::CaveConfig {
            size_pct: 100,
            density_pct: 0,
        });
        let disabled_size = count_cave_air(chunks::CaveConfig {
            size_pct: 0,
            density_pct: 100,
        });
        let default_air = count_cave_air(chunks::CaveConfig::default());
        let legacy_air = count_cave_air(chunks::CaveConfig::LEGACY);

        assert_eq!(disabled_density, 0, "cave_density_pct=0 must disable caves");
        assert_eq!(disabled_size, 0, "cave_size_pct=0 must disable caves");
        assert!(
            default_air > 0,
            "default (50%, 25%) must still generate natural caves"
        );
        assert!(
            default_air < legacy_air / 3,
            "default (50%, 25%) should be much smaller/rarer than legacy (100%, 100%): default={default_air} legacy={legacy_air}"
        );

        // WorldSave written under legacy cave settings must load cleanly under new defaults
        // and preserve player-modified dirty chunks verbatim.
        let mut legacy_cfg = SandboxConfig::test_fixture();
        legacy_cfg.cave_size_pct = 100;
        legacy_cfg.cave_density_pct = 100;
        let mut old_sim = Sim::<SandboxRules>::new(&MapData::default(), legacy_cfg, seed, 20);
        old_sim
            .state
            .chunks
            .ensure_chunk(ChunkCoord { cx: 0, cz: 0 });
        old_sim
            .state
            .chunks
            .set_block(2, 5, 2, BlockId::PLANKS, true);
        let save_bytes = old_sim.state.to_world_save(&old_sim.world).encode();

        let new_cfg = SandboxConfig::test_fixture();
        assert_eq!(new_cfg.cave_size_pct, 50);
        assert_eq!(new_cfg.cave_density_pct, 25);
        let mut new_sim = Sim::<SandboxRules>::new(&MapData::default(), new_cfg, seed, 20);
        new_sim
            .state
            .restore_from_bytes(&save_bytes)
            .expect("existing WorldSave must load cleanly with changed cave config");
        assert_eq!(
            new_sim.state.chunks.get_block(2, 5, 2),
            BlockId::PLANKS,
            "dirty chunk block must be preserved verbatim"
        );
    }

    #[test]
    fn phase3_doors_furnace_bed_fall_armor_durability_and_grave_recovery() {
        let mut sim =
            Sim::<SandboxRules>::new(&MapData::default(), SandboxConfig::test_fixture(), 19, 20);
        let p1 = PlayerId(1);
        sim.join(
            p1,
            &JoinData {
                name: "Blackbeard".into(),
            },
        );
        sim.tick(BTreeMap::new());
        let pos = sim
            .world
            .get(sim.state.players[&p1].entity)
            .unwrap()
            .position;
        let bx = pos.x.floor() as i32;
        let by = pos.y.floor() as i32;
        let bz = pos.z.floor() as i32;
        sim.state.chunks.ensure_radius(pos_to_chunk(pos), 1);

        // 1. Support distance + Doors: stacked 2-tall door toggles together, preserves placed bit,
        //    and refuses to close when player stands inside the doorway.
        let door_x = bx + 2;
        sim.state
            .chunks
            .set_block(door_x, by - 1, bz, BlockId::STONE, false);
        sim.state
            .chunks
            .set_block(door_x, by, bz, BlockId::DOOR_CLOSED, true);
        sim.state
            .chunks
            .set_block(door_x, by + 1, bz, BlockId::DOOR_CLOSED, true);
        assert_eq!(
            sim.state.chunks.support_distance(door_x, by, bz, 6),
            Some(1)
        );
        sim.tick(BTreeMap::from([(
            p1,
            SandboxInput {
                action_seq: 1,
                action: SandboxAction::ToggleDoor {
                    wx: door_x,
                    wy: by,
                    wz: bz,
                },
                ..Default::default()
            },
        )]));
        assert_eq!(
            sim.state.chunks.get_block(door_x, by, bz),
            BlockId::DOOR_OPEN
        );
        assert_eq!(
            sim.state.chunks.get_block(door_x, by + 1, bz),
            BlockId::DOOR_OPEN
        );
        assert!(sim.state.chunks.is_placed(door_x, by, bz));
        // Support remains intact while door is open (is_load_bearing).
        assert_eq!(
            sim.state.chunks.support_distance(door_x, by + 1, bz, 6),
            Some(2)
        );

        // 2. Furnace smelting: 1 ORE + 1 WOOD -> 1 IRON_INGOT.
        let furn_x = bx - 2;
        sim.state
            .chunks
            .set_block(furn_x, by - 1, bz, BlockId::STONE, false);
        sim.state
            .chunks
            .set_block(furn_x, by, bz, BlockId::FURNACE, true);
        sim.state
            .players
            .get_mut(&p1)
            .unwrap()
            .inventory
            .insert(BlockId::ORE.0, 1);
        sim.tick(BTreeMap::from([(
            p1,
            SandboxInput {
                action_seq: 2,
                action: SandboxAction::Smelt {
                    wx: furn_x,
                    wy: by,
                    wz: bz,
                },
                ..Default::default()
            },
        )]));
        assert_eq!(
            sim.state.players[&p1].inventory.get(&ITEM_IRON_INGOT),
            Some(&1)
        );

        // 3. Bed respawn binding.
        let bed_x = bx;
        let bed_z = bz + 2;
        sim.state
            .chunks
            .set_block(bed_x, by - 1, bed_z, BlockId::STONE, false);
        sim.state
            .chunks
            .set_block(bed_x, by, bed_z, BlockId::BED, true);
        sim.state
            .chunks
            .set_block(bed_x, by + 1, bed_z, BlockId::AIR, false);
        sim.state
            .chunks
            .set_block(bed_x, by + 2, bed_z, BlockId::AIR, false);
        sim.tick(BTreeMap::from([(
            p1,
            SandboxInput {
                action_seq: 3,
                action: SandboxAction::SetBed {
                    wx: bed_x,
                    wy: by,
                    wz: bed_z,
                },
                ..Default::default()
            },
        )]));
        assert_eq!(sim.state.players[&p1].bed_pos, Some((bed_x, by, bed_z)));

        // 4. Fall damage mitigated by iron armor (40% DR).
        sim.state.players.get_mut(&p1).unwrap().spawn_protect_ticks = 0;
        sim.state
            .players
            .get_mut(&p1)
            .unwrap()
            .inventory
            .insert(ITEM_IRON_ARMOR, 1);
        assert_eq!(armor_reduction_pct(&sim.state.players[&p1].inventory), 40);
        sim.state.players.get_mut(&p1).unwrap().peak_fall_vy = -16.5;
        sim.state.players.get_mut(&p1).unwrap().vy = -16.5;
        sim.state.players.get_mut(&p1).unwrap().on_ground = false;
        let ent = sim.state.players[&p1].entity;
        sim.world.get_mut(ent).unwrap().position.y = by as f32 + 0.1;
        sim.state
            .chunks
            .set_block(bx, by - 1, bz, BlockId::STONE, false);
        sim.tick(BTreeMap::new());
        // Raw damage = (16.5 - 11.5) * 8.0 = 40.0; with 40% armor -> 24.0 damage => ~76 HP.
        assert!(
            sim.state.players[&p1].hp < 80.0 && sim.state.players[&p1].hp > 70.0,
            "expected armor-mitigated fall damage, got hp={}",
            sim.state.players[&p1].hp
        );

        // 5. Death spawns GRAVE, empties inventory, respawns at bed, and emptying grave removes block.
        sim.state.players.get_mut(&p1).unwrap().hp = 1.0;
        sim.state.players.get_mut(&p1).unwrap().hunger = 0.0;
        for _ in 0..30 {
            sim.tick(BTreeMap::new());
            if !sim.state.players[&p1].alive {
                break;
            }
        }
        assert!(!sim.state.players[&p1].alive, "starvation must kill player");
        assert!(
            sim.state.players[&p1].inventory.is_empty(),
            "inventory moved to grave"
        );
        let grave_pos = *sim
            .state
            .chests
            .keys()
            .find(|&&(gx, gy, gz)| sim.state.chunks.get_block(gx, gy, gz) == BlockId::GRAVE)
            .expect("grave block placed");
        assert!(sim.state.chests[&grave_pos].contains_key(&ITEM_IRON_INGOT));

        // Wait for respawn -> lands on bed with full hunger.
        for _ in 0..65 {
            sim.tick(BTreeMap::new());
            if sim.state.players[&p1].alive {
                break;
            }
        }
        assert!(sim.state.players[&p1].alive);
        let rpos = sim.world.get(ent).unwrap().position;
        assert_eq!(rpos.x.floor() as i32, bed_x);
        assert_eq!(rpos.z.floor() as i32, bed_z);
        assert!(sim.state.players[&p1].hunger >= 99.0);

        // Walk next to grave, open it, verify deposit is rejected, then withdraw all -> grave disappears.
        sim.world.get_mut(ent).unwrap().position = Vec3::new(
            grave_pos.0 as f32 + 0.5,
            grave_pos.1 as f32,
            grave_pos.2 as f32 + 1.5,
        );
        sim.tick(BTreeMap::from([(
            p1,
            SandboxInput {
                action_seq: 4,
                action: SandboxAction::OpenChest {
                    wx: grave_pos.0,
                    wy: grave_pos.1,
                    wz: grave_pos.2,
                    ticket: 7,
                },
                ..Default::default()
            },
        )]));
        let items_in_grave: Vec<(u8, u32)> = sim.state.chests[&grave_pos]
            .iter()
            .map(|(&k, &v)| (k, v))
            .collect();
        for (idx, (item, qty)) in items_in_grave.into_iter().enumerate() {
            let seq = 5u16 + idx as u16;
            let rev = sim.state.chest_revs.get(&grave_pos).copied().unwrap_or(0);
            sim.tick(BTreeMap::from([(
                p1,
                SandboxInput {
                    action_seq: seq,
                    action: SandboxAction::ChestTransfer {
                        wx: grave_pos.0,
                        wy: grave_pos.1,
                        wz: grave_pos.2,
                        item,
                        qty,
                        to_chest: false,
                        rev,
                    },
                    ..Default::default()
                },
            )]));
        }
        assert_eq!(
            sim.state
                .chunks
                .get_block(grave_pos.0, grave_pos.1, grave_pos.2),
            BlockId::AIR,
            "emptied grave must disappear"
        );
        assert!(!sim.state.chests.contains_key(&grave_pos));
    }

    #[test]
    fn phase4_chat_rate_limit_sanitization_and_roster() {
        let mut sim =
            Sim::<SandboxRules>::new(&MapData::default(), SandboxConfig::test_fixture(), 23, 20);
        let p1 = PlayerId(1);
        let p2 = PlayerId(2);
        sim.join(p1, &JoinData { name: "".into() });
        sim.join(
            p2,
            &JoinData {
                name: "Anne\nBonny".into(),
            },
        );
        assert_eq!(sim.state.players[&p1].display_name, "Pirate #1");
        assert_eq!(sim.state.players[&p2].display_name, "AnneBonny");
        let _ = sim.state.pending_payloads.get_mut(&p1).map(std::mem::take);
        let _ = sim.state.pending_payloads.get_mut(&p2).map(std::mem::take);

        let mut bytes = [0u8; MAX_CHAT_BYTES];
        let msg = b"Ahoy\x07 matey!";
        bytes[..msg.len()].copy_from_slice(msg);
        sim.tick(BTreeMap::from([(
            p2,
            SandboxInput {
                action_seq: 1,
                action: SandboxAction::SendChat {
                    len: msg.len() as u8,
                    bytes,
                },
                ..Default::default()
            },
        )]));
        let p1_msgs: Vec<WorldMsg> = sim
            .state
            .pending_payloads
            .get_mut(&p1)
            .map(std::mem::take)
            .unwrap_or_default()
            .into_iter()
            .filter_map(|b| WorldMsg::decode(&b).ok())
            .collect();
        assert!(p1_msgs.iter().any(|m| matches!(
            m,
            WorldMsg::ChatMessage { sender_name, text, .. }
            if sender_name == "AnneBonny" && text == "Ahoy matey!"
        )));

        // Immediate second chat is rate-limited.
        let _ = sim.state.pending_payloads.get_mut(&p2).map(std::mem::take);
        sim.tick(BTreeMap::from([(
            p2,
            SandboxInput {
                action_seq: 2,
                action: SandboxAction::SendChat {
                    len: msg.len() as u8,
                    bytes,
                },
                ..Default::default()
            },
        )]));
        let p2_msgs: Vec<WorldMsg> = sim
            .state
            .pending_payloads
            .get_mut(&p2)
            .map(std::mem::take)
            .unwrap_or_default()
            .into_iter()
            .filter_map(|b| WorldMsg::decode(&b).ok())
            .collect();
        assert!(p2_msgs.iter().any(|m| matches!(
            m,
            WorldMsg::EventNotice { kind, .. } if *kind == EVENT_NOTICE_RATE_LIMIT
        )));
    }

    #[test]
    fn world_save_v6_migrates_cleanly_to_v7_defaults() {
        #[derive(bitcode::Encode)]
        struct LegacyPlayerV6 {
            position: [f32; 3],
            hp: f32,
            stamina: f32,
            inventory: BTreeMap<u8, u32>,
        }
        #[derive(bitcode::Encode)]
        struct LegacySaveV6 {
            schema_version: u32,
            map_hash: u64,
            world_seed: u64,
            dirty_chunks: Vec<(ChunkCoord, Vec<u8>, Vec<u8>)>,
            saved_players: BTreeMap<String, LegacyPlayerV6>,
            chests: BTreeMap<(i32, i32, i32), BTreeMap<u8, u32>>,
        }
        let legacy = LegacySaveV6 {
            schema_version: 6,
            map_hash: 0x1234,
            world_seed: 99,
            dirty_chunks: Vec::new(),
            saved_players: BTreeMap::from([(
                "Flint".into(),
                LegacyPlayerV6 {
                    position: [10.0, 20.0, 30.0],
                    hp: 85.0,
                    stamina: 70.0,
                    inventory: BTreeMap::from([(BlockId::WOOD.0, 12)]),
                },
            )]),
            chests: BTreeMap::new(),
        };
        let bytes = bitcode::encode(&legacy);
        let decoded = WorldSave::decode(&bytes).expect("v6 save must migrate cleanly to v7");
        assert_eq!(decoded.schema_version, WorldSave::SCHEMA_VERSION);
        let p = &decoded.saved_players["Flint"];
        assert_eq!(p.hp, 85.0);
        assert_eq!(p.hunger, 100.0);
        assert_eq!(p.bed_pos, None);
        assert!(p.tool_durability.is_empty());
        assert_eq!(p.inventory.get(&BlockId::WOOD.0), Some(&12));
    }
}
