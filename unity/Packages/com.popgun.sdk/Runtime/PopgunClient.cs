using System;
using System.Text;
using UnityEngine;

namespace Popgun.Sdk
{
    /// <summary>
    /// Unity MonoBehaviour wrapper around the native Rust <c>PopgunClient</c>.
    /// Polls the network session each frame in <see cref="Update"/> and exposes zero-allocation
    /// entity snapshot buffers, telemetry, and 6DoF / FPS input controls.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class PopgunClient : MonoBehaviour
    {
        [SerializeField] private string rulesName = "space";
        [SerializeField] private string playerName = "UnityPilot";

        private IntPtr _handle = IntPtr.Zero;
        private PopgunEntity[] _entityBuffer = new PopgunEntity[64];
        private int _entityCount;
        private readonly byte[] _textBuffer = new byte[2048];
        private PopgunNetStats _netStats;

        public bool IsNativeReady => _handle != IntPtr.Zero;
        public bool IsConnected => _handle != IntPtr.Zero && NativeBindings.popgun_client_is_connected(_handle) != 0;
        public bool IsConnecting => _handle != IntPtr.Zero && NativeBindings.popgun_client_is_connecting(_handle) != 0;
        public uint PlayerId => _handle != IntPtr.Zero ? NativeBindings.popgun_client_get_player_id(_handle) : 0;
        public uint SnapshotTick => _handle != IntPtr.Zero ? NativeBindings.popgun_client_get_snapshot_tick(_handle) : 0;
        public ulong MapHash => _handle != IntPtr.Zero ? NativeBindings.popgun_client_get_map_hash(_handle) : 0;
        public ushort MapEpoch => _handle != IntPtr.Zero ? NativeBindings.popgun_client_get_map_epoch(_handle) : (ushort)0;
        public uint BotCount => _handle != IntPtr.Zero ? NativeBindings.popgun_client_get_bot_count(_handle) : 0;
        public ReadOnlySpan<PopgunEntity> Entities => new ReadOnlySpan<PopgunEntity>(_entityBuffer, 0, _entityCount);
        public PopgunNetStats NetStats => _netStats;

        public string StatusText => ReadNativeString(NativeBindings.popgun_client_get_status_text);
        public string MapName => ReadNativeString(NativeBindings.popgun_client_get_map_name);
        public string MapFileUrl => ReadNativeString(NativeBindings.popgun_client_get_map_file_url);
        public string MapFileSha256 => ReadNativeString(NativeBindings.popgun_client_get_map_file_sha256);
        public uint MapFileSize => _handle != IntPtr.Zero ? NativeBindings.popgun_client_get_map_file_size(_handle) : 0;

        private void Awake()
        {
            EnsureNativeCreated();
        }

        private void Update()
        {
            if (_handle == IntPtr.Zero)
            {
                return;
            }

            NativeBindings.popgun_client_poll(_handle, Time.unscaledDeltaTime);
            RefreshSnapshots();
        }

        private void OnApplicationQuit()
        {
            DisposeNative();
        }

        private void OnDestroy()
        {
            DisposeNative();
        }

        public void EnsureNativeCreated()
        {
            if (_handle != IntPtr.Zero)
            {
                return;
            }

            NativeBindings.VerifyAbi();
            _handle = NativeBindings.popgun_client_create();
            if (_handle == IntPtr.Zero)
            {
                throw new InvalidOperationException("popgun_client_create returned null.");
            }

            SetRulesName(rulesName);
            SetPlayerName(playerName);
        }

        public void SetRulesName(string name)
        {
            rulesName = string.IsNullOrWhiteSpace(name) ? "space" : name.Trim();
            if (_handle != IntPtr.Zero)
            {
                NativeBindings.popgun_client_set_rules_name(_handle, rulesName);
            }
        }

        public void SetPlayerName(string name)
        {
            playerName = name?.Trim() ?? string.Empty;
            if (_handle != IntPtr.Zero)
            {
                NativeBindings.popgun_client_set_player_name(_handle, playerName);
            }
        }

        public bool Connect(string addr)
        {
            EnsureNativeCreated();
            if (string.IsNullOrWhiteSpace(addr))
            {
                return false;
            }

            return NativeBindings.popgun_client_connect(_handle, addr.Trim()) != 0;
        }

        public void Disconnect()
        {
            if (_handle != IntPtr.Zero)
            {
                NativeBindings.popgun_client_disconnect(_handle);
                _entityCount = 0;
            }
        }

        /// <summary>
        /// Sets 3D movement input in server thrust axes: <c>x</c> = right (+1), <c>y</c> = up (+1),
        /// <c>z</c> = forward (+1). For Unity local space, pass <c>(right, up, forward)</c> directly
        /// (no Z negation, since <c>rules_space</c> maps <c>thrust_z &gt; 0</c> to server forward <c>-Z</c>).
        /// </summary>
        public void SetMoveInput3D(float right, float up, float forward)
        {
            if (_handle != IntPtr.Zero)
            {
                NativeBindings.popgun_client_set_move_override_3d(_handle, right, up, forward);
            }
        }

        public void ClearMoveInput()
        {
            if (_handle != IntPtr.Zero)
            {
                NativeBindings.popgun_client_clear_move_override(_handle);
            }
        }

        public void SetAimInput(float x, float y)
        {
            if (_handle != IntPtr.Zero)
            {
                NativeBindings.popgun_client_set_aim_override(_handle, x, y);
            }
        }

        public void ClearAimInput()
        {
            if (_handle != IntPtr.Zero)
            {
                NativeBindings.popgun_client_clear_aim_override(_handle);
            }
        }

        public void SetFireInput(bool pressed)
        {
            if (_handle != IntPtr.Zero)
            {
                NativeBindings.popgun_client_set_fire_input(_handle, pressed ? (byte)1 : (byte)0);
            }
        }

        public void SetBoostInput(bool pressed)
        {
            if (_handle != IntPtr.Zero)
            {
                NativeBindings.popgun_client_set_boost_input(_handle, pressed ? (byte)1 : (byte)0);
            }
        }

        public void SetDriftInput(bool pressed)
        {
            if (_handle != IntPtr.Zero)
            {
                NativeBindings.popgun_client_set_drift_input(_handle, pressed ? (byte)1 : (byte)0);
            }
        }

        public void SetMissileInput(bool pressed)
        {
            if (_handle != IntPtr.Zero)
            {
                NativeBindings.popgun_client_set_missile_input(_handle, pressed ? (byte)1 : (byte)0);
            }
        }

        public void ConfigureBots(uint count, byte difficulty = 1)
        {
            if (_handle != IntPtr.Zero)
            {
                NativeBindings.popgun_client_configure_bots(_handle, count, difficulty);
            }
        }

        public bool TryGetLocalPlayerEntity(out PopgunEntity entity)
        {
            for (int i = 0; i < _entityCount; i++)
            {
                if (_entityBuffer[i].IsLocalPlayer)
                {
                    entity = _entityBuffer[i];
                    return true;
                }
            }

            entity = default;
            return false;
        }

        /// <summary>
        /// Verifies downloaded map bytes against the server-announced size and SHA-256.
        /// Returns 0 on success, 1 when no map file was announced, 2 on size mismatch,
        /// 3 on SHA-256 mismatch, 4 on invalid args.
        /// </summary>
        public byte VerifyMapFile(byte[] bytes)
        {
            if (_handle == IntPtr.Zero || bytes == null)
            {
                return 4;
            }

            return NativeBindings.popgun_client_verify_map_file(_handle, bytes, (uint)bytes.Length);
        }

        /// <summary>
        /// Parses, validates, and stores downloaded map bytes on the native client.
        /// Returns 0 on success, 1 on parse/validate error, 2 on hash mismatch, 4 on invalid args.
        /// </summary>
        public byte SetMapBytes(byte[] bytes)
        {
            if (_handle == IntPtr.Zero || bytes == null)
            {
                return 4;
            }

            return NativeBindings.popgun_client_set_map_bytes(_handle, bytes, (uint)bytes.Length);
        }

        /// <summary>
        /// Reads the space obstacle layout from the client's loaded map (empty when no map is loaded).
        /// </summary>
        public PopgunObstacle[] GetSpaceObstacles()
        {
            if (_handle == IntPtr.Zero)
            {
                return Array.Empty<PopgunObstacle>();
            }

            uint total = NativeBindings.popgun_space_obstacles(_handle, null, 0);
            if (total == 0 || total == uint.MaxValue)
            {
                return Array.Empty<PopgunObstacle>();
            }

            var obstacles = new PopgunObstacle[total];
            uint written = NativeBindings.popgun_space_obstacles(_handle, obstacles, total);
            if (written == uint.MaxValue)
            {
                return Array.Empty<PopgunObstacle>();
            }

            if (written < total)
            {
                Array.Resize(ref obstacles, (int)written);
            }

            return obstacles;
        }

        public byte GetConfigF64(string key, out double value)
        {
            value = 0.0;
            if (_handle == IntPtr.Zero || string.IsNullOrEmpty(key))
            {
                return 4;
            }

            return NativeBindings.popgun_client_get_config_f64(_handle, key, out value);
        }

        public bool TryGetConfigF64(string key, out double value)
        {
            return GetConfigF64(key, out value) == 0;
        }

        public byte TryGetSpaceAmmo(out byte missiles, out byte torpedoes)
        {
            missiles = 0;
            torpedoes = 0;
            if (_handle == IntPtr.Zero)
            {
                return 2;
            }

            return NativeBindings.popgun_client_get_space_ammo(_handle, out missiles, out torpedoes);
        }

        public byte TryGetCarrierPose(byte team, float[] outOriginXyz, out float outYawRad)
        {
            outYawRad = 0f;
            if (outOriginXyz == null || outOriginXyz.Length < 3)
            {
                return 0;
            }

            if (_handle == IntPtr.Zero)
            {
                return NativeBindings.SpaceNoMap;
            }

            return NativeBindings.popgun_space_carrier_pose(_handle, team, outOriginXyz, out outYawRad);
        }

        public byte TryGetCarrierRoll(byte team, out float outRollRad)
        {
            outRollRad = 0f;
            if (_handle == IntPtr.Zero)
            {
                return NativeBindings.SpaceNoMap;
            }

            return NativeBindings.popgun_space_carrier_roll(_handle, team, out outRollRad);
        }

        public byte IsInResupplyZone(byte team, float x, float y, float z)
        {
            if (_handle == IntPtr.Zero)
            {
                return NativeBindings.SpaceNoMap;
            }

            return NativeBindings.popgun_space_is_in_resupply_zone(_handle, team, x, y, z);
        }

        public byte TryGetArenaRadius(out float outM)
        {
            outM = 0f;
            if (_handle == IntPtr.Zero)
            {
                return NativeBindings.SpaceNoMap;
            }

            return NativeBindings.popgun_space_arena_radius(_handle, out outM);
        }

        private void RefreshSnapshots()
        {
            uint total = NativeBindings.popgun_client_get_entities(_handle, _entityBuffer, (uint)_entityBuffer.Length);
            if (total > _entityBuffer.Length)
            {
                _entityBuffer = new PopgunEntity[Math.Max((int)total, _entityBuffer.Length * 2)];
                total = NativeBindings.popgun_client_get_entities(_handle, _entityBuffer, (uint)_entityBuffer.Length);
            }

            _entityCount = (int)Math.Min(total, (uint)_entityBuffer.Length);
            NativeBindings.popgun_client_get_net_stats(_handle, out _netStats);
        }

        private string ReadNativeString(Func<IntPtr, byte[], uint, uint> getter)
        {
            if (_handle == IntPtr.Zero)
            {
                return string.Empty;
            }

            uint len = getter(_handle, _textBuffer, (uint)_textBuffer.Length);
            if (len == 0)
            {
                return string.Empty;
            }

            int clamped = (int)Math.Min(len, (uint)_textBuffer.Length);
            return Encoding.UTF8.GetString(_textBuffer, 0, clamped);
        }

        /// <summary>
        /// Idempotent native teardown safe to invoke from both <see cref="OnApplicationQuit"/> and <see cref="OnDestroy"/>.
        /// </summary>
        public void DisposeNative()
        {
            IntPtr h = _handle;
            if (h == IntPtr.Zero)
            {
                return;
            }

            _handle = IntPtr.Zero;
            _entityCount = 0;
            NativeBindings.popgun_client_destroy(h);
        }
    }
}
