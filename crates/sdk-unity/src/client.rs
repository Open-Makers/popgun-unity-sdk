//! Pure-Rust PopGun client state machine used behind the Unity C ABI.

use std::net::{SocketAddr, ToSocketAddrs};
use std::sync::atomic::{AtomicU64, Ordering};
use std::time::{Duration, Instant};

#[cfg(feature = "genre-space")]
use crate::bot_ai::{BotDifficulty, SpaceBotAi};
use crate::genre::{
    BTN_BOOST, BTN_DRIFT, BTN_FIRE, BTN_FIRE_MISSILE, BasicInput, DecodedEntity, FpsControlInput,
    GenreCodec, InputBuffer, lookup_genre,
};
use net::{Channel, DEV_PRIVATE_KEY, DEV_PROTOCOL_ID, LinkStats, NetClient};
use protocol::{CORE_VERSION, Control, FullSnapshot, Hello, Tick};

const DEFAULT_RULES_NAME: &str = "space";
const DEFAULT_PORT: u16 = 7777;
const MAX_LOCAL_BOTS: usize = 24;
const TELEMETRY_WINDOW: Duration = Duration::from_millis(500);
const TELEMETRY_EMA_ALPHA: f64 = 0.35;
const MAX_DT_SECS: f64 = 0.25;

pub(crate) fn resolve_server_addr(addr: &str) -> Result<SocketAddr, String> {
    let trimmed = addr.trim();
    if trimmed.is_empty() {
        return Err("error: empty server address (expected host[:port] or ip[:port])".into());
    }
    let with_port = if trimmed.contains(':') {
        trimmed.to_owned()
    } else {
        format!("{trimmed}:{DEFAULT_PORT}")
    };
    if let Ok(sock) = with_port.parse::<SocketAddr>() {
        return match sock {
            SocketAddr::V4(_) => Ok(sock),
            SocketAddr::V6(_) => Err(format!(
                "error: IPv6 address '{trimmed}' is not supported (use IPv4 or hostname)"
            )),
        };
    }
    let resolved = with_port
        .to_socket_addrs()
        .map_err(|e| format!("error: failed to resolve '{trimmed}' (expected host[:port]): {e}"))?;
    let mut saw_v6 = false;
    for sock in resolved {
        if sock.is_ipv4() {
            return Ok(sock);
        }
        saw_v6 = true;
    }
    if saw_v6 {
        Err(format!(
            "error: host '{trimmed}' resolved only to IPv6, but client requires IPv4"
        ))
    } else {
        Err(format!("error: no addresses resolved for '{trimmed}'"))
    }
}

static NEXT_CLIENT_ID: AtomicU64 = AtomicU64::new(1);

fn next_client_id() -> u64 {
    let seq = NEXT_CLIENT_ID.fetch_add(1, Ordering::Relaxed);
    let pid = u64::from(std::process::id());
    ((pid << 32) ^ seq).max(1)
}

fn axis_to_i8(v: f32) -> i8 {
    if !v.is_finite() {
        return 0;
    }
    (v.clamp(-1.0, 1.0) * 127.0).round() as i8
}

/// Link & replication telemetry snapshot.
#[derive(Clone, Copy, Debug, Default)]
pub struct NetStatsSnapshot {
    pub rtt_ms: f64,
    pub packet_loss: f64,
    pub rx_kbps: f64,
    pub tx_kbps: f64,
    pub snapshot_hz: f64,
    pub input_hz: f64,
    pub snapshot_tick: u32,
    pub server_tick_hz: u16,
    pub connected: bool,
    pub connecting: bool,
}

struct NetTelemetry {
    window_start: Instant,
    prev_bytes_sent: u64,
    prev_bytes_received: u64,
    snapshots_in_window: u32,
    inputs_in_window: u32,
    kb_in_per_sec: f64,
    kb_out_per_sec: f64,
    snapshots_per_sec: f64,
    inputs_per_sec: f64,
    initialized: bool,
}

impl NetTelemetry {
    fn new(now: Instant) -> Self {
        Self {
            window_start: now,
            prev_bytes_sent: 0,
            prev_bytes_received: 0,
            snapshots_in_window: 0,
            inputs_in_window: 0,
            kb_in_per_sec: 0.0,
            kb_out_per_sec: 0.0,
            snapshots_per_sec: 0.0,
            inputs_per_sec: 0.0,
            initialized: false,
        }
    }

    fn record_snapshots(&mut self, count: u32) {
        self.snapshots_in_window = self.snapshots_in_window.saturating_add(count);
    }

    fn record_input(&mut self) {
        self.inputs_in_window = self.inputs_in_window.saturating_add(1);
    }

    fn sample(&mut self, now: Instant, link: LinkStats) {
        let elapsed = now.saturating_duration_since(self.window_start);
        if elapsed < TELEMETRY_WINDOW {
            return;
        }
        let secs = elapsed.as_secs_f64();
        let bytes_in = link.bytes_received.saturating_sub(self.prev_bytes_received);
        let bytes_out = link.bytes_sent.saturating_sub(self.prev_bytes_sent);
        let raw_kb_in = (bytes_in as f64) / 1024.0 / secs;
        let raw_kb_out = (bytes_out as f64) / 1024.0 / secs;
        let raw_snaps = f64::from(self.snapshots_in_window) / secs;
        let raw_inputs = f64::from(self.inputs_in_window) / secs;

        if !self.initialized {
            self.kb_in_per_sec = raw_kb_in;
            self.kb_out_per_sec = raw_kb_out;
            self.snapshots_per_sec = raw_snaps;
            self.inputs_per_sec = raw_inputs;
            self.initialized = true;
        } else {
            let a = TELEMETRY_EMA_ALPHA;
            self.kb_in_per_sec = self.kb_in_per_sec * (1.0 - a) + raw_kb_in * a;
            self.kb_out_per_sec = self.kb_out_per_sec * (1.0 - a) + raw_kb_out * a;
            self.snapshots_per_sec = self.snapshots_per_sec * (1.0 - a) + raw_snaps * a;
            self.inputs_per_sec = self.inputs_per_sec * (1.0 - a) + raw_inputs * a;
        }

        self.window_start = now;
        self.prev_bytes_sent = link.bytes_sent;
        self.prev_bytes_received = link.bytes_received;
        self.snapshots_in_window = 0;
        self.inputs_in_window = 0;
    }
}

struct Session {
    net: NetClient,
    rules_name: String,
    player_name: String,
    codec: &'static dyn GenreCodec,
    hello_sent: bool,
    welcomed: bool,
    rejected: Option<String>,
    player_id: Option<u32>,
    tick_hz: u16,
    tick: Tick,
    last_snapshot_tick: Tick,
    map_name: String,
    map_hash: u64,
    map_epoch: u16,
    recent_inputs: Box<dyn InputBuffer>,
    send_accumulator: f64,
    telemetry: NetTelemetry,
}

impl Session {
    fn connect(addr: SocketAddr, rules_name: &str, player_name: &str) -> Result<Self, String> {
        let trimmed = rules_name.trim();
        let resolved = if trimmed.is_empty() {
            DEFAULT_RULES_NAME
        } else {
            trimmed
        };
        let codec = lookup_genre(resolved)?;
        let client_id = next_client_id();
        let net = NetClient::connect_dev(addr, DEV_PROTOCOL_ID, client_id, &DEV_PRIVATE_KEY)
            .map_err(|e| e.to_string())?;
        Ok(Self {
            net,
            rules_name: resolved.to_owned(),
            player_name: player_name.trim().to_owned(),
            codec,
            hello_sent: false,
            welcomed: false,
            rejected: None,
            player_id: None,
            tick_hz: 30,
            tick: 0,
            last_snapshot_tick: 0,
            map_name: String::new(),
            map_hash: 0,
            map_epoch: 0,
            recent_inputs: codec.make_input_buffer(),
            send_accumulator: 0.0,
            telemetry: NetTelemetry::new(Instant::now()),
        })
    }

    fn disconnect(&mut self) {
        if self.hello_sent {
            self.send_control(&Control::Leave);
            let _ = self.net.flush();
        }
        self.net.disconnect();
        let _ = self.net.flush();
    }

    fn send_control(&mut self, msg: &Control) {
        self.net
            .send(Channel::ReliableOrdered, protocol::encode(msg));
    }

    fn send_hello(&mut self) {
        if !self.player_name.is_empty() {
            self.send_control(&Control::SetPlayerName {
                name: self.player_name.clone(),
            });
        }
        self.send_control(&Control::Hello(Hello {
            core_version: CORE_VERSION,
            rules_name: self.rules_name.clone(),
            rules_version: self.codec.rules_version(),
        }));
    }

    fn handle_controls(&mut self) {
        while let Some(bytes) = self.net.receive(Channel::ReliableOrdered) {
            match protocol::decode::<Control>(&bytes) {
                Ok(Control::Welcome(w)) => {
                    self.welcomed = true;
                    self.player_id = Some(w.player_id);
                    self.tick_hz = w.tick_hz.max(1);
                    self.tick = w.server_tick;
                    self.map_name = w.map_name;
                    self.map_hash = w.map_hash;
                    self.map_epoch = w.map_epoch;
                }
                Ok(Control::MapChange {
                    map_name,
                    map_hash,
                    map_epoch,
                    start_tick,
                }) => {
                    self.map_name = map_name;
                    self.map_hash = map_hash;
                    self.map_epoch = map_epoch;
                    self.tick = start_tick;
                    self.last_snapshot_tick = 0;
                }
                Ok(Control::Reject { reason }) => {
                    self.rejected = Some(format!("{reason:?}"));
                }
                _ => {}
            }
        }
    }

    fn drain_latest_snapshot(&mut self) -> (Option<FullSnapshot>, u32) {
        let mut latest: Option<FullSnapshot> = None;
        let mut received = 0u32;
        while let Some(bytes) = self.net.receive(Channel::Unreliable) {
            if let Ok(snap) = protocol::decode::<FullSnapshot>(&bytes)
                && snap.map_epoch == self.map_epoch
            {
                received = received.saturating_add(1);
                if snap.tick >= self.last_snapshot_tick {
                    self.last_snapshot_tick = snap.tick;
                    latest = Some(snap);
                }
            }
        }
        (latest, received)
    }

    fn send_basic_input(&mut self, input: BasicInput, vertical: i8) {
        self.tick = self.tick.wrapping_add(1);
        let payload =
            self.recent_inputs
                .push_basic(self.tick, self.last_snapshot_tick, input, vertical);
        self.net.send(Channel::Unreliable, payload);
        self.telemetry.record_input();
    }

    fn send_fps_input(&mut self, input: FpsControlInput) {
        self.tick = self.tick.wrapping_add(1);
        if let Some(payload) =
            self.recent_inputs
                .push_fps(self.tick, self.last_snapshot_tick, input)
        {
            self.net.send(Channel::Unreliable, payload);
            self.telemetry.record_input();
        }
    }
}

#[cfg(feature = "genre-space")]
struct LocalBot {
    session: Session,
    ai: SpaceBotAi,
}

/// Pure-Rust client owned behind the opaque FFI handle.
pub struct PopgunClient {
    rules_name: String,
    player_name: String,
    status_text: String,
    session: Option<Session>,
    server_addr: Option<SocketAddr>,
    entities: Vec<DecodedEntity>,
    move_override: Option<(f32, f32, f32)>,
    aim_override: Option<(f32, f32)>,
    fire_input: bool,
    boost_input: bool,
    drift_input: bool,
    missile_input: bool,
    missile_latched: bool,
    fps_input: Option<FpsControlInput>,
    #[cfg(feature = "genre-space")]
    bots: Vec<LocalBot>,
    #[cfg(feature = "genre-space")]
    bot_difficulty: BotDifficulty,
    #[cfg(feature = "genre-space")]
    desired_bot_count: usize,
}

impl Default for PopgunClient {
    fn default() -> Self {
        Self::new()
    }
}

impl PopgunClient {
    pub fn new() -> Self {
        Self {
            rules_name: DEFAULT_RULES_NAME.to_owned(),
            player_name: String::new(),
            status_text: "disconnected".to_owned(),
            session: None,
            server_addr: None,
            entities: Vec::new(),
            move_override: None,
            aim_override: None,
            fire_input: false,
            boost_input: false,
            drift_input: false,
            missile_input: false,
            missile_latched: false,
            fps_input: None,
            #[cfg(feature = "genre-space")]
            bots: Vec::new(),
            #[cfg(feature = "genre-space")]
            bot_difficulty: BotDifficulty::Normal,
            #[cfg(feature = "genre-space")]
            desired_bot_count: 0,
        }
    }

    pub fn set_rules_name(&mut self, name: &str) {
        let trimmed = name.trim();
        if !trimmed.is_empty() {
            self.rules_name = trimmed.to_owned();
        }
    }

    pub fn set_player_name(&mut self, name: &str) {
        self.player_name = name.trim().to_owned();
        if let Some(session) = &mut self.session
            && session.welcomed
            && !self.player_name.is_empty()
        {
            session.player_name = self.player_name.clone();
            session.send_control(&Control::SetPlayerName {
                name: self.player_name.clone(),
            });
        }
    }

    pub fn connect(&mut self, addr: &str) -> Result<(), String> {
        self.disconnect();
        let socket_addr = match resolve_server_addr(addr) {
            Ok(a) => a,
            Err(msg) => {
                self.status_text = msg.clone();
                return Err(msg);
            }
        };
        let session = match Session::connect(socket_addr, &self.rules_name, &self.player_name) {
            Ok(s) => s,
            Err(e) => {
                let msg = format!("error: connect failed: {e}");
                self.status_text = msg.clone();
                return Err(msg);
            }
        };
        let display = addr.trim();
        self.server_addr = Some(socket_addr);
        self.session = Some(session);
        self.status_text = format!("connecting to {display}");
        Ok(())
    }

    pub fn disconnect(&mut self) {
        #[cfg(feature = "genre-space")]
        {
            for mut bot in self.bots.drain(..) {
                bot.session.disconnect();
            }
        }
        if let Some(mut session) = self.session.take() {
            session.disconnect();
        }
        self.server_addr = None;
        self.entities.clear();
        self.missile_input = false;
        self.missile_latched = false;
        self.status_text = "disconnected".to_owned();
    }

    pub fn set_move_override_3d(&mut self, x: f32, y: f32, z: f32) {
        self.move_override = Some((x, y, z));
    }

    pub fn clear_move_override(&mut self) {
        self.move_override = None;
    }

    pub fn set_aim_override(&mut self, x: f32, y: f32) {
        self.aim_override = Some((x, y));
    }

    pub fn clear_aim_override(&mut self) {
        self.aim_override = None;
    }

    pub fn set_fire_input(&mut self, pressed: bool) {
        self.fire_input = pressed;
    }

    pub fn set_boost_input(&mut self, pressed: bool) {
        self.boost_input = pressed;
    }

    pub fn set_drift_input(&mut self, pressed: bool) {
        self.drift_input = pressed;
    }

    pub fn set_missile_input(&mut self, pressed: bool) {
        self.missile_input = pressed;
        if pressed {
            self.missile_latched = true;
        }
    }

    #[cfg(test)]
    pub(crate) fn drain_outbound_buttons(&mut self) -> u8 {
        Self::take_outbound_buttons(
            self.fire_input,
            self.boost_input,
            self.drift_input,
            self.missile_input,
            &mut self.missile_latched,
        )
    }

    pub(crate) fn take_outbound_buttons(
        fire_input: bool,
        boost_input: bool,
        drift_input: bool,
        missile_input: bool,
        missile_latched: &mut bool,
    ) -> u8 {
        let mut buttons = 0u8;
        if fire_input {
            buttons |= BTN_FIRE;
        }
        if boost_input {
            buttons |= BTN_BOOST;
        }
        if drift_input {
            buttons |= BTN_DRIFT;
        }
        if missile_input || std::mem::take(missile_latched) {
            buttons |= BTN_FIRE_MISSILE;
        }
        buttons
    }

    pub fn set_fps_input(&mut self, input: FpsControlInput) {
        self.fps_input = Some(input);
    }

    pub fn clear_fps_input(&mut self) {
        self.fps_input = None;
    }

    pub fn configure_bots(&mut self, count: u32, difficulty: u8) {
        #[cfg(feature = "genre-space")]
        {
            self.desired_bot_count = (count as usize).min(MAX_LOCAL_BOTS);
            self.bot_difficulty = BotDifficulty::from_u8(difficulty);
            self.reconcile_bots();
        }
        #[cfg(not(feature = "genre-space"))]
        {
            let _ = (count, difficulty, MAX_LOCAL_BOTS);
        }
    }

    pub fn bot_count(&self) -> u32 {
        #[cfg(feature = "genre-space")]
        {
            self.bots.len() as u32
        }
        #[cfg(not(feature = "genre-space"))]
        {
            0
        }
    }

    #[cfg(feature = "genre-space")]
    fn reconcile_bots(&mut self) {
        let Some(addr) = self.server_addr else {
            return;
        };
        if self.rules_name != "space" {
            return;
        }
        while self.bots.len() > self.desired_bot_count {
            if let Some(mut bot) = self.bots.pop() {
                bot.session.disconnect();
            }
        }
        while self.bots.len() < self.desired_bot_count {
            let idx = self.bots.len() as u32 + 1;
            let name = format!("BOT-{idx:02}");
            match Session::connect(addr, &self.rules_name, &name) {
                Ok(session) => self.bots.push(LocalBot {
                    session,
                    ai: SpaceBotAi::new(idx),
                }),
                Err(_) => break,
            }
        }
    }

    pub fn poll(&mut self, raw_dt: f64) {
        if !raw_dt.is_finite() || raw_dt < 0.0 {
            return;
        }
        let dt_secs = raw_dt.min(MAX_DT_SECS);
        let dt = Duration::from_secs_f64(dt_secs);

        let mut drop_session = false;
        if let Some(session) = &mut self.session {
            if let Err(err) = session.net.update(dt) {
                self.status_text = format!("net error: {err}");
                drop_session = true;
            } else if session.net.is_disconnected() {
                self.status_text = "disconnected".to_owned();
                drop_session = true;
            } else {
                if session.net.is_connected() && !session.hello_sent {
                    session.send_hello();
                    session.hello_sent = true;
                    self.status_text = "handshake".to_owned();
                }

                session.handle_controls();
                if let Some(reason) = session.rejected.take() {
                    self.status_text = format!("rejected: {reason}");
                    drop_session = true;
                } else {
                    let (latest, received) = session.drain_latest_snapshot();
                    session.telemetry.record_snapshots(received);

                    if let Some(snap) = latest {
                        self.entities.clear();
                        for ent in &snap.entities {
                            if let Some(decoded) = session.codec.decode_entity(ent.id, &ent.data) {
                                self.entities.push(decoded);
                            }
                        }
                    }

                    if session.welcomed {
                        if let Some(pid) = session.player_id {
                            self.status_text = format!("connected (player #{pid})");
                        }
                        let step_dt = 1.0 / f64::from(session.tick_hz.max(1));
                        session.send_accumulator += dt_secs;
                        if session.send_accumulator >= step_dt {
                            session.send_accumulator %= step_dt;
                            if session.codec.is_fps() {
                                if let Some(fps) = self.fps_input {
                                    session.send_fps_input(fps);
                                }
                            } else {
                                let (mx, my, mz) = self.move_override.unwrap_or((0.0, 0.0, 0.0));
                                let (ax, ay) = self.aim_override.unwrap_or((0.0, 0.0));
                                let buttons = Self::take_outbound_buttons(
                                    self.fire_input,
                                    self.boost_input,
                                    self.drift_input,
                                    self.missile_input,
                                    &mut self.missile_latched,
                                );
                                let input = BasicInput {
                                    move_x: axis_to_i8(mx),
                                    move_y: axis_to_i8(mz),
                                    aim_x: axis_to_i8(ax),
                                    aim_y: axis_to_i8(ay),
                                    buttons,
                                };
                                session.send_basic_input(input, axis_to_i8(my));
                            }
                        }
                    }

                    let stats = session.net.link_stats();
                    session.telemetry.sample(Instant::now(), stats);
                    let _ = session.net.flush();
                }
            }
        }

        if drop_session {
            self.disconnect();
        } else {
            #[cfg(feature = "genre-space")]
            {
                if self.is_connected() && self.bots.len() != self.desired_bot_count {
                    self.reconcile_bots();
                }
                let difficulty = self.bot_difficulty;
                let own_player_id = self.session.as_ref().and_then(|s| s.player_id);
                let snapshot_tick = self.session.as_ref().map_or(0, |s| s.last_snapshot_tick);
                let world_snapshot = &self.entities;
                for bot in &mut self.bots {
                    if bot.session.net.update(dt).is_err() || bot.session.net.is_disconnected() {
                        continue;
                    }
                    if bot.session.net.is_connected() && !bot.session.hello_sent {
                        bot.session.send_hello();
                        bot.session.hello_sent = true;
                    }
                    bot.session.handle_controls();
                    let _ = bot.session.drain_latest_snapshot();
                    if bot.session.welcomed {
                        let step_dt = 1.0 / f64::from(bot.session.tick_hz.max(1));
                        bot.session.send_accumulator += dt_secs;
                        let mut steps = 0u32;
                        while bot.session.send_accumulator >= step_dt && steps < 4 {
                            bot.session.send_accumulator -= step_dt;
                            steps += 1;
                            let owner = bot.session.player_id.unwrap_or(0);
                            let (input, vertical) = bot.ai.step(
                                step_dt as f32,
                                owner,
                                own_player_id,
                                difficulty,
                                snapshot_tick,
                                bot.session.tick_hz,
                                bot.session.tick,
                                world_snapshot,
                            );
                            bot.session.send_basic_input(input, vertical);
                        }
                        if bot.session.send_accumulator >= step_dt {
                            bot.session.send_accumulator %= step_dt;
                        }
                    }
                    let _ = bot.session.net.flush();
                }
            }
        }
    }

    pub fn is_connected(&self) -> bool {
        self.session.as_ref().is_some_and(|s| s.welcomed)
    }

    pub fn is_connecting(&self) -> bool {
        self.session.as_ref().is_some_and(|s| !s.welcomed)
    }

    pub fn player_id(&self) -> u32 {
        self.session.as_ref().and_then(|s| s.player_id).unwrap_or(0)
    }

    pub fn snapshot_tick(&self) -> u32 {
        self.session.as_ref().map_or(0, |s| s.last_snapshot_tick)
    }

    pub fn status_text(&self) -> &str {
        &self.status_text
    }

    pub fn map_name(&self) -> &str {
        self.session.as_ref().map_or("", |s| s.map_name.as_str())
    }

    pub fn map_hash(&self) -> u64 {
        self.session.as_ref().map_or(0, |s| s.map_hash)
    }

    pub fn map_epoch(&self) -> u16 {
        self.session.as_ref().map_or(0, |s| s.map_epoch)
    }

    pub fn entities(&self) -> &[DecodedEntity] {
        &self.entities
    }

    pub fn is_local_bot_owner(&self, owner: u32) -> bool {
        #[cfg(feature = "genre-space")]
        {
            self.bots.iter().any(|b| b.session.player_id == Some(owner))
        }
        #[cfg(not(feature = "genre-space"))]
        {
            let _ = owner;
            false
        }
    }

    pub fn net_stats(&self) -> NetStatsSnapshot {
        let Some(session) = &self.session else {
            return NetStatsSnapshot::default();
        };
        let link = session.net.link_stats();
        NetStatsSnapshot {
            rtt_ms: link.rtt.as_secs_f64() * 1000.0,
            packet_loss: link.packet_loss,
            rx_kbps: session.telemetry.kb_in_per_sec,
            tx_kbps: session.telemetry.kb_out_per_sec,
            snapshot_hz: session.telemetry.snapshots_per_sec,
            input_hz: session.telemetry.inputs_per_sec,
            snapshot_tick: session.last_snapshot_tick,
            server_tick_hz: session.tick_hz,
            connected: session.welcomed,
            connecting: !session.welcomed,
        }
    }
}

impl Drop for PopgunClient {
    fn drop(&mut self) {
        self.disconnect();
    }
}
