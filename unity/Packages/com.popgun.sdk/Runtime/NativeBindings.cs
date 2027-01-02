using System;
using System.Runtime.InteropServices;

namespace Popgun.Sdk
{
    /// <summary>
    /// Blittable replicated entity snapshot matching Rust <c>PopgunEntity</c> (48 bytes).
    /// Coordinates are in raw server space (right-handed Y-up); convert via <see cref="PopgunCoords"/>.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PopgunEntity
    {
        public ulong Id;
        public float X;
        public float Y;
        public float Z;
        public float Yaw;
        public float Pitch;
        public float Hp;
        public float Shield;
        public uint Owner;
        public byte Team;
        public byte Alive;
        public byte IsOwn;
        public byte IsBot;
        public byte ShotSeq;
        public byte Weapon;
        public byte Character;
        public byte Aux;

        public bool IsAlive => Alive != 0;
        public bool IsLocalPlayer => IsOwn != 0;
        public bool IsLocalBot => IsBot != 0;
    }

    /// <summary>
    /// Blittable link and replication telemetry snapshot matching Rust <c>PopgunNetStats</c> (64 bytes).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PopgunNetStats
    {
        public double RttMs;
        public double PacketLoss;
        public double RxKbps;
        public double TxKbps;
        public double SnapshotHz;
        public double InputHz;
        public uint SnapshotTick;
        public ushort ServerTickHz;
        public byte Connected;
        public byte Connecting;
        private ulong _pad;

        public bool IsConnected => Connected != 0;
        public bool IsConnecting => Connecting != 0;
    }

    /// <summary>
    /// Blittable static space arena obstacle in raw server coordinates matching Rust <c>PopgunObstacle</c> (20 bytes).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PopgunObstacle
    {
        public float X;
        public float Y;
        public float Z;
        public float Radius;
        /// <summary>0 = station, 1 = asteroid, 2 = overdrive gate, 3 = repair beacon.</summary>
        public uint Kind;
    }

    /// <summary>
    /// Low-level P/Invoke bindings to <c>libpopgun_unity</c> (<c>crates/sdk-unity</c>).
    /// Every function uses Cdecl and avoids <c>bool</c>/<c>usize</c> across the ABI boundary.
    /// </summary>
    public static class NativeBindings
    {
        public const uint ExpectedAbiVersion = 3;
        public const byte SpaceNoMap = 2;
        private const string LibName = "popgun_unity";

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint popgun_abi_version();

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint popgun_entity_size();

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint popgun_net_stats_size();

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint popgun_obstacle_size();

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr popgun_client_create();

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void popgun_client_destroy(IntPtr client);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern byte popgun_client_set_rules_name(
            IntPtr client,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string rulesName);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern byte popgun_client_set_player_name(
            IntPtr client,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string playerName);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern byte popgun_client_connect(
            IntPtr client,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string addr);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void popgun_client_disconnect(IntPtr client);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void popgun_client_poll(IntPtr client, double dt);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void popgun_client_set_move_override_3d(IntPtr client, float x, float y, float z);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void popgun_client_clear_move_override(IntPtr client);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void popgun_client_set_aim_override(IntPtr client, float x, float y);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void popgun_client_clear_aim_override(IntPtr client);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void popgun_client_set_fire_input(IntPtr client, byte pressed);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void popgun_client_set_boost_input(IntPtr client, byte pressed);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void popgun_client_set_drift_input(IntPtr client, byte pressed);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void popgun_client_set_missile_input(IntPtr client, byte pressed);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void popgun_client_set_fps_input(
            IntPtr client,
            sbyte moveForward,
            sbyte moveRight,
            short yawMrad,
            short pitchMrad,
            byte buttons,
            byte weapon,
            byte character);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void popgun_client_clear_fps_input(IntPtr client);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern void popgun_client_configure_bots(IntPtr client, uint count, byte difficulty);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint popgun_client_get_bot_count(IntPtr client);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern byte popgun_client_is_connected(IntPtr client);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern byte popgun_client_is_connecting(IntPtr client);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint popgun_client_get_player_id(IntPtr client);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint popgun_client_get_snapshot_tick(IntPtr client);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint popgun_client_get_status_text(IntPtr client, [Out] byte[] buf, uint cap);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint popgun_client_get_map_name(IntPtr client, [Out] byte[] buf, uint cap);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern ulong popgun_client_get_map_hash(IntPtr client);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern ushort popgun_client_get_map_epoch(IntPtr client);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint popgun_client_get_map_file_url(IntPtr client, [Out] byte[] buf, uint cap);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint popgun_client_get_map_file_sha256(IntPtr client, [Out] byte[] buf, uint cap);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint popgun_client_get_map_file_size(IntPtr client);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern byte popgun_client_verify_map_file(IntPtr client, byte[] data, uint len);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern byte popgun_client_set_map_bytes(IntPtr client, byte[] data, uint len);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern byte popgun_client_get_config_f64(
            IntPtr client,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string key,
            out double value);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern byte popgun_client_get_space_ammo(
            IntPtr client,
            out byte missiles,
            out byte torpedoes);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint popgun_client_get_entities(
            IntPtr client,
            [Out] PopgunEntity[] outBuf,
            uint maxCount);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern byte popgun_client_get_net_stats(IntPtr client, out PopgunNetStats outStats);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern uint popgun_space_obstacles(IntPtr client, [Out] PopgunObstacle[] outBuf, uint maxCount);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern byte popgun_space_can_request_dock(IntPtr client, byte team, float x, float y, float z);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern byte popgun_space_carrier_contact(
            IntPtr client,
            float fromX, float fromY, float fromZ,
            float toX, float toY, float toZ,
            [Out] float[] outPosXyz,
            [Out] float[] outNormalXyz);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern byte popgun_space_carrier_raycast(
            IntPtr client,
            float[] fromXyz,
            float[] toXyz,
            [Out] float[] outHitXyz,
            [Out] float[] outNormalXyz,
            out byte outTeam);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern byte popgun_space_subsystem_mount_normal(
            IntPtr client,
            float x, float y, float z,
            [Out] float[] outNormalXyz);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern byte popgun_space_carrier_pose(
            IntPtr client,
            byte team,
            [Out] float[] outOriginXyz,
            out float outYawRad);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern byte popgun_space_carrier_roll(
            IntPtr client,
            byte team,
            out float outRollRad);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern byte popgun_space_is_in_resupply_zone(IntPtr client, byte team, float x, float y, float z);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        public static extern byte popgun_space_arena_radius(IntPtr client, out float outM);

        /// <summary>
        /// Verifies the loaded native plugin matches the C# ABI version and blittable struct sizes.
        /// Throws <see cref="InvalidOperationException"/> on mismatch.
        /// </summary>
        public static void VerifyAbi()
        {
            uint abi = popgun_abi_version();
            if (abi != ExpectedAbiVersion)
            {
                throw new InvalidOperationException(
                    $"PopGun native ABI mismatch: expected {ExpectedAbiVersion}, got {abi}.");
            }

            int entitySize = Marshal.SizeOf<PopgunEntity>();
            uint nativeEntitySize = popgun_entity_size();
            if (entitySize != nativeEntitySize)
            {
                throw new InvalidOperationException(
                    $"PopgunEntity size mismatch: C#={entitySize}, Rust={nativeEntitySize}.");
            }

            int statsSize = Marshal.SizeOf<PopgunNetStats>();
            uint nativeStatsSize = popgun_net_stats_size();
            if (statsSize != nativeStatsSize)
            {
                throw new InvalidOperationException(
                    $"PopgunNetStats size mismatch: C#={statsSize}, Rust={nativeStatsSize}.");
            }

            int obstacleSize = Marshal.SizeOf<PopgunObstacle>();
            uint nativeObstacleSize = popgun_obstacle_size();
            if (obstacleSize != nativeObstacleSize)
            {
                throw new InvalidOperationException(
                    $"PopgunObstacle size mismatch: C#={obstacleSize}, Rust={nativeObstacleSize}.");
            }
        }
    }
}
