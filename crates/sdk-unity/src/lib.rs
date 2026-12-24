//! Native C ABI library for Unity (`libpopgun_unity`).
//!
//! Every exported function is panic-safe via `std::panic::catch_unwind` (the workspace
//! profile must keep `panic = "unwind"`, never `panic = "abort"`, so a Rust panic never
//! tears down the Unity Editor process).
//!
//! ABI rules:
//! - Zero `bool` and zero `usize` in any `#[repr(C)]` struct or `extern "C"` signature.
//! - Strings from C# are UTF-8 NUL-terminated `*const c_char`; invalid UTF-8 returns an error.
//! - Strings to C# are written into caller-owned `(*mut u8, u32)` buffers (UTF-8, NUL-terminated).
//! - Coordinates and angles are emitted in raw server space (right-handed Y-up); Unity's
//!   `PopgunCoords` performs the single coordinate conversion on the C# side.

#[cfg(feature = "genre-space")]
mod bot_ai;
mod client;
pub mod genre;

use std::ffi::{CStr, c_char};
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::ptr;

use client::PopgunClient;
use genre::FpsControlInput;

/// Incremented on any breaking layout or signature change.
pub const POPGUN_ABI_VERSION: u32 = 2;

/// Blittable replicated entity snapshot (48 bytes, 8-byte aligned).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct PopgunEntity {
    pub id: u64,
    pub x: f32,
    pub y: f32,
    pub z: f32,
    pub yaw: f32,
    pub pitch: f32,
    pub hp: f32,
    pub shield: f32,
    pub owner: u32,
    pub team: u8,
    pub alive: u8,
    pub is_own: u8,
    pub is_bot: u8,
    pub shot_seq: u8,
    pub weapon: u8,
    pub character: u8,
    pub _pad: u8,
}

/// Blittable link and replication telemetry snapshot (64 bytes, 8-byte aligned).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct PopgunNetStats {
    pub rtt_ms: f64,
    pub packet_loss: f64,
    pub rx_kbps: f64,
    pub tx_kbps: f64,
    pub snapshot_hz: f64,
    pub input_hz: f64,
    pub snapshot_tick: u32,
    pub server_tick_hz: u16,
    pub connected: u8,
    pub connecting: u8,
    pub _pad: [u8; 8],
}

/// Blittable static space arena obstacle in raw server coordinates (20 bytes, 4-byte aligned).
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct PopgunObstacle {
    pub x: f32,
    pub y: f32,
    pub z: f32,
    pub radius: f32,
    /// `0` = station, `1` = asteroid, `2` = overdrive gate, `3` = repair beacon.
    pub kind: u32,
}

fn read_utf8<'a>(ptr: *const c_char) -> Option<&'a str> {
    if ptr.is_null() {
        return None;
    }
    // SAFETY: Caller passes a valid NUL-terminated C string pointer.
    unsafe { CStr::from_ptr(ptr) }.to_str().ok()
}

fn write_utf8_buf(text: &str, buf: *mut u8, cap: u32) -> u32 {
    if buf.is_null() || cap == 0 {
        return 0;
    }
    let max_bytes = (cap as usize).saturating_sub(1);
    let bytes = text.as_bytes();
    let mut len = bytes.len().min(max_bytes);
    // Never split a multi-byte UTF-8 character at the truncation boundary.
    while len > 0 && !text.is_char_boundary(len) {
        len -= 1;
    }
    // SAFETY: `buf` is valid for `cap` writable bytes; `len < cap`.
    unsafe {
        ptr::copy_nonoverlapping(bytes.as_ptr(), buf, len);
        *buf.add(len) = 0;
    }
    len as u32
}

/// Returns the native ABI version so C# can verify plugin compatibility.
#[unsafe(no_mangle)]
pub extern "C" fn popgun_abi_version() -> u32 {
    POPGUN_ABI_VERSION
}

/// Returns `size_of::<PopgunEntity>()` for runtime C# struct layout verification.
#[unsafe(no_mangle)]
pub extern "C" fn popgun_entity_size() -> u32 {
    size_of::<PopgunEntity>() as u32
}

/// Returns `size_of::<PopgunNetStats>()` for runtime C# struct layout verification.
#[unsafe(no_mangle)]
pub extern "C" fn popgun_net_stats_size() -> u32 {
    size_of::<PopgunNetStats>() as u32
}

/// Returns `size_of::<PopgunObstacle>()` for runtime C# struct layout verification.
#[unsafe(no_mangle)]
pub extern "C" fn popgun_obstacle_size() -> u32 {
    size_of::<PopgunObstacle>() as u32
}

/// Allocates a new `PopgunClient` instance. Must be freed with `popgun_client_destroy`.
#[unsafe(no_mangle)]
pub extern "C" fn popgun_client_create() -> *mut PopgunClient {
    catch_unwind(|| Box::into_raw(Box::new(PopgunClient::new()))).unwrap_or(ptr::null_mut())
}

/// Frees a `PopgunClient` handle. Passing null is a safe no-op.
///
/// # Safety
/// `client` must either be null or a pointer previously returned by `popgun_client_create`
/// that has not yet been destroyed.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_destroy(client: *mut PopgunClient) {
    if client.is_null() {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| {
        // SAFETY: `client` came from `Box::into_raw` in `popgun_client_create`.
        drop(unsafe { Box::from_raw(client) });
    }));
}

/// Sets the ruleset name (e.g. `"space"`, `"fps"`). Returns `1` on success, `0` on invalid input.
///
/// # Safety
/// `client` must be a valid handle; `rules_name` must be a valid NUL-terminated UTF-8 string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_set_rules_name(
    client: *mut PopgunClient,
    rules_name: *const c_char,
) -> u8 {
    if client.is_null() {
        return 0;
    }
    catch_unwind(AssertUnwindSafe(|| {
        let Some(name) = read_utf8(rules_name) else {
            return 0;
        };
        // SAFETY: `client` is non-null and exclusively borrowed during the call.
        unsafe { &mut *client }.set_rules_name(name);
        1
    }))
    .unwrap_or(0)
}

/// Sets the player display name. Returns `1` on success, `0` on invalid input.
///
/// # Safety
/// `client` must be a valid handle; `player_name` must be a valid NUL-terminated UTF-8 string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_set_player_name(
    client: *mut PopgunClient,
    player_name: *const c_char,
) -> u8 {
    if client.is_null() {
        return 0;
    }
    catch_unwind(AssertUnwindSafe(|| {
        let Some(name) = read_utf8(player_name) else {
            return 0;
        };
        // SAFETY: `client` is non-null and exclusively borrowed during the call.
        unsafe { &mut *client }.set_player_name(name);
        1
    }))
    .unwrap_or(0)
}

/// Connects to a PopGun UDP server (`"ip:port"`). Returns `1` if socket setup succeeded, `0` on error.
///
/// # Safety
/// `client` must be a valid handle; `addr` must be a valid NUL-terminated UTF-8 string.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_connect(
    client: *mut PopgunClient,
    addr: *const c_char,
) -> u8 {
    if client.is_null() {
        return 0;
    }
    catch_unwind(AssertUnwindSafe(|| {
        let Some(addr_str) = read_utf8(addr) else {
            return 0;
        };
        // SAFETY: `client` is non-null and exclusively borrowed during the call.
        let c = unsafe { &mut *client };
        match c.connect(addr_str) {
            Ok(()) => 1,
            Err(_) => 0,
        }
    }))
    .unwrap_or(0)
}

/// Disconnects the active session and all local bots.
///
/// # Safety
/// `client` must be null or a valid handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_disconnect(client: *mut PopgunClient) {
    if client.is_null() {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| {
        // SAFETY: `client` is non-null and exclusively borrowed during the call.
        unsafe { &mut *client }.disconnect();
    }));
}

/// Advances networking, snapshot decoding, and input transmission by `dt` seconds.
///
/// # Safety
/// `client` must be null or a valid handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_poll(client: *mut PopgunClient, dt: f64) {
    if client.is_null() {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| {
        // SAFETY: `client` is non-null and exclusively borrowed during the call.
        unsafe { &mut *client }.poll(dt);
    }));
}

/// Sets normalized 3D movement/thrust override in server axes (`[-1, 1]`).
///
/// # Safety
/// `client` must be null or a valid handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_set_move_override_3d(
    client: *mut PopgunClient,
    x: f32,
    y: f32,
    z: f32,
) {
    if client.is_null() {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| {
        // SAFETY: `client` is non-null and exclusively borrowed during the call.
        unsafe { &mut *client }.set_move_override_3d(x, y, z);
    }));
}

/// Clears the 3D movement override.
///
/// # Safety
/// `client` must be null or a valid handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_clear_move_override(client: *mut PopgunClient) {
    if client.is_null() {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| {
        // SAFETY: `client` is non-null and exclusively borrowed during the call.
        unsafe { &mut *client }.clear_move_override();
    }));
}

/// Sets normalized 2D aim override (`[-1, 1]`).
///
/// # Safety
/// `client` must be null or a valid handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_set_aim_override(client: *mut PopgunClient, x: f32, y: f32) {
    if client.is_null() {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| {
        // SAFETY: `client` is non-null and exclusively borrowed during the call.
        unsafe { &mut *client }.set_aim_override(x, y);
    }));
}

/// Clears the 2D aim override.
///
/// # Safety
/// `client` must be null or a valid handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_clear_aim_override(client: *mut PopgunClient) {
    if client.is_null() {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| {
        // SAFETY: `client` is non-null and exclusively borrowed during the call.
        unsafe { &mut *client }.clear_aim_override();
    }));
}

/// Sets the fire button state (`0` = released, non-zero = pressed).
///
/// # Safety
/// `client` must be null or a valid handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_set_fire_input(client: *mut PopgunClient, pressed: u8) {
    if client.is_null() {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| {
        // SAFETY: `client` is non-null and exclusively borrowed during the call.
        unsafe { &mut *client }.set_fire_input(pressed != 0);
    }));
}

/// Sets the boost button state (`0` = released, non-zero = pressed).
///
/// # Safety
/// `client` must be null or a valid handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_set_boost_input(client: *mut PopgunClient, pressed: u8) {
    if client.is_null() {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| {
        // SAFETY: `client` is non-null and exclusively borrowed during the call.
        unsafe { &mut *client }.set_boost_input(pressed != 0);
    }));
}

/// Sets the flight-assist-off / drift button state (`0` = released, non-zero = pressed).
///
/// # Safety
/// `client` must be null or a valid handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_set_drift_input(client: *mut PopgunClient, pressed: u8) {
    if client.is_null() {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| {
        // SAFETY: `client` is non-null and exclusively borrowed during the call.
        unsafe { &mut *client }.set_drift_input(pressed != 0);
    }));
}

/// Sets the homing missile launch button state (`0` = released, non-zero = pressed & latched).
///
/// # Safety
/// `client` must be null or a valid handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_set_missile_input(client: *mut PopgunClient, pressed: u8) {
    if client.is_null() {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| {
        // SAFETY: `client` is non-null and exclusively borrowed during the call.
        unsafe { &mut *client }.set_missile_input(pressed != 0);
    }));
}

/// Sets the FPS control input frame.
///
/// # Safety
/// `client` must be null or a valid handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_set_fps_input(
    client: *mut PopgunClient,
    move_forward: i8,
    move_right: i8,
    yaw_mrad: i16,
    pitch_mrad: i16,
    buttons: u8,
    weapon: u8,
    character: u8,
) {
    if client.is_null() {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| {
        // SAFETY: `client` is non-null and exclusively borrowed during the call.
        unsafe { &mut *client }.set_fps_input(FpsControlInput {
            move_forward,
            move_right,
            yaw_mrad,
            pitch_mrad,
            buttons,
            client_tick: None,
            weapon,
            character,
        });
    }));
}

/// Clears the FPS control input frame.
///
/// # Safety
/// `client` must be null or a valid handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_clear_fps_input(client: *mut PopgunClient) {
    if client.is_null() {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| {
        // SAFETY: `client` is non-null and exclusively borrowed during the call.
        unsafe { &mut *client }.clear_fps_input();
    }));
}

/// Configures local stress-test bots (`count` clamped to `0..=24`, `difficulty`: `0`=Easy, `1`=Normal, `2`=Hard).
///
/// # Safety
/// `client` must be null or a valid handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_configure_bots(
    client: *mut PopgunClient,
    count: u32,
    difficulty: u8,
) {
    if client.is_null() {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| {
        // SAFETY: `client` is non-null and exclusively borrowed during the call.
        unsafe { &mut *client }.configure_bots(count, difficulty);
    }));
}

/// Returns the number of active local bots.
///
/// # Safety
/// `client` must be null or a valid handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_get_bot_count(client: *const PopgunClient) -> u32 {
    if client.is_null() {
        return 0;
    }
    catch_unwind(AssertUnwindSafe(|| {
        // SAFETY: `client` is non-null and valid for shared read.
        unsafe { &*client }.bot_count()
    }))
    .unwrap_or(0)
}

/// Returns `1` when welcomed by the server, `0` otherwise.
///
/// # Safety
/// `client` must be null or a valid handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_is_connected(client: *const PopgunClient) -> u8 {
    if client.is_null() {
        return 0;
    }
    catch_unwind(AssertUnwindSafe(|| {
        // SAFETY: `client` is non-null and valid for shared read.
        u8::from(unsafe { &*client }.is_connected())
    }))
    .unwrap_or(0)
}

/// Returns `1` while connecting/handshaking, `0` otherwise.
///
/// # Safety
/// `client` must be null or a valid handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_is_connecting(client: *const PopgunClient) -> u8 {
    if client.is_null() {
        return 0;
    }
    catch_unwind(AssertUnwindSafe(|| {
        // SAFETY: `client` is non-null and valid for shared read.
        u8::from(unsafe { &*client }.is_connecting())
    }))
    .unwrap_or(0)
}

/// Returns the assigned player ID (`0` when not connected).
///
/// # Safety
/// `client` must be null or a valid handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_get_player_id(client: *const PopgunClient) -> u32 {
    if client.is_null() {
        return 0;
    }
    catch_unwind(AssertUnwindSafe(|| {
        // SAFETY: `client` is non-null and valid for shared read.
        unsafe { &*client }.player_id()
    }))
    .unwrap_or(0)
}

/// Returns the latest received snapshot tick.
///
/// # Safety
/// `client` must be null or a valid handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_get_snapshot_tick(client: *const PopgunClient) -> u32 {
    if client.is_null() {
        return 0;
    }
    catch_unwind(AssertUnwindSafe(|| {
        // SAFETY: `client` is non-null and valid for shared read.
        unsafe { &*client }.snapshot_tick()
    }))
    .unwrap_or(0)
}

/// Writes the UTF-8 status text into `buf` (NUL-terminated) and returns the byte count written.
///
/// # Safety
/// `client` must be null or a valid handle; `buf` must point to at least `cap` writable bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_get_status_text(
    client: *const PopgunClient,
    buf: *mut u8,
    cap: u32,
) -> u32 {
    if client.is_null() {
        return 0;
    }
    catch_unwind(AssertUnwindSafe(|| {
        // SAFETY: `client` is non-null and valid for shared read.
        let text = unsafe { &*client }.status_text();
        write_utf8_buf(text, buf, cap)
    }))
    .unwrap_or(0)
}

/// Writes the UTF-8 current map name into `buf` (NUL-terminated) and returns the byte count written.
///
/// # Safety
/// `client` must be null or a valid handle; `buf` must point to at least `cap` writable bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_get_map_name(
    client: *const PopgunClient,
    buf: *mut u8,
    cap: u32,
) -> u32 {
    if client.is_null() {
        return 0;
    }
    catch_unwind(AssertUnwindSafe(|| {
        // SAFETY: `client` is non-null and valid for shared read.
        let text = unsafe { &*client }.map_name();
        write_utf8_buf(text, buf, cap)
    }))
    .unwrap_or(0)
}

/// Returns the current map hash (`0` when not connected).
///
/// # Safety
/// `client` must be null or a valid handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_get_map_hash(client: *const PopgunClient) -> u64 {
    if client.is_null() {
        return 0;
    }
    catch_unwind(AssertUnwindSafe(|| {
        // SAFETY: `client` is non-null and valid for shared read.
        unsafe { &*client }.map_hash()
    }))
    .unwrap_or(0)
}

/// Returns the current map epoch (`0` when not connected).
///
/// # Safety
/// `client` must be null or a valid handle.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_get_map_epoch(client: *const PopgunClient) -> u16 {
    if client.is_null() {
        return 0;
    }
    catch_unwind(AssertUnwindSafe(|| {
        // SAFETY: `client` is non-null and valid for shared read.
        unsafe { &*client }.map_epoch()
    }))
    .unwrap_or(0)
}

/// Copies up to `max_count` replicated entities into `out_buf` and returns the number written.
///
/// # Safety
/// `client` must be null or a valid handle; `out_buf` must point to at least `max_count`
/// writable `PopgunEntity` elements when `max_count > 0`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_get_entities(
    client: *const PopgunClient,
    out_buf: *mut PopgunEntity,
    max_count: u32,
) -> u32 {
    if client.is_null() || out_buf.is_null() || max_count == 0 {
        return 0;
    }
    catch_unwind(AssertUnwindSafe(|| {
        // SAFETY: `client` is non-null and valid for shared read.
        let c = unsafe { &*client };
        let own_id = c.player_id();
        let src = c.entities();
        let count = src.len().min(max_count as usize);
        for (i, e) in src.iter().take(count).enumerate() {
            let entry = PopgunEntity {
                id: e.id,
                x: e.x,
                y: e.y,
                z: e.z,
                yaw: e.yaw,
                pitch: e.pitch,
                hp: e.hp,
                shield: e.shield,
                owner: e.owner,
                team: e.team,
                alive: u8::from(e.alive),
                is_own: u8::from(own_id != 0 && e.owner == own_id),
                is_bot: u8::from(c.is_local_bot_owner(e.owner)),
                shot_seq: e.shot_seq,
                weapon: e.weapon,
                character: e.character,
                _pad: 0,
            };
            // SAFETY: `i < count <= max_count` and `out_buf` is valid for `max_count` elements.
            unsafe {
                out_buf.add(i).write(entry);
            }
        }
        count as u32
    }))
    .unwrap_or(0)
}

/// Writes link & replication telemetry into `out_stats`. Returns `1` on success, `0` on null input.
///
/// # Safety
/// `client` must be a valid handle; `out_stats` must point to a writable `PopgunNetStats`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_client_get_net_stats(
    client: *const PopgunClient,
    out_stats: *mut PopgunNetStats,
) -> u8 {
    if client.is_null() || out_stats.is_null() {
        return 0;
    }
    catch_unwind(AssertUnwindSafe(|| {
        // SAFETY: `client` is non-null and valid for shared read.
        let s = unsafe { &*client }.net_stats();
        let stats = PopgunNetStats {
            rtt_ms: s.rtt_ms,
            packet_loss: s.packet_loss,
            rx_kbps: s.rx_kbps,
            tx_kbps: s.tx_kbps,
            snapshot_hz: s.snapshot_hz,
            input_hz: s.input_hz,
            snapshot_tick: s.snapshot_tick,
            server_tick_hz: s.server_tick_hz,
            connected: u8::from(s.connected),
            connecting: u8::from(s.connecting),
            _pad: [0; 8],
        };
        // SAFETY: `out_stats` is non-null and writable.
        unsafe {
            out_stats.write(stats);
        }
        1
    }))
    .unwrap_or(0)
}

/// Copies the authoritative Space Arena obstacles into `out_buf` (in raw server coordinates)
/// and returns the total obstacle count written (or total available when `out_buf` is null).
/// Returns `0` when built without `feature = "genre-space"`.
///
/// # Safety
/// When `out_buf` is non-null, it must point to at least `max_count` writable `PopgunObstacle`s.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn popgun_space_obstacles(
    out_buf: *mut PopgunObstacle,
    max_count: u32,
) -> u32 {
    #[cfg(feature = "genre-space")]
    {
        catch_unwind(AssertUnwindSafe(|| {
            let obstacles = rules_space::default_arena_obstacles();
            if out_buf.is_null() || max_count == 0 {
                return obstacles.len() as u32;
            }
            let count = obstacles.len().min(max_count as usize);
            for (i, o) in obstacles.iter().take(count).enumerate() {
                let item = PopgunObstacle {
                    x: o.center[0],
                    y: o.center[1],
                    z: o.center[2],
                    radius: o.radius,
                    kind: u32::from(!o.is_station),
                };
                // SAFETY: `i < count <= max_count` and `out_buf` is valid for `max_count` items.
                unsafe {
                    out_buf.add(i).write(item);
                }
            }
            count as u32
        }))
        .unwrap_or(0)
    }
    #[cfg(not(feature = "genre-space"))]
    {
        let _ = (out_buf, max_count);
        0
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::ffi::CString;

    #[test]
    fn ffi_struct_layouts_are_fixed_and_aligned() {
        assert_eq!(size_of::<PopgunEntity>(), 48);
        assert_eq!(align_of::<PopgunEntity>(), 8);
        assert_eq!(size_of::<PopgunNetStats>(), 64);
        assert_eq!(align_of::<PopgunNetStats>(), 8);
        assert_eq!(size_of::<PopgunObstacle>(), 20);
        assert_eq!(align_of::<PopgunObstacle>(), 4);
        assert_eq!(popgun_abi_version(), POPGUN_ABI_VERSION);
        assert_eq!(popgun_entity_size(), 48);
        assert_eq!(popgun_net_stats_size(), 64);
        assert_eq!(popgun_obstacle_size(), 20);
    }

    #[test]
    fn null_handles_and_invalid_utf8_are_safe() {
        unsafe {
            popgun_client_destroy(ptr::null_mut());
            popgun_client_disconnect(ptr::null_mut());
            popgun_client_poll(ptr::null_mut(), 0.016);
            popgun_client_set_missile_input(ptr::null_mut(), 1);
            assert_eq!(popgun_client_is_connected(ptr::null()), 0);
            assert_eq!(popgun_client_get_player_id(ptr::null()), 0);

            let client = popgun_client_create();
            assert!(!client.is_null());

            // Non-finite and negative dt must be ignored without panicking.
            popgun_client_poll(client, f64::NAN);
            popgun_client_poll(client, -1.0);
            popgun_client_poll(client, f64::INFINITY);

            // Invalid UTF-8 rejected cleanly.
            let bad_utf8: [u8; 3] = [0xFF, 0xFE, 0x00];
            assert_eq!(
                popgun_client_set_rules_name(client, bad_utf8.as_ptr().cast()),
                0
            );
            assert_eq!(popgun_client_connect(client, bad_utf8.as_ptr().cast()), 0);

            // Status buffer writes valid NUL-terminated UTF-8.
            let mut buf = [0u8; 128];
            let written = popgun_client_get_status_text(client, buf.as_mut_ptr(), buf.len() as u32);
            assert!(written > 0);
            let status = std::str::from_utf8(&buf[..written as usize]).expect("utf8");
            assert_eq!(status, "disconnected");

            // Invalid port and IPv6 addresses fail deterministically without DNS hangs and populate error status.
            let bad_port = CString::new("127.0.0.1:99999").expect("cstring");
            assert_eq!(popgun_client_connect(client, bad_port.as_ptr()), 0);
            let err_len = popgun_client_get_status_text(client, buf.as_mut_ptr(), buf.len() as u32);
            let err_status = std::str::from_utf8(&buf[..err_len as usize]).expect("utf8");
            assert!(
                err_status.starts_with("error:"),
                "expected error status, got: {err_status}"
            );

            let ipv6_addr = CString::new("[::1]:7777").expect("cstring");
            assert_eq!(popgun_client_connect(client, ipv6_addr.as_ptr()), 0);

            let mut stats = PopgunNetStats::default();
            assert_eq!(popgun_client_get_net_stats(client, &raw mut stats), 1);
            assert_eq!(stats.connected, 0);

            popgun_client_destroy(client);
        }
    }

    #[test]
    fn missile_latch_survives_until_outbound_send_tick() {
        let mut c = PopgunClient::new();
        c.set_missile_input(true);
        c.set_missile_input(false);
        // Non-sending polls must not drop a latched single-frame tap.
        c.poll(0.004);
        c.poll(0.004);
        assert_ne!(c.drain_outbound_buttons() & genre::BTN_FIRE_MISSILE, 0);
        assert_eq!(c.drain_outbound_buttons() & genre::BTN_FIRE_MISSILE, 0);

        c.set_missile_input(true);
        c.disconnect();
        assert_eq!(c.drain_outbound_buttons() & genre::BTN_FIRE_MISSILE, 0);
    }

    #[cfg(feature = "genre-space")]
    #[test]
    fn space_obstacles_export_matches_rules_space() {
        let expected = rules_space::default_arena_obstacles();
        let total = unsafe { popgun_space_obstacles(ptr::null_mut(), 0) };
        assert_eq!(total as usize, expected.len());
        assert!(total > 0);

        let mut buf = vec![PopgunObstacle::default(); expected.len()];
        let written = unsafe { popgun_space_obstacles(buf.as_mut_ptr(), buf.len() as u32) };
        assert_eq!(written as usize, expected.len());
        assert!((buf[0].x - expected[0].center[0]).abs() < f32::EPSILON);
        assert!((buf[0].radius - expected[0].radius).abs() < f32::EPSILON);
    }

    #[cfg(feature = "genre-space")]
    #[test]
    fn loopback_handshake_and_snapshot_decode() {
        use net::{NetServer, ServerNetEvent};
        use protocol::{Control, EntityState, FullSnapshot, Welcome};
        use sim::FieldWriter;

        let mut server = NetServer::bind(
            "127.0.0.1:0".parse().expect("addr"),
            vec![],
            net::DEV_PROTOCOL_ID,
            net::DEV_PRIVATE_KEY,
        )
        .expect("bind");
        let addr = server.local_addr().expect("local_addr");

        let client = popgun_client_create();
        let addr_c = CString::new(addr.to_string()).expect("cstring");
        let rules_c = CString::new("space").expect("cstring");
        let name_c = CString::new("UnityAce").expect("cstring");

        unsafe {
            assert_eq!(popgun_client_set_rules_name(client, rules_c.as_ptr()), 1);
            assert_eq!(popgun_client_set_player_name(client, name_c.as_ptr()), 1);
            assert_eq!(popgun_client_connect(client, addr_c.as_ptr()), 1);
        }

        let mut welcomed = false;
        let mut connected_cid = None;
        for _ in 0..200 {
            unsafe { popgun_client_poll(client, 0.016) };
            for ev in server
                .update(std::time::Duration::from_millis(16))
                .expect("update")
            {
                if let ServerNetEvent::Connected(cid) = ev {
                    connected_cid = Some(cid);
                }
            }
            if let Some(cid) = connected_cid {
                while let Some(bytes) = server.receive(cid, net::Channel::ReliableOrdered) {
                    if let Ok(Control::Hello(_)) = protocol::decode::<Control>(&bytes) {
                        server.send(
                            cid,
                            net::Channel::ReliableOrdered,
                            protocol::encode(&Control::Welcome(Welcome {
                                player_id: 7,
                                server_tick: 100,
                                tick_hz: 30,
                                map_name: "orbital-arena".to_owned(),
                                map_hash: 0xABCD,
                                map_epoch: 1,
                            })),
                        );
                        let mut fw = FieldWriter::default();
                        fw.write_f32(12.5); // x
                        fw.write_f32(3.0); // y
                        fw.write_f32(-45.0); // z
                        fw.write_u32(7); // owner
                        fw.write_f32(88.0); // hull
                        fw.write_f32(42.0); // shield
                        fw.write_u8(1); // alive
                        let snap = FullSnapshot {
                            tick: 101,
                            map_epoch: 1,
                            entities: vec![EntityState {
                                id: 99,
                                data: fw.as_bytes().to_vec(),
                            }],
                        };
                        server.send(cid, net::Channel::Unreliable, protocol::encode(&snap));
                        welcomed = true;
                    }
                }
            }
            server.flush();
            if welcomed && unsafe { popgun_client_get_snapshot_tick(client) } == 101 {
                break;
            }
            std::thread::sleep(std::time::Duration::from_millis(5));
        }

        let mut status_buf = [0u8; 128];
        let status_len = unsafe {
            popgun_client_get_status_text(client, status_buf.as_mut_ptr(), status_buf.len() as u32)
        };
        let status_str = std::str::from_utf8(&status_buf[..status_len as usize]).unwrap_or("");

        unsafe {
            assert_eq!(
                popgun_client_is_connected(client),
                1,
                "status={status_str} connected_cid={connected_cid:?} welcomed={welcomed}"
            );
            assert_eq!(popgun_client_get_player_id(client), 7);
            assert_eq!(popgun_client_get_snapshot_tick(client), 101);
            assert_eq!(popgun_client_get_map_hash(client), 0xABCD);
            assert_eq!(popgun_client_get_map_epoch(client), 1);

            let mut entities = [PopgunEntity::default(); 4];
            let n = popgun_client_get_entities(client, entities.as_mut_ptr(), 4);
            assert_eq!(n, 1);
            assert_eq!(entities[0].id, 99);
            assert_eq!(entities[0].owner, 7);
            assert_eq!(entities[0].is_own, 1);
            assert_eq!(entities[0].alive, 1);
            assert!((entities[0].x - 12.5).abs() < 1e-4);
            assert!((entities[0].y - 3.0).abs() < 1e-4);
            assert!((entities[0].z - (-45.0)).abs() < 1e-4);
            assert!((entities[0].hp - 88.0).abs() < 1e-4);
            assert!((entities[0].shield - 42.0).abs() < 1e-4);

            popgun_client_destroy(client);
        }
    }
}
