//! Reproducible sandbox survival simulation, chunk streaming & autosave benchmark
//! (`Open-Makers/game-server-engines#31`).
//!
//! Measures single-shard wall-clock tick latency (p50/p95/p99/max) at 20 Hz across 32 and 64
//! concurrent players, reliable chunk-streaming payload volume, entity replication bytes, and
//! `WorldSave` v7 autosave encode latency.

use std::collections::BTreeMap;
use std::time::Instant;

use rules_sandbox::{
    SandboxAction, SandboxConfig, SandboxInput, SandboxRules,
    chunks::{BlockId, WorldMsg},
};
use sim::{FieldWriter, JoinData, MapData, PlayerId, Sim};

struct Scenario {
    name: &'static str,
    players: usize,
    tick_hz: u32,
    ticks: u32,
}

fn percentile(sorted: &[u64], q: f64) -> u64 {
    if sorted.is_empty() {
        return 0;
    }
    let idx = ((sorted.len() - 1) as f64 * q).round() as usize;
    sorted[idx.min(sorted.len() - 1)]
}

fn run_scenario(sc: &Scenario) {
    let cfg = SandboxConfig::test_fixture();
    let mut sim = Sim::<SandboxRules>::new(&MapData::default(), cfg, 0x504F_5047, sc.tick_hz);
    let players: Vec<PlayerId> = (1..=sc.players as u32).map(PlayerId).collect();
    for (i, &p) in players.iter().enumerate() {
        sim.join(
            p,
            &JoinData {
                name: format!("Sailor{}", i + 1),
            },
        );
    }

    let mut samples_us: Vec<u64> = Vec::with_capacity(sc.ticks as usize);
    let mut chunk_msgs: u64 = 0;
    let mut chunk_bytes: u64 = 0;
    let mut total_payload_bytes: u64 = 0;
    let mut total_rep_bytes: u64 = 0;

    // Warmup 20 ticks before measuring.
    for tick in 0..(sc.ticks + 20) {
        let mut inputs = BTreeMap::new();
        for (idx, &p) in players.iter().enumerate() {
            let phase = (tick as usize + idx) % 40;
            let action = if phase == 10 {
                SandboxAction::PlaceBlock {
                    wx: (idx as i32 * 3) % 48 - 24,
                    wy: 40,
                    wz: (tick as i32 / 10) % 48 - 24,
                    block: BlockId::WOOD.0,
                }
            } else {
                SandboxAction::None
            };
            inputs.insert(
                p,
                SandboxInput {
                    move_x: if phase < 20 { 100 } else { -100 },
                    move_z: 100,
                    action_seq: (tick & 0xFFFF) as u16,
                    action,
                    ..SandboxInput::default()
                },
            );
        }

        let start = Instant::now();
        let _events = sim.tick(inputs);
        let elapsed_us = start.elapsed().as_micros().max(1) as u64;

        // Drain reliable payloads to measure streaming traffic & keep queues bounded.
        for &p in &players {
            for bytes in sim.drain_client_payloads(p) {
                total_payload_bytes += bytes.len() as u64;
                if let Ok(WorldMsg::ChunkSnapshot { .. }) = WorldMsg::decode(&bytes) {
                    chunk_msgs += 1;
                    chunk_bytes += bytes.len() as u64;
                }
            }
        }

        if tick >= 20 {
            samples_us.push(elapsed_us);
            if tick == sc.ticks + 19 {
                let mut writer = FieldWriter::default();
                for (id, _) in sim.world.iter() {
                    sim.write_entity(id, &mut writer);
                }
                total_rep_bytes = writer.as_bytes().len() as u64;
            }
        }
    }

    samples_us.sort_unstable();
    let budget_us = 1_000_000 / u64::from(sc.tick_hz);
    let entities = sim.world.iter().count();
    let bytes_per_entity = total_rep_bytes as f64 / entities.max(1) as f64;
    let p50 = percentile(&samples_us, 0.50);
    let p95 = percentile(&samples_us, 0.95);
    let p99 = percentile(&samples_us, 0.99);
    let max = *samples_us.last().unwrap_or(&0);
    let cpu_pct = (p95 as f64 / budget_us as f64) * 100.0;

    let save_start = Instant::now();
    let world_save = sim.state.to_world_save(&sim.world);
    let saved_chunks = world_save.dirty_chunks.len();
    let encoded_save = world_save.encode();
    let save_ms = save_start.elapsed().as_secs_f64() * 1000.0;

    println!(
        "{:<12} | players={:<2} entities={:<3} chunks={:<4} | hz={} budget={}us | p50={:<5}us p95={:<5}us p99={:<5}us max={:<6}us | cpu_p95={:>5.1}% | rep={:.1}B/ent | chunk_snaps={} ({:.1}KB) total_rel={:.1}KB | save={:.2}ms ({:.1}KB)",
        sc.name,
        sc.players,
        entities,
        saved_chunks,
        sc.tick_hz,
        budget_us,
        p50,
        p95,
        p99,
        max,
        cpu_pct,
        bytes_per_entity,
        chunk_msgs,
        chunk_bytes as f64 / 1024.0,
        total_payload_bytes as f64 / 1024.0,
        save_ms,
        encoded_save.len() as f64 / 1024.0,
    );
}

fn main() {
    let scenarios = [
        Scenario {
            name: "sandbox-32p",
            players: 32,
            tick_hz: 20,
            ticks: 200,
        },
        Scenario {
            name: "sandbox-64p",
            players: 64,
            tick_hz: 20,
            ticks: 200,
        },
    ];

    println!("=== rules-sandbox 20 Hz benchmark (release) ===");
    for sc in &scenarios {
        run_scenario(sc);
    }
}
