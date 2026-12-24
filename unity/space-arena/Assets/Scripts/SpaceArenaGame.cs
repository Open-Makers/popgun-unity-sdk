using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using Popgun.Sdk;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Popgun.SpaceArena
{
    /// <summary>
    /// Authoritative Space Arena controller for Unity 6 (URP).
    /// Drives 3D .glb ship visuals, 6DoF Virtual Joystick flight, BFM dogfighting twin-lasers,
    /// spark/explosion VFX, Overdrive/Repair/OOB arena triggers, Chase + Cockpit cameras,
    /// CC0 music/SFX mixing, and optional /matchmake server discovery.
    /// </summary>
    public sealed class SpaceArenaGame : MonoBehaviour
    {
        public static readonly string[] PlayerShipKeys =
        {
            "viper_mk2",
            "ships/craft_speederA",
            "cobalt_phantom",
            "ships/craft_miner",
        };

        public static readonly string[] PlayerShipLabels =
        {
            "Viper Mk III (Fighter)",
            "Nova (Interceptor)",
            "Wraith (Stealth)",
            "Bastion (Gunship)",
        };

        public static readonly string[] BotShipKeys =
        {
            "crimson_raider",
            "ships/craft_speederA",
            "ships/craft_speederB",
            "ships/craft_speederC",
            "ships/craft_speederD",
            "ships/craft_racer",
            "ships/craft_miner",
        };

        public const float VJoyDeadzone = 14f;
        public const float VJoyMaxRadius = 155f;
        public const float LaserSpeed = 650f;
        public const float LaserLifetime = 1.15f;
        public const float BaseFireCooldown = 0.16f;
        public const float PlayerLaserDamage = 20f;
        public const float PlayerMaxShield = 100f;
        public const float PlayerMaxHp = 100f;
        public const float EnemyMaxShield = 100f;
        public const float EnemyMaxHp = 100f;
        public const float ShieldRegenDelay = 2.0f;
        public const float ShieldRegenRate = 28.0f;
        public const float RollSpeedDegPerSec = 225f;
        public const float MaxTurnBankDeg = 45.0f;
        public const float RespawnDelay = 3.5f;

        // FreeSpace 2 aspect-seeking homing missile constants (1:1 with missile_system.gd)
        public const float MissileLockConeDeg = 20.0f;
        public const float MissileKeepConeDeg = 23.0f;
        public const float MissileLockRange = 400.0f;
        public const float MissileMinLockDist = 4.0f;
        public const float MissileLockTime = 1.4f;
        public const float MissileLockDecayRate = 1.8f;
        public const float MissileCooldown = 1.5f;
        public const int MissileMaxAmmo = 24;
        public const float MissileReloadSecs = 2.5f;
        public const float MissileSpeed = 220.0f;
        public const float MissileTurnRateRad = 2.8f;
        public const float MissileTtl = 6.0f;
        public const float MissileDamage = 80.0f;
        public const float MissileHitRadius = 3.8f;
        public const float ApproxAoiRadius = 28.0f;

        public struct EnemyContact
        {
            public ulong Id;
            public uint Owner;
            public Vector3 Position;
            public Vector3 Velocity;
            public float Shield;
            public float MaxShield;
            public float Hp;
            public float MaxHp;
            public bool IsBot;
            public bool IsPrimary;
            public bool IsLocked;
        }

        private sealed class ShipVisual
        {
            public ulong Id;
            public uint Owner;
            public bool IsLocalPlayer;
            public bool IsLocalBot;
            public string ModelKey;
            public GameObject Root;
            public Transform HullPivot;
            public Transform LeftPlume;
            public Transform RightPlume;
            public TrailRenderer LeftTrail;
            public TrailRenderer RightTrail;
            public GameObject HpBarRoot;
            public Transform ShieldFillPivot;
            public Material ShieldFillMat;
            public Transform HpFillPivot;
            public Material HpFillMat;
            public Renderer[] HullRenderers;
            public Vector3 CurrentPos;
            public Vector3 TargetPos;
            public Vector3 Velocity;
            public float TimeSinceSnap;
            public float Shield = EnemyMaxShield;
            public float Hp = EnemyMaxHp;
            public float ShieldRegenTimer;
            public bool HasServerBaseline;
            public float LastServerShield;
            public float LastServerHull;
            public float PendingClientDamage;
            public bool ClientAlive = true;
            public float RespawnTimer;
            public float FireCooldown;
            public int BurstShotsRemaining;
            public float BurstCooldown;
            public float HitFlashTimer;
            public bool Initialized;
        }

        private sealed class LaserBolt
        {
            public GameObject Go;
            public Transform Core;
            public Transform Sheath;
            public Vector3 Velocity;
            public float Speed;
            public float DistanceTravelled;
            public float MaxBeamLength;
            public float RemainingLife;
            public float Damage;
            public bool FromPlayer;
            public ulong ShooterId;
        }

        private sealed class ParticlePiece
        {
            public Transform Tf;
            public Vector3 Velocity;
            public float Age;
            public float Lifetime;
            public float InitialScale;
            public bool Expand;
        }

        private sealed class ActiveMissile
        {
            public GameObject Go;
            public Vector3 Velocity;
            public float Speed;
            public ulong TargetId;
            public float Ttl;
            public ulong OwnerId;
        }

        [Serializable]
        private struct MatchmakerResponse
        {
            public string endpoint;
            public string addr;
            public string address;
        }

        private readonly Dictionary<ulong, ShipVisual> _ships = new Dictionary<ulong, ShipVisual>();
        private readonly HashSet<ulong> _seenIds = new HashSet<ulong>();
        private readonly List<ulong> _staleIds = new List<ulong>();
        private readonly List<LaserBolt> _lasers = new List<LaserBolt>();
        private readonly List<ActiveMissile> _missiles = new List<ActiveMissile>();
        private readonly List<ParticlePiece> _particles = new List<ParticlePiece>();
        private readonly List<EnemyContact> _enemyContacts = new List<EnemyContact>();
        private readonly List<string> _telemetryEvents = new List<string>(48);

        private PopgunClient _client;
        private SpaceArenaEnvironment _environment;
        private SpaceArenaAudio _audio;
        private SpaceArenaHud _hud;
        private Camera _camera;
        private Transform _fxRoot;
        private Mesh _sharedCubeMesh;
        private Mesh _sharedCylinderMesh;
        private Mesh _sharedSphereMesh;
        private Mesh _sharedConeMesh;

        private bool _cockpitCamera;
        private Vector2 _vjoy;
        private float _mouseSensitivity = 1.0f;
        private Quaternion _shipRotation = Quaternion.identity;
        private float _lastValidShipYaw;
        private float _visualRoll;
        private float _turnYawRate;
        private float _turnPitchRate;
        private float _turnBankDeg;
        private float _lastStrafeX;
        private float _cruiseThrottle;
        private float _fullStopTimer;

        private int _missileAmmo = MissileMaxAmmo;
        private float _missileCooldownTimer;
        private float _missileReloadTimer;
        private float _missileDeniedCooldown;
        private ulong _missileLockTargetId;
        private float _missileLockProgress;
        private bool _missileIsLocked;
        private float _missileBeepTimer;
        private int _missileWingSide = -1;

        private bool _showServerGhost;
        private bool _showAoiRing;
        private float _renderLerpDeltaMeters;
        private GameObject _serverGhostObj;
        private Material _serverGhostMat;
        private GameObject _aoiRingObj;
        private Material _aoiRingMat;
        private bool _wasConnected;
        private string _lastLoggedServerStatus = string.Empty;
        private ulong _lastLoggedWelcomeId;

        private Vector3 _localCurrPos;
        private Vector3 _localPrevPos;
        private Vector3 _localPrevVel;
        private Vector3 _localVel;
        private Vector3 _localSmoothedVel;
        private bool _hasLocalPos;
        private bool _wasServerAlive = true;

        private int _playerShipChoice;
        private int _botDifficulty = 1;
        private ulong _lockedTargetId;
        private bool _matchSpeed;

        private float _playerShield = PlayerMaxShield;
        private float _playerHp = PlayerMaxHp;
        private bool _playerDead;
        private float _playerRespawnTimer;
        private float _playerHitIframe;
        private float _shieldRegenDelay;
        private bool _hasServerBaseline;
        private float _lastServerShield;
        private float _lastServerHull;
        private float _pendingLocalDamage;
        private float _fireCooldown;
        private float _weaponFlashTimer;
        private float _hitMarkerTimer;
        private float _shieldFlash;
        private float _damageFlash;
        private float _camShake;
        private float _overdriveTimer;
        private float _bannerTimer;
        private string _bannerText = string.Empty;
        private bool _bannerIsRepair;
        private float _oobWarningSeconds;
        private bool _isOutOfBounds;
        private int _kills;
        private int _deaths;

        private Material _plumePlayerMat;
        private Material _plumeBotMat;
        private Material _plumeRemoteMat;
        private Material _laserPlayerMat;
        private Material _laserOverdriveMat;
        private Material _laserBotMat;
        private Material _laserSheathPlayerMat;
        private Material _laserSheathOverdriveMat;
        private Material _laserSheathBotMat;
        private Material _sparkCyanMat;
        private Material _sparkEmeraldMat;
        private Material _sparkGoldMat;
        private Material _sparkCrimsonMat;
        private Material _explosionFireMat;
        private Material _explosionCoreMat;
        private Material _missileBodyMat;
        private Material _missilePlumeMat;
        private Material _hpBackMat;
        private Shader _unlitShader;

        public PopgunClient Client => _client;
        public SpaceArenaEnvironment Environment => _environment;
        public SpaceArenaAudio Audio => _audio;
        public Camera MainCamera => _camera;
        public bool IsCockpitCamera => _cockpitCamera;
        public string CameraModeLabel => _cockpitCamera ? "Cockpit" : "Chase";
        public Vector2 VJoy => _vjoy;
        public float LocalSpeed { get; private set; }
        public float LocalShield => _playerShield;
        public float LocalHull => _playerHp;
        public float CruiseThrottle => _cruiseThrottle;
        public float EffectiveThrottle { get; private set; }
        public bool IsBoosting { get; private set; }
        public bool IsPlayerDead => _playerDead;
        public float PlayerRespawnTimer => _playerRespawnTimer;
        public float OverdriveTimer => _overdriveTimer;
        public float BannerTimer => _bannerTimer;
        public string BannerText => _bannerText;
        public bool BannerIsRepair => _bannerIsRepair;
        public float OobWarningSeconds => _oobWarningSeconds;
        public bool IsOutOfBounds => _isOutOfBounds;
        public float HitMarkerTimer => _hitMarkerTimer;
        public float ShieldFlash => _shieldFlash;
        public float DamageFlash => _damageFlash;
        public float WeaponFlashTimer => _weaponFlashTimer;
        public float FireCooldownRemaining => _fireCooldown;
        public int Kills => _kills;
        public int Deaths => _deaths;
        public ulong LockedTargetId => _lockedTargetId;
        public bool IsMatchingSpeed => _matchSpeed && _lockedTargetId != 0;
        public Quaternion HeadingRotation => _shipRotation;
        public Vector3 OwnForward => _shipRotation * Vector3.forward;
        public Vector3 OwnUp => _shipRotation * Vector3.up;
        public Quaternion OwnRotation => _shipRotation * Quaternion.AngleAxis(_visualRoll + _turnBankDeg, Vector3.forward);
        public float ShipPitch => -Mathf.Asin(Mathf.Clamp(OwnForward.y, -1f, 1f)) * Mathf.Rad2Deg;
        public float ShipYaw
        {
            get
            {
                Vector3 fwd = OwnForward;
                if (fwd.x * fwd.x + fwd.z * fwd.z > 0.0004f)
                {
                    return Mathf.Atan2(fwd.x, fwd.z) * Mathf.Rad2Deg;
                }
                return _lastValidShipYaw;
            }
        }
        public float ShipRoll
        {
            get
            {
                Quaternion hull = OwnRotation;
                Vector3 fwd = hull * Vector3.forward;
                if (Mathf.Abs(fwd.y) > 0.98f)
                {
                    return Mathf.DeltaAngle(0f, _visualRoll + _turnBankDeg);
                }
                Vector3 right = hull * Vector3.right;
                Vector3 up = hull * Vector3.up;
                return Mathf.Atan2(Vector3.Dot(Vector3.up, right), Vector3.Dot(Vector3.up, up)) * Mathf.Rad2Deg;
            }
        }
        public float PlayerEffectiveBoltSpeed => LaserSpeed + Mathf.Clamp(Vector3.Dot(OwnForward, _localSmoothedVel), 0f, 250f);
        public Vector3 OwnPosition => _localCurrPos;
        public bool HasOwnShip => _hasLocalPos;
        public int PlayerShipChoice => _playerShipChoice;
        public int BotDifficulty => _botDifficulty;
        public string MatchmakerStatus { get; private set; } = string.Empty;
        public IReadOnlyList<EnemyContact> ActiveEnemies => _enemyContacts;

        public int MissileAmmo => _missileAmmo;
        public float MissileCooldownRemaining => _missileCooldownTimer;
        public float MissileReloadRemaining => _missileReloadTimer;
        public ulong MissileLockTargetId => _missileLockTargetId;
        public float MissileLockProgress => _missileLockProgress;
        public bool IsMissileLocked => _missileIsLocked;
        public int ActiveMissileCount => _missiles.Count;

        public bool ShowServerGhost
        {
            get => _showServerGhost;
            set
            {
                _showServerGhost = value;
                if (_serverGhostObj != null && !value)
                {
                    _serverGhostObj.SetActive(false);
                }
            }
        }

        public bool ShowAoiRing
        {
            get => _showAoiRing;
            set
            {
                _showAoiRing = value;
                if (_aoiRingObj != null && !value)
                {
                    _aoiRingObj.SetActive(false);
                }
            }
        }

        public float RenderLerpDeltaMeters => _renderLerpDeltaMeters;
        public IReadOnlyList<string> TelemetryEvents => _telemetryEvents;

        public float MouseSensitivity
        {
            get => _mouseSensitivity;
            set => _mouseSensitivity = Mathf.Clamp(value, 0.25f, 2.5f);
        }

        public bool TryGetShipPosition(ulong id, out Vector3 pos)
        {
            if (_ships.TryGetValue(id, out ShipVisual vis) && vis.ClientAlive)
            {
                pos = vis.CurrentPos;
                return true;
            }

            pos = Vector3.zero;
            return false;
        }

        public static Vector3 ClosestPointOnSegment(Vector3 p, Vector3 a, Vector3 b)
        {
            Vector3 ab = b - a;
            float lenSq = ab.sqrMagnitude;
            if (lenSq < 0.000001f)
            {
                return a;
            }

            float t = Mathf.Clamp01(Vector3.Dot(p - a, ab) / lenSq);
            return a + ab * t;
        }

        public static Vector2 ComputeVJoyTurnInput(
            Vector2 vjoy,
            float deadzone = VJoyDeadzone,
            float maxRadius = VJoyMaxRadius)
        {
            float mag = vjoy.magnitude;
            if (mag <= deadzone || maxRadius <= deadzone)
            {
                return Vector2.zero;
            }

            float norm = Mathf.Clamp01((mag - deadzone) / (maxRadius - deadzone));
            float curved = norm * (0.35f + 0.65f * norm);
            return (vjoy / mag) * curved;
        }

        public const float SimMaxCruiseSpeed = 250f;

        public static float StepShipRoll(float currentRoll, float rollInput, float yawTurnX, float dt)
        {
            if (Mathf.Abs(rollInput) > 0.01f)
            {
                return currentRoll + rollInput * RollSpeedDegPerSec * dt;
            }

            float nearest360 = Mathf.Round(currentRoll / 360f) * 360f;
            float next = Mathf.Lerp(currentRoll, nearest360, 1f - Mathf.Exp(-6.5f * dt));
            return Mathf.Abs(next - nearest360) < 0.05f ? nearest360 : next;
        }

        public static float StepAirplaneTurnBank(float currentBankDeg, float turnInputX, float dt)
        {
            float targetBank = -Mathf.Clamp(turnInputX, -1f, 1f) * MaxTurnBankDeg;
            float next = Mathf.Lerp(currentBankDeg, targetBank, 1f - Mathf.Exp(-7.5f * dt));
            return (Mathf.Abs(targetBank) < 0.01f && Mathf.Abs(next) < 0.05f) ? 0f : next;
        }

        public static Quaternion StepFlightRotation(
            Quaternion currentRot,
            float yawRateDegPerSec,
            float pitchRateDegPerSec,
            float rollRateDegPerSec,
            float dt)
        {
            Quaternion localDelta =
                Quaternion.AngleAxis(yawRateDegPerSec * dt, Vector3.up)
                * Quaternion.AngleAxis(pitchRateDegPerSec * dt, Vector3.right)
                * Quaternion.AngleAxis(rollRateDegPerSec * dt, Vector3.forward);
            return Quaternion.Normalize(currentRot * localDelta);
        }

        public static Vector3 ComputeAirplaneArcMove(
            Quaternion headingRot,
            float baseForwardCmd,
            float strafeX,
            float strafeY,
            float turnBankDeg,
            bool suppressAutoThrust,
            out float effectiveThrottle)
        {
            return ComputeAirplaneArcMove(
                headingRot,
                baseForwardCmd,
                strafeX,
                strafeY,
                turnBankDeg,
                0f,
                suppressAutoThrust,
                out effectiveThrottle);
        }

        public static Vector3 ComputeAirplaneArcMove(
            Quaternion headingRot,
            float baseForwardCmd,
            float strafeX,
            float strafeY,
            float turnBankDeg,
            float pitchRateDegPerSec,
            bool suppressAutoThrust,
            out float effectiveThrottle)
        {
            effectiveThrottle = baseForwardCmd;
            float bankNorm = Mathf.Clamp01((Mathf.Abs(turnBankDeg) - 2.5f) / 26f);
            float pitchNorm = Mathf.Clamp01((Mathf.Abs(pitchRateDegPerSec) - 6.0f) / 72f);
            float maneuverNorm = Mathf.Max(bankNorm, pitchNorm);
            if (!suppressAutoThrust && maneuverNorm > 0f)
            {
                effectiveThrottle = Mathf.Max(effectiveThrottle, maneuverNorm * 0.62f);
            }

            float bankCarve = -Mathf.Sin(turnBankDeg * Mathf.Deg2Rad) * Mathf.Max(effectiveThrottle, 0f) * 0.24f;
            Vector3 localInput = new Vector3(strafeX + bankCarve, strafeY, effectiveThrottle);
            return headingRot * Vector3.ClampMagnitude(localInput, 1f);
        }

        public static ulong PickSeekerCandidate(
            Vector3 ownPos,
            Vector3 ownFwd,
            ulong currentLockTargetId,
            IReadOnlyList<EnemyContact> candidates)
        {
            if (candidates == null || candidates.Count == 0)
            {
                return 0UL;
            }

            Vector3 fwd = ownFwd.sqrMagnitude > 0.0001f ? ownFwd.normalized : Vector3.forward;
            float minCos = Mathf.Cos(MissileLockConeDeg * Mathf.Deg2Rad);
            float keepCos = Mathf.Cos(MissileKeepConeDeg * Mathf.Deg2Rad);
            ulong bestId = 0UL;
            float bestScore = -1f;

            for (int i = 0; i < candidates.Count; i++)
            {
                EnemyContact c = candidates[i];
                if (c.Id == 0UL || c.Hp <= 0f)
                {
                    continue;
                }

                Vector3 toEnemy = c.Position - ownPos;
                float dist = toEnemy.magnitude;
                if (dist < MissileMinLockDist || dist > MissileLockRange)
                {
                    continue;
                }

                float dot = Vector3.Dot(fwd, toEnemy / dist);
                float threshold = c.Id == currentLockTargetId ? keepCos : minCos;
                if (dot < threshold)
                {
                    continue;
                }

                float score = dot + (c.Id == currentLockTargetId ? 0.06f : 0f);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestId = c.Id;
                }
            }

            return bestId;
        }

        public static void StepMissileLock(
            ulong candidateId,
            bool canLock,
            float dt,
            ref ulong lockTargetId,
            ref float lockProgress,
            ref bool isLocked,
            out bool justAcquired)
        {
            justAcquired = false;
            if (!canLock || candidateId == 0UL)
            {
                isLocked = false;
                if (lockProgress > 0f)
                {
                    lockProgress = Mathf.Max(0f, lockProgress - dt * MissileLockDecayRate);
                    if (lockProgress <= 0f)
                    {
                        lockTargetId = 0UL;
                    }
                }
                else
                {
                    lockTargetId = 0UL;
                }
                return;
            }

            if (candidateId != lockTargetId)
            {
                lockTargetId = candidateId;
                lockProgress = 0f;
                isLocked = false;
            }

            bool wasLocked = isLocked;
            lockProgress = Mathf.Min(1.0f, lockProgress + dt / MissileLockTime);
            if (lockProgress >= 1.0f)
            {
                isLocked = true;
                if (!wasLocked)
                {
                    justAcquired = true;
                }
            }
        }

        public static float ComputeMissileLaunchSpeed(float forwardShipSpeed)
        {
            return Mathf.Max(MissileSpeed, Mathf.Max(0f, forwardShipSpeed) + 65f);
        }

        public static Vector3 StepHomingDirection(
            Vector3 currentDir,
            Vector3 toTarget,
            float turnRateRad,
            float dt)
        {
            Vector3 cur = currentDir.sqrMagnitude > 0.0001f ? currentDir.normalized : Vector3.forward;
            if (toTarget.sqrMagnitude <= 0.0001f || turnRateRad <= 0f || dt <= 0f)
            {
                return cur;
            }

            Vector3 desired = toTarget.normalized;
            Vector3 next = Vector3.RotateTowards(cur, desired, turnRateRad * dt, 0f);
            return next.sqrMagnitude > 0.0001f ? next.normalized : desired;
        }

        public static float ComputeUncreditedServerDamage(
            float prevServerShield,
            float currServerShield,
            float prevServerHull,
            float currServerHull,
            float clientShield,
            float clientHull,
            ref float pendingLocalDamage)
        {
            float rawDrop = Mathf.Max(0f, prevServerShield - currServerShield)
                + Mathf.Max(0f, prevServerHull - currServerHull);
            if (rawDrop <= 0.05f)
            {
                return 0f;
            }

            float credited = Mathf.Min(pendingLocalDamage, rawDrop);
            pendingLocalDamage = Mathf.Max(0f, pendingLocalDamage - credited);
            float afterCredit = rawDrop - credited;
            if (afterCredit <= 0.05f)
            {
                return 0f;
            }

            float clientExcess = Mathf.Max(0f, clientShield - currServerShield)
                + Mathf.Max(0f, clientHull - currServerHull);
            float netDrop = Mathf.Min(afterCredit, clientExcess);
            return netDrop > 0.05f ? netDrop : 0f;
        }

        public static void ApplyShieldHullDamage(
            float incomingDamage,
            ref float shield,
            ref float hull,
            out bool shieldAbsorbed,
            out bool shieldBroken)
        {
            shieldAbsorbed = false;
            shieldBroken = false;
            if (incomingDamage <= 0f)
            {
                return;
            }

            float remaining = incomingDamage;
            if (shield > 0f)
            {
                shieldAbsorbed = true;
                if (shield >= remaining)
                {
                    shield -= remaining;
                    remaining = 0f;
                    if (shield <= 0.001f)
                    {
                        shield = 0f;
                        shieldBroken = true;
                    }
                }
                else
                {
                    remaining -= shield;
                    shield = 0f;
                    shieldBroken = true;
                }
            }

            if (remaining > 0f)
            {
                hull = Mathf.Max(0f, hull - remaining);
            }
        }

        public static float ComputeMatchSpeedThrottle(float targetSpeed, float ownForwardSpeed)
        {
            float baseThrottle = Mathf.Clamp(targetSpeed / SimMaxCruiseSpeed, 0f, 1f);
            float correction = (targetSpeed - ownForwardSpeed) / 55f;
            return Mathf.Clamp(baseThrottle + correction, -0.4f, 1.0f);
        }

        public static ulong PickReticleTarget(Vector3 camPos, Vector3 camFwd, IReadOnlyList<EnemyContact> contacts)
        {
            if (contacts == null || contacts.Count == 0)
            {
                return 0UL;
            }

            Vector3 fwd = camFwd.sqrMagnitude > 0.0001f ? camFwd.normalized : Vector3.forward;
            ulong bestConeId = 0UL;
            float bestConeScore = float.NegativeInfinity;
            ulong nearestId = 0UL;
            float nearestDistSq = float.PositiveInfinity;

            for (int i = 0; i < contacts.Count; i++)
            {
                EnemyContact c = contacts[i];
                Vector3 to = c.Position - camPos;
                float distSq = to.sqrMagnitude;
                if (distSq < nearestDistSq)
                {
                    nearestDistSq = distSq;
                    nearestId = c.Id;
                }

                if (distSq > 0.01f)
                {
                    float dist = Mathf.Sqrt(distSq);
                    float align = Vector3.Dot(fwd, to / dist);
                    if (align > 0.15f)
                    {
                        float score = align * 1000f - dist * 0.18f;
                        if (score > bestConeScore)
                        {
                            bestConeScore = score;
                            bestConeId = c.Id;
                        }
                    }
                }
            }

            return bestConeId != 0UL ? bestConeId : nearestId;
        }

        public static bool TryParseLaunchServerAddress(string[] args, string absoluteUrl, out string serverAddress)
        {
            if (TryExtractUrlTarget(absoluteUrl, out serverAddress))
            {
                return true;
            }

            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    string arg = args[i];
                    if (string.IsNullOrWhiteSpace(arg))
                    {
                        continue;
                    }

                    if (string.Equals(arg, "--server", StringComparison.Ordinal) && i + 1 < args.Length)
                    {
                        string next = args[i + 1]?.Trim();
                        if (!string.IsNullOrEmpty(next))
                        {
                            serverAddress = next;
                            return true;
                        }
                    }
                    else if (arg.StartsWith("--server=", StringComparison.Ordinal))
                    {
                        string val = arg.Substring("--server=".Length).Trim();
                        if (!string.IsNullOrEmpty(val))
                        {
                            serverAddress = val;
                            return true;
                        }
                    }
                    else if (TryExtractUrlTarget(arg, out serverAddress))
                    {
                        return true;
                    }
                }
            }

            serverAddress = null;
            return false;
        }

        private static bool TryExtractUrlTarget(string rawUrl, out string target)
        {
            target = null;
            if (string.IsNullOrWhiteSpace(rawUrl))
            {
                return false;
            }

            string trimmed = rawUrl.Trim();
            string rest = null;
            if (trimmed.StartsWith("popgun-unity://", StringComparison.OrdinalIgnoreCase))
            {
                rest = trimmed.Substring("popgun-unity://".Length);
            }
            else if (trimmed.StartsWith("popgun://", StringComparison.OrdinalIgnoreCase))
            {
                rest = trimmed.Substring("popgun://".Length);
            }

            if (string.IsNullOrWhiteSpace(rest))
            {
                return false;
            }

            int slashIdx = rest.IndexOf('/');
            if (slashIdx >= 0)
            {
                rest = rest.Substring(0, slashIdx);
            }
            int queryIdx = rest.IndexOf('?');
            if (queryIdx >= 0)
            {
                rest = rest.Substring(0, queryIdx);
            }

            rest = rest.Trim();
            if (string.IsNullOrEmpty(rest))
            {
                return false;
            }

            target = rest;
            return true;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            if (FindAnyObjectByType<SpaceArenaGame>() != null)
            {
                return;
            }

            GameObject root = GameObject.Find("SpaceArenaRoot") ?? new GameObject("SpaceArenaRoot");
            root.AddComponent<SpaceArenaGame>();
        }

        private void Awake()
        {
            Application.targetFrameRate = 120;
            _playerShipChoice = Mathf.Clamp(PlayerPrefs.GetInt("SpaceArena.ShipChoice", 0), 0, PlayerShipKeys.Length - 1);
            _mouseSensitivity = Mathf.Clamp(PlayerPrefs.GetFloat("SpaceArena.MouseSens", 1.0f), 0.25f, 2.5f);

            _client = GetComponent<PopgunClient>() ?? gameObject.AddComponent<PopgunClient>();
            _environment = GetComponent<SpaceArenaEnvironment>() ?? gameObject.AddComponent<SpaceArenaEnvironment>();
            _audio = GetComponent<SpaceArenaAudio>() ?? gameObject.AddComponent<SpaceArenaAudio>();
            _hud = GetComponent<SpaceArenaHud>() ?? gameObject.AddComponent<SpaceArenaHud>();

            GameObject fxObj = new GameObject("ArenaCombatFX");
            fxObj.transform.SetParent(transform, false);
            _fxRoot = fxObj.transform;

            EnsureSharedCubeMesh();
            CreateMaterials();
            BuildDebugVisualizers();
            EnsureCamera();
            _environment.BuildArena();
            _hud.Initialize(this);
            LogTelemetryEvent("Telemetry HUD ready (press F3 or ~)");

            Application.deepLinkActivated += OnDeepLinkActivated;
            if (TryParseLaunchServerAddress(System.Environment.GetCommandLineArgs(), Application.absoluteURL, out string launchAddr))
            {
                _hud.ConnectFromLaunchUrl(launchAddr);
            }
        }

        private void OnDeepLinkActivated(string url)
        {
            if (TryExtractUrlTarget(url, out string addr) && _hud != null)
            {
                _hud.ConnectFromLaunchUrl(addr);
            }
        }

        private void Update()
        {
            float dt = Mathf.Clamp(Time.deltaTime, 0.0001f, 0.1f);

            if (Input.GetKeyDown(KeyCode.V) && _client.IsConnected && !_hud.IsMenuOpen)
            {
                _cockpitCamera = !_cockpitCamera;
            }

            bool connected = _client.IsConnected;
            if (connected != _wasConnected)
            {
                _wasConnected = connected;
                LogTelemetryEvent(connected ? "Session established" : "Disconnected from server");
                if (!connected)
                {
                    _lastLoggedWelcomeId = 0UL;
                    _renderLerpDeltaMeters = 0f;
                    if (_serverGhostObj != null)
                    {
                        _serverGhostObj.SetActive(false);
                    }
                    if (_aoiRingObj != null)
                    {
                        _aoiRingObj.SetActive(false);
                    }
                }
            }

            string statusNow = _client.StatusText;
            if (!string.Equals(statusNow, _lastLoggedServerStatus, StringComparison.Ordinal))
            {
                _lastLoggedServerStatus = statusNow;
                if (!string.IsNullOrEmpty(statusNow) && statusNow.StartsWith("error", StringComparison.OrdinalIgnoreCase))
                {
                    LogTelemetryEvent($"Net {statusNow}");
                }
            }

            if (connected && _client.TryGetLocalPlayerEntity(out PopgunEntity welcomeEnt) && welcomeEnt.Id != 0UL && welcomeEnt.Id != _lastLoggedWelcomeId)
            {
                _lastLoggedWelcomeId = welcomeEnt.Id;
                LogTelemetryEvent($"Welcome owner=#{welcomeEnt.Owner} entity={welcomeEnt.Id} tick={_client.SnapshotTick}");
            }

            bool inArena = connected && !_hud.IsMenuOpen;
            _audio.SetGameplayMode(connected);
            if (!connected)
            {
                _hasServerBaseline = false;
                _wasServerAlive = true;
            }

            TickTimers(dt);
            SyncShips(dt);
            RebuildEnemyContacts();
            HandleTargetHotkeys(inArena);
            StepPlayerMissileLock(dt, inArena);
            SendFlightInputs(dt, inArena);
            CheckArenaInteractions(dt);
            StepBotFire(dt);
            UpdateLasers(dt);
            UpdateMissiles(dt);
            UpdateParticles(dt);
            UpdateCamera(dt);
        }

        public void SetPlayerShipChoice(int choice)
        {
            int clamped = Mathf.Clamp(choice, 0, PlayerShipKeys.Length - 1);
            if (clamped == _playerShipChoice)
            {
                return;
            }

            _playerShipChoice = clamped;
            PlayerPrefs.SetInt("SpaceArena.ShipChoice", _playerShipChoice);

            foreach (KeyValuePair<ulong, ShipVisual> kv in _ships)
            {
                if (kv.Value.IsLocalPlayer)
                {
                    RebuildShipHull(kv.Value, PlayerShipKeys[_playerShipChoice]);
                    break;
                }
            }
        }

        public void SetBotConfig(uint count, byte difficulty)
        {
            _botDifficulty = Mathf.Clamp(difficulty, 0, 2);
            _client.ConfigureBots(count, (byte)_botDifficulty);
            LogTelemetryEvent($"Bots configured: count={count} diff={_botDifficulty}");
        }

        public bool ConnectToServer(string addr, string playerName, uint botCount, byte botDifficulty)
        {
            _botDifficulty = Mathf.Clamp(botDifficulty, 0, 2);
            ResetCombatSession();
            _client.SetRulesName("space");
            _client.SetPlayerName(playerName);
            _client.ConfigureBots(botCount, (byte)_botDifficulty);
            LogTelemetryEvent($"Connecting to {addr} as '{playerName}'");
            return _client.Connect(addr);
        }

        public bool Reconnect(string addr, string playerName, uint botCount, byte botDifficulty)
        {
            LogTelemetryEvent($"Reconnect requested -> {addr}");
            _client.Disconnect();
            return ConnectToServer(addr, playerName, botCount, botDifficulty);
        }

        public void LogTelemetryEvent(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
            {
                return;
            }

            string stamp = DateTime.Now.ToString("HH:mm:ss");
            _telemetryEvents.Add($"[{stamp}] {message}");
            while (_telemetryEvents.Count > 40)
            {
                _telemetryEvents.RemoveAt(0);
            }
        }

        public void StartQuickMatch(string matchmakerUrl, string playerName, uint botCount, byte botDifficulty)
        {
            StartCoroutine(QuickMatchCoroutine(matchmakerUrl, playerName, botCount, botDifficulty));
        }

        private void ResetCombatSession()
        {
            _playerShield = PlayerMaxShield;
            _playerHp = PlayerMaxHp;
            _playerDead = false;
            _playerRespawnTimer = 0f;
            _shieldRegenDelay = 0f;
            _hasServerBaseline = false;
            _pendingLocalDamage = 0f;
            _shieldFlash = 0f;
            _damageFlash = 0f;
            _overdriveTimer = 0f;
            _bannerTimer = 0f;
            _oobWarningSeconds = 0f;
            _isOutOfBounds = false;
            _cruiseThrottle = 0f;
            _shipRotation = Quaternion.identity;
            _lastValidShipYaw = 0f;
            _visualRoll = 0f;
            _turnYawRate = 0f;
            _turnPitchRate = 0f;
            _turnBankDeg = 0f;
            _lastStrafeX = 0f;
            _vjoy = Vector2.zero;
            _lockedTargetId = 0;
            _matchSpeed = false;
            _kills = 0;
            _deaths = 0;
            _hasLocalPos = false;
            _localVel = Vector3.zero;
            _localPrevVel = Vector3.zero;
            _localSmoothedVel = Vector3.zero;
            _renderLerpDeltaMeters = 0f;
            LocalSpeed = 0f;
            ResetMissileStateOnRespawn();
            ClearActiveMissiles();
            if (_serverGhostObj != null)
            {
                _serverGhostObj.SetActive(false);
            }
            if (_aoiRingObj != null)
            {
                _aoiRingObj.SetActive(false);
            }
        }

        private IEnumerator QuickMatchCoroutine(string baseUrl, string playerName, uint botCount, byte botDifficulty)
        {
            string trimmed = string.IsNullOrWhiteSpace(baseUrl) ? "http://127.0.0.1:8080" : baseUrl.TrimEnd('/');
            string url = trimmed + "/matchmake";
            const string payload = "{\"rules\":\"space\",\"max_players\":64,\"pings\":[{\"region\":\"eu-central\",\"rtt_ms\":25}]}";
            MatchmakerStatus = "requesting server...";

            using (UnityWebRequest req = new UnityWebRequest(url, "POST"))
            {
                req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(payload));
                req.downloadHandler = new DownloadHandlerBuffer();
                req.SetRequestHeader("Content-Type", "application/json");
                req.timeout = 5;
                yield return req.SendWebRequest();

                if (req.result != UnityWebRequest.Result.Success)
                {
                    MatchmakerStatus = $"failed ({req.error})";
                    yield break;
                }

                string body = req.downloadHandler.text;
                MatchmakerResponse parsed = JsonUtility.FromJson<MatchmakerResponse>(body);
                string resolved = !string.IsNullOrWhiteSpace(parsed.endpoint)
                    ? parsed.endpoint
                    : (!string.IsNullOrWhiteSpace(parsed.addr) ? parsed.addr : parsed.address);

                if (string.IsNullOrWhiteSpace(resolved))
                {
                    MatchmakerStatus = "no endpoint in response";
                    yield break;
                }

                MatchmakerStatus = $"matched {resolved}";
                _hud.SetServerAddress(resolved);
                ConnectToServer(resolved, playerName, botCount, botDifficulty);
                _hud.CloseMenu();
            }
        }

        private void EnsureSharedCubeMesh()
        {
            GameObject cubeTemp = GameObject.CreatePrimitive(PrimitiveType.Cube);
            _sharedCubeMesh = cubeTemp.GetComponent<MeshFilter>().sharedMesh;
            DestroyImmediate(cubeTemp);

            GameObject cylTemp = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            _sharedCylinderMesh = cylTemp.GetComponent<MeshFilter>().sharedMesh;
            DestroyImmediate(cylTemp);

            GameObject sphTemp = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            _sharedSphereMesh = sphTemp.GetComponent<MeshFilter>().sharedMesh;
            DestroyImmediate(sphTemp);

            _sharedConeMesh = BuildConeMesh(12, 0.125f, 0.42f);
        }

        private static Mesh BuildConeMesh(int segments, float radius, float length)
        {
            int sideVerts = segments * 3;
            int capVerts = segments + 1;
            Vector3[] verts = new Vector3[sideVerts + capVerts];
            int[] tris = new int[segments * 6];
            Vector3 tip = new Vector3(0f, 0f, length);

            for (int i = 0; i < segments; i++)
            {
                float a0 = (i / (float)segments) * Mathf.PI * 2f;
                float a1 = ((i + 1) / (float)segments) * Mathf.PI * 2f;
                Vector3 b0 = new Vector3(Mathf.Cos(a0) * radius, Mathf.Sin(a0) * radius, 0f);
                Vector3 b1 = new Vector3(Mathf.Cos(a1) * radius, Mathf.Sin(a1) * radius, 0f);

                int sv = i * 3;
                verts[sv] = tip;
                verts[sv + 1] = b0;
                verts[sv + 2] = b1;
                tris[sv] = sv;
                tris[sv + 1] = sv + 1;
                tris[sv + 2] = sv + 2;
            }

            int capCenter = sideVerts;
            verts[capCenter] = Vector3.zero;
            for (int i = 0; i < segments; i++)
            {
                float a = (i / (float)segments) * Mathf.PI * 2f;
                verts[capCenter + 1 + i] = new Vector3(Mathf.Cos(a) * radius, Mathf.Sin(a) * radius, 0f);
            }
            for (int i = 0; i < segments; i++)
            {
                int next = (i + 1) % segments;
                int ti = segments * 3 + i * 3;
                tris[ti] = capCenter;
                tris[ti + 1] = capCenter + 1 + next;
                tris[ti + 2] = capCenter + 1 + i;
            }

            Mesh mesh = new Mesh { name = "MissileNoseCone" };
            mesh.vertices = verts;
            mesh.triangles = tris;
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        private void EnsureCamera()
        {
            _camera = Camera.main;
            if (_camera == null)
            {
                GameObject camGo = new GameObject("Main Camera") { tag = "MainCamera" };
                _camera = camGo.AddComponent<Camera>();
            }

            if (_camera.GetComponent<AudioListener>() == null && FindAnyObjectByType<AudioListener>() == null)
            {
                _camera.gameObject.AddComponent<AudioListener>();
            }

            _camera.clearFlags = CameraClearFlags.Skybox;
            _camera.backgroundColor = new Color(0.010f, 0.015f, 0.032f, 1f);
            _camera.nearClipPlane = 0.25f;
            _camera.farClipPlane = 16000f;
            _camera.fieldOfView = 60f;
            _camera.allowHDR = true;

            UniversalAdditionalCameraData urpCam = _camera.GetComponent<UniversalAdditionalCameraData>();
            if (urpCam == null)
            {
                urpCam = _camera.gameObject.AddComponent<UniversalAdditionalCameraData>();
            }
            urpCam.renderPostProcessing = true;

            _camera.transform.position = new Vector3(0f, 45f, -135f);
            _camera.transform.LookAt(Vector3.zero);
        }

        private void CreateMaterials()
        {
            Material litTemplate = Resources.Load<Material>("Materials/LitTemplate");
            Shader lit = litTemplate != null
                ? litTemplate.shader
                : (Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard"));
            Material unlitTemplate = Resources.Load<Material>("Materials/UnlitTemplate");
            _unlitShader = unlitTemplate != null
                ? unlitTemplate.shader
                : (Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Unlit/Color") ?? lit);

            _plumePlayerMat = MakeAdditiveGlowMat(new Color(0.24f, 0.90f, 1.00f, 0.42f));
            _plumeBotMat = MakeAdditiveGlowMat(new Color(1.00f, 0.46f, 0.18f, 0.38f));
            _plumeRemoteMat = MakeAdditiveGlowMat(new Color(0.32f, 0.78f, 1.00f, 0.38f));

            _laserPlayerMat = MakeHdrMat(lit, new Color(0.52f, 1.00f, 0.92f), 5.8f);
            _laserOverdriveMat = MakeHdrMat(lit, new Color(1.00f, 0.90f, 0.36f), 6.2f);
            _laserBotMat = MakeHdrMat(lit, new Color(1.00f, 0.32f, 0.44f), 5.4f);
            _laserSheathPlayerMat = MakeAdditiveGlowMat(new Color(0.18f, 0.98f, 0.84f, 0.36f));
            _laserSheathOverdriveMat = MakeAdditiveGlowMat(new Color(1.00f, 0.82f, 0.20f, 0.40f));
            _laserSheathBotMat = MakeAdditiveGlowMat(new Color(1.00f, 0.18f, 0.32f, 0.36f));

            _sparkCyanMat = MakeHdrMat(lit, new Color(0.28f, 0.92f, 1.00f), 5.6f);
            _sparkEmeraldMat = MakeHdrMat(lit, new Color(0.32f, 1.00f, 0.88f), 5.2f);
            _sparkGoldMat = MakeHdrMat(lit, new Color(1.00f, 0.82f, 0.28f), 5.5f);
            _sparkCrimsonMat = MakeHdrMat(lit, new Color(1.00f, 0.32f, 0.38f), 5.0f);
            _explosionFireMat = MakeHdrMat(lit, new Color(1.00f, 0.52f, 0.14f), 6.2f);
            _explosionCoreMat = MakeHdrMat(lit, new Color(1.00f, 0.95f, 0.72f), 7.5f);
            _missileBodyMat = MakeHdrMat(lit, new Color(0.88f, 0.95f, 1.00f), 2.4f);
            _missilePlumeMat = MakeAdditiveGlowMat(new Color(1.00f, 0.58f, 0.16f, 0.85f));
            _hpBackMat = MakeFlatUnlitMat(new Color(0.06f, 0.09f, 0.14f, 0.92f));
        }

        private void BuildDebugVisualizers()
        {
            _serverGhostMat = MakeAdditiveGlowMat(new Color(0.20f, 1.00f, 0.95f, 0.34f));
            _serverGhostObj = CreateMeshObject("ServerGhost", transform, _serverGhostMat);
            _serverGhostObj.transform.localScale = new Vector3(1.5f, 0.55f, 2.2f);
            _serverGhostObj.SetActive(false);

            _aoiRingMat = MakeAdditiveGlowMat(new Color(0.25f, 0.85f, 1.00f, 0.48f));
            _aoiRingObj = new GameObject("ApproxAoiRing");
            _aoiRingObj.transform.SetParent(transform, false);
            LineRenderer lr = _aoiRingObj.AddComponent<LineRenderer>();
            lr.useWorldSpace = false;
            lr.loop = true;
            const int ringSegments = 64;
            lr.positionCount = ringSegments;
            lr.startWidth = 0.24f;
            lr.endWidth = 0.24f;
            lr.sharedMaterial = _aoiRingMat;
            lr.shadowCastingMode = ShadowCastingMode.Off;
            lr.receiveShadows = false;
            for (int i = 0; i < ringSegments; i++)
            {
                float angle = (i / (float)ringSegments) * Mathf.PI * 2f;
                lr.SetPosition(i, new Vector3(Mathf.Cos(angle) * ApproxAoiRadius, 0f, Mathf.Sin(angle) * ApproxAoiRadius));
            }
            _aoiRingObj.SetActive(false);
        }

        private static Material MakeAdditiveGlowMat(Color tint)
        {
            Material glTemplate = Resources.Load<Material>("Materials/GlColoredTemplate");
            Shader shader = glTemplate != null
                ? glTemplate.shader
                : (Shader.Find("Hidden/Internal-Colored") ?? Shader.Find("Universal Render Pipeline/Unlit"));
            Material mat = new Material(shader)
            {
                color = tint,
                renderQueue = (int)RenderQueue.Transparent,
            };
            if (mat.HasProperty("_Color"))
            {
                mat.SetColor("_Color", tint);
            }
            if (mat.HasProperty("_BaseColor"))
            {
                mat.SetColor("_BaseColor", tint);
            }
            mat.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
            mat.SetInt("_DstBlend", (int)BlendMode.One);
            mat.SetInt("_Cull", (int)CullMode.Off);
            mat.SetInt("_ZWrite", 0);
            return mat;
        }

        private static Material MakeHdrMat(Shader litShader, Color baseTone, float hdrIntensity)
        {
            Material mat = new Material(litShader);
            if (mat.HasProperty("_BaseColor"))
            {
                mat.SetColor("_BaseColor", baseTone);
            }
            mat.color = baseTone;
            if (mat.HasProperty("_Smoothness"))
            {
                mat.SetFloat("_Smoothness", 0.75f);
            }
            mat.EnableKeyword("_EMISSION");
            if (mat.HasProperty("_EmissionColor"))
            {
                mat.SetColor("_EmissionColor", baseTone * hdrIntensity);
            }
            return mat;
        }

        private Material MakeFlatUnlitMat(Color color)
        {
            Material mat = new Material(_unlitShader) { color = color };
            if (mat.HasProperty("_BaseColor"))
            {
                mat.SetColor("_BaseColor", color);
            }
            return mat;
        }

        private void TickTimers(float dt)
        {
            _fireCooldown = Mathf.Max(0f, _fireCooldown - dt);
            _weaponFlashTimer = Mathf.Max(0f, _weaponFlashTimer - dt);
            _hitMarkerTimer = Mathf.Max(0f, _hitMarkerTimer - dt);
            _shieldFlash = Mathf.Max(0f, _shieldFlash - dt * 2.6f);
            _damageFlash = Mathf.Max(0f, _damageFlash - dt * 2.2f);
            _camShake = Mathf.Max(0f, _camShake - dt * 2.4f);
            _playerHitIframe = Mathf.Max(0f, _playerHitIframe - dt);
            _pendingLocalDamage = Mathf.Max(0f, _pendingLocalDamage - dt * 8f);
            _overdriveTimer = Mathf.Max(0f, _overdriveTimer - dt);
            _bannerTimer = Mathf.Max(0f, _bannerTimer - dt);
            _fullStopTimer = Mathf.Max(0f, _fullStopTimer - dt);
            _missileCooldownTimer = Mathf.Max(0f, _missileCooldownTimer - dt);
            _missileDeniedCooldown = Mathf.Max(0f, _missileDeniedCooldown - dt);

            if (_missileReloadTimer > 0f)
            {
                _missileReloadTimer = Mathf.Max(0f, _missileReloadTimer - dt);
                if (_missileReloadTimer <= 0f)
                {
                    _missileAmmo = MissileMaxAmmo;
                }
            }

            if (_playerDead)
            {
                _playerRespawnTimer -= dt;
                if (_playerRespawnTimer <= 0f)
                {
                    _playerDead = false;
                    _playerShield = PlayerMaxShield;
                    _playerHp = PlayerMaxHp;
                    _shieldRegenDelay = 0f;
                    _shieldFlash = 0f;
                    _damageFlash = 0f;
                    _hasServerBaseline = false;
                    _pendingLocalDamage = 0f;
                    ResetMissileStateOnRespawn();
                }
            }
            else
            {
                _shieldRegenDelay = Mathf.Max(0f, _shieldRegenDelay - dt);
                if (_shieldRegenDelay <= 0f && _playerShield < PlayerMaxShield)
                {
                    _playerShield = Mathf.Min(PlayerMaxShield, _playerShield + ShieldRegenRate * dt);
                }
            }
        }

        private void SendFlightInputs(float dt, bool inArena)
        {
            if (!inArena || _playerDead)
            {
                if (!inArena && Cursor.lockState != CursorLockMode.None)
                {
                    Cursor.lockState = CursorLockMode.None;
                    Cursor.visible = true;
                }

                if (_client.IsConnected && !_playerDead)
                {
                    _visualRoll = StepShipRoll(_visualRoll, 0f, 0f, dt);
                    _turnYawRate = Mathf.Lerp(_turnYawRate, 0f, 1f - Mathf.Exp(-7.5f * dt));
                    _turnPitchRate = Mathf.Lerp(_turnPitchRate, 0f, 1f - Mathf.Exp(-8.5f * dt));
                    _turnBankDeg = StepAirplaneTurnBank(_turnBankDeg, 0f, dt);
                    _lastStrafeX = 0f;
                    SyncLocalShipHullRotation();
                }

                EffectiveThrottle = 0f;
                IsBoosting = false;
                _client.SetMoveInput3D(0f, 0f, 0f);
                _client.SetFireInput(false);
                _client.SetMissileInput(false);
                _client.SetBoostInput(false);
                _client.SetDriftInput(false);
                _audio.UpdateEngine(dt, false, 0f, 0f, false);
                return;
            }

            if ((Input.GetMouseButtonDown(0) || Input.GetMouseButtonDown(1)) && Cursor.lockState != CursorLockMode.Locked)
            {
                Cursor.lockState = CursorLockMode.Locked;
                Cursor.visible = false;
            }

            if (Input.GetMouseButtonDown(1))
            {
                _vjoy = Vector2.zero;
            }

            if (Cursor.lockState == CursorLockMode.Locked)
            {
                float dx = Input.GetAxisRaw("Mouse X") * 11.5f * _mouseSensitivity;
                float dy = -Input.GetAxisRaw("Mouse Y") * 11.5f * _mouseSensitivity;
                _vjoy += new Vector2(dx, dy);
                if (_vjoy.magnitude > VJoyMaxRadius)
                {
                    _vjoy = _vjoy.normalized * VJoyMaxRadius;
                }
            }

            bool brakeHeld = Input.GetKey(KeyCode.B);
            float turnMult = brakeHeld ? 1.6f : 1.0f;
            Vector2 turn = ComputeVJoyTurnInput(_vjoy);
            float targetYawRate = turn.x * 118f * turnMult;
            float targetPitchRate = turn.y * 112f * turnMult;
            _turnYawRate = Mathf.Lerp(_turnYawRate, targetYawRate, 1f - Mathf.Exp(-7.5f * dt));
            _turnPitchRate = Mathf.Lerp(_turnPitchRate, targetPitchRate, 1f - Mathf.Exp(-8.5f * dt));
            if (Mathf.Abs(_turnYawRate) < 0.02f && Mathf.Abs(targetYawRate) < 0.01f)
            {
                _turnYawRate = 0f;
            }
            if (Mathf.Abs(_turnPitchRate) < 0.02f && Mathf.Abs(targetPitchRate) < 0.01f)
            {
                _turnPitchRate = 0f;
            }

            // Q/E permanently rolls the 6DoF orientation frame; A/D performs temporary barrel-roll with auto-leveling.
            float qERollRate = ((Input.GetKey(KeyCode.Q) ? 1f : 0f) - (Input.GetKey(KeyCode.E) ? 1f : 0f)) * 137.5f;
            _shipRotation = StepFlightRotation(_shipRotation, _turnYawRate, _turnPitchRate, qERollRate, dt);
            Vector3 curFwd = _shipRotation * Vector3.forward;
            if (curFwd.x * curFwd.x + curFwd.z * curFwd.z > 0.0004f)
            {
                _lastValidShipYaw = Mathf.Atan2(curFwd.x, curFwd.z) * Mathf.Rad2Deg;
            }
            _turnBankDeg = StepAirplaneTurnBank(_turnBankDeg, turn.x, dt);

            float rawStrafeX = (Input.GetKey(KeyCode.D) || Input.GetKey(KeyCode.RightArrow) ? 1f : 0f)
                - (Input.GetKey(KeyCode.A) || Input.GetKey(KeyCode.LeftArrow) ? 1f : 0f);
            float strafeX = rawStrafeX * 0.68f;
            _lastStrafeX = strafeX;
            float strafeY = (Input.GetKey(KeyCode.Space) ? 1f : 0f)
                - (Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.C) ? 1f : 0f);

            float rollLeft = (Input.GetKey(KeyCode.A) || Input.GetKey(KeyCode.LeftArrow)) ? 1f : 0f;
            float rollRight = (Input.GetKey(KeyCode.D) || Input.GetKey(KeyCode.RightArrow)) ? 1f : 0f;
            float rollInput = Mathf.Clamp(rollLeft - rollRight, -1f, 1f);
            _visualRoll = StepShipRoll(_visualRoll, rollInput, turn.x, dt);

            float scroll = Input.mouseScrollDelta.y;
            if (Mathf.Abs(scroll) > 0.01f)
            {
                _matchSpeed = false;
                _cruiseThrottle = Mathf.Clamp(_cruiseThrottle + scroll * 0.10f, -0.4f, 1.0f);
            }

            if (Input.GetKeyDown(KeyCode.Backspace))
            {
                _matchSpeed = false;
                _cruiseThrottle = 0f;
                _fullStopTimer = 0.65f;
            }

            if (Input.GetKeyDown(KeyCode.M))
            {
                if (_lockedTargetId == 0 && _enemyContacts.Count > 0)
                {
                    Vector3 camOrigin = _camera != null ? _camera.transform.position : _localCurrPos;
                    Vector3 camDir = _camera != null ? _camera.transform.forward : OwnForward;
                    _lockedTargetId = PickReticleTarget(camOrigin, camDir, _enemyContacts);
                }

                if (_lockedTargetId != 0 && _ships.TryGetValue(_lockedTargetId, out ShipVisual mVis) && mVis.ClientAlive)
                {
                    _matchSpeed = !_matchSpeed;
                    _bannerText = _matchSpeed
                        ? $"MATCH SPEED ENGAGED — #{mVis.Owner}"
                        : "MATCH SPEED OFF";
                    _bannerIsRepair = _matchSpeed;
                    _bannerTimer = 1.6f;
                }
                else
                {
                    _matchSpeed = false;
                    _bannerText = "NO TARGET IN RANGE FOR MATCH SPEED";
                    _bannerIsRepair = false;
                    _bannerTimer = 1.4f;
                }
            }

            bool boostHeld = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            float manualFwd = (Input.GetKey(KeyCode.W) || Input.GetKey(KeyCode.UpArrow) ? 1f : 0f)
                - (Input.GetKey(KeyCode.S) || Input.GetKey(KeyCode.DownArrow) ? 1f : 0f);

            if (brakeHeld || boostHeld || Mathf.Abs(manualFwd) > 0.01f)
            {
                _matchSpeed = false;
            }

            if (_matchSpeed)
            {
                if (_lockedTargetId != 0 && _ships.TryGetValue(_lockedTargetId, out ShipVisual lockedVis) && lockedVis.ClientAlive)
                {
                    float targetSpd = lockedVis.Velocity.magnitude;
                    float ownFwdSpd = Vector3.Dot(OwnForward, _localSmoothedVel);
                    _cruiseThrottle = ComputeMatchSpeedThrottle(targetSpd, ownFwdSpd);
                }
                else
                {
                    _matchSpeed = false;
                }
            }

            float forwardCmd;
            if (brakeHeld || _fullStopTimer > 0f)
            {
                forwardCmd = 0f;
            }
            else if (boostHeld)
            {
                forwardCmd = 1f;
            }
            else if (Mathf.Abs(manualFwd) > 0.01f)
            {
                forwardCmd = manualFwd;
            }
            else
            {
                forwardCmd = _cruiseThrottle;
            }

            Quaternion headingRot = _shipRotation;
            Quaternion hullRot = OwnRotation;
            SyncLocalShipHullRotation();

            bool suppressAutoThrust = brakeHeld || _fullStopTimer > 0f || manualFwd < -0.01f || forwardCmd < -0.01f;
            Vector3 worldMove = ComputeAirplaneArcMove(
                headingRot,
                forwardCmd,
                strafeX,
                strafeY,
                _turnBankDeg,
                _turnPitchRate,
                suppressAutoThrust,
                out float effectiveThrottle);
            EffectiveThrottle = effectiveThrottle;
            IsBoosting = boostHeld && effectiveThrottle > 0.1f;

            // PopgunCoords maps server -Z to Unity +Z, and rules_space maps thrust_z > 0 to server -Z.
            _client.SetMoveInput3D(worldMove.x, worldMove.y, worldMove.z);
            Vector3 aimFwd = headingRot * Vector3.forward;
            _client.SetAimInput(aimFwd.x, -aimFwd.z);
            _client.SetBoostInput(IsBoosting);
            _client.SetDriftInput(Input.GetKey(KeyCode.LeftAlt));

            bool fireHeld = (Cursor.lockState == CursorLockMode.Locked && Input.GetMouseButton(0))
                || Input.GetKey(KeyCode.F);
            _client.SetFireInput(fireHeld);
            if (fireHeld && _fireCooldown <= 0f && _hasLocalPos)
            {
                Quaternion aimRot = _cockpitCamera ? hullRot : headingRot;
                FirePlayerTwinLasers(aimRot, hullRot);
            }

            bool missilePressed = Input.GetKeyDown(KeyCode.G)
                || (Cursor.lockState == CursorLockMode.Locked && Input.GetMouseButtonDown(2));
            bool missileFiredThisFrame = false;
            if (missilePressed && _hasLocalPos)
            {
                missileFiredThisFrame = TryFirePlayerMissile(headingRot, hullRot);
            }
            _client.SetMissileInput(missileFiredThisFrame);

            float speedRatio = Mathf.Clamp01(LocalSpeed / 220f);
            _audio.UpdateEngine(dt, true, speedRatio, worldMove.magnitude, IsBoosting);
        }

        private void FirePlayerTwinLasers(Quaternion aimRot, Quaternion hullRot)
        {
            float cd = _overdriveTimer > 0f ? BaseFireCooldown * 0.5f : BaseFireCooldown;
            _fireCooldown = cd;
            _weaponFlashTimer = 0.09f;

            float gx = Mathf.Clamp(_vjoy.x / VJoyMaxRadius, -1f, 1f) * 0.16f;
            float gy = -Mathf.Clamp(_vjoy.y / VJoyMaxRadius, -1f, 1f) * 0.12f;
            Vector3 dir = (aimRot * new Vector3(gx, gy, 1f)).normalized;

            Vector3 right = hullRot * Vector3.right;
            Vector3 fwd = hullRot * Vector3.forward;
            Vector3 up = hullRot * Vector3.up;

            Material coreMat = _overdriveTimer > 0f ? _laserOverdriveMat : _laserPlayerMat;
            Material sheathMat = _overdriveTimer > 0f ? _laserSheathOverdriveMat : _laserSheathPlayerMat;
            ulong ownId = _client.TryGetLocalPlayerEntity(out PopgunEntity own) ? own.Id : 0UL;
            float boltSpd = PlayerEffectiveBoltSpeed;

            SpawnLaserBolt(_localCurrPos + fwd * 2.8f - right * 1.15f - up * 0.12f, dir, boltSpd, 16.5f, coreMat, sheathMat, true, ownId, PlayerLaserDamage);
            SpawnLaserBolt(_localCurrPos + fwd * 2.8f + right * 1.15f - up * 0.12f, dir, boltSpd, 16.5f, coreMat, sheathMat, true, ownId, PlayerLaserDamage);
            _audio.PlayLaserPlayer();
        }

        private void SyncShips(float dt)
        {
            _seenIds.Clear();
            ReadOnlySpan<PopgunEntity> entities = _client.Entities;

            for (int i = 0; i < entities.Length; i++)
            {
                PopgunEntity e = entities[i];
                _seenIds.Add(e.Id);

                if (!_ships.TryGetValue(e.Id, out ShipVisual vis))
                {
                    vis = CreateShipVisual(in e);
                    _ships[e.Id] = vis;
                }

                if (!vis.ClientAlive)
                {
                    vis.RespawnTimer -= dt;
                    if (vis.RespawnTimer <= 0f && e.IsAlive)
                    {
                        vis.ClientAlive = true;
                        vis.Shield = EnemyMaxShield;
                        vis.Hp = EnemyMaxHp;
                        vis.ShieldRegenTimer = 0f;
                        vis.HasServerBaseline = false;
                        vis.PendingClientDamage = 0f;
                    }
                }

                Vector3 unityPos = PopgunCoords.ServerToUnityPosition(in e);
                bool teleported = false;
                if (!vis.Initialized)
                {
                    vis.CurrentPos = unityPos;
                    vis.TargetPos = unityPos;
                    vis.Velocity = Vector3.zero;
                    vis.TimeSinceSnap = 0f;
                    vis.Initialized = true;
                    teleported = true;
                }
                else
                {
                    vis.TimeSinceSnap += dt;
                    Vector3 rawStep = unityPos - vis.TargetPos;
                    if (rawStep.sqrMagnitude > 0.0001f)
                    {
                        float snapDt = Mathf.Max(vis.TimeSinceSnap, dt);
                        vis.TimeSinceSnap = 0f;
                        if (rawStep.sqrMagnitude < 2500f)
                        {
                            Vector3 instVel = Vector3.ClampMagnitude(rawStep / snapDt, 410f);
                            vis.Velocity = Vector3.Lerp(vis.Velocity, instVel, 0.45f);
                        }
                        else
                        {
                            vis.CurrentPos = unityPos;
                            vis.Velocity = Vector3.zero;
                            teleported = true;
                        }
                        vis.TargetPos = unityPos;
                    }
                    else if (vis.TimeSinceSnap > 0.18f)
                    {
                        vis.Velocity = Vector3.Lerp(vis.Velocity, Vector3.zero, 1f - Mathf.Exp(-6f * dt));
                    }
                }

                vis.CurrentPos = Vector3.Lerp(vis.CurrentPos, vis.TargetPos, 1f - Mathf.Exp(-18f * dt));
                vis.Root.transform.position = vis.CurrentPos;

                bool showShip = e.IsAlive && vis.ClientAlive;
                if (e.IsLocalPlayer)
                {
                    showShip = showShip && !_playerDead && !_cockpitCamera;
                }
                bool wasActive = vis.Root.activeSelf;
                if (wasActive != showShip)
                {
                    vis.Root.SetActive(showShip);
                }
                if (teleported || (!wasActive && showShip))
                {
                    ClearShipTrails(vis);
                }

                if (e.IsLocalPlayer)
                {
                    vis.HullPivot.rotation = OwnRotation;
                    _renderLerpDeltaMeters = Vector3.Distance(unityPos, vis.CurrentPos);

                    if (_serverGhostObj != null)
                    {
                        bool showGhost = _showServerGhost && !_playerDead && e.IsAlive;
                        if (_serverGhostObj.activeSelf != showGhost)
                        {
                            _serverGhostObj.SetActive(showGhost);
                        }
                        if (showGhost)
                        {
                            _serverGhostObj.transform.position = unityPos;
                            _serverGhostObj.transform.rotation = Quaternion.Euler(0f, PopgunCoords.ServerYawRadToUnityDegrees(e.Yaw), 0f);
                        }
                    }

                    if (_aoiRingObj != null)
                    {
                        bool showRing = _showAoiRing && !_playerDead && e.IsAlive;
                        if (_aoiRingObj.activeSelf != showRing)
                        {
                            _aoiRingObj.SetActive(showRing);
                        }
                        if (showRing)
                        {
                            _aoiRingObj.transform.position = new Vector3(vis.CurrentPos.x, vis.CurrentPos.y - 0.5f, vis.CurrentPos.z);
                        }
                    }

                    if (!_wasServerAlive && e.IsAlive)
                    {
                        _hasLocalPos = false;
                        _localVel = Vector3.zero;
                        _localPrevVel = Vector3.zero;
                        _localSmoothedVel = Vector3.zero;
                        _hasServerBaseline = false;
                    }

                    if (_hasLocalPos)
                    {
                        Vector3 localStep = vis.CurrentPos - _localCurrPos;
                        _localPrevVel = _localVel;
                        _localVel = localStep.sqrMagnitude < 2500f ? (localStep / dt) : Vector3.zero;
                        _localSmoothedVel = Vector3.Lerp(_localSmoothedVel, _localVel, 1f - Mathf.Exp(-10f * dt));
                        LocalSpeed = Mathf.Lerp(LocalSpeed, _localVel.magnitude, 0.25f);
                    }
                    _localPrevPos = _localCurrPos;
                    _localCurrPos = vis.CurrentPos;
                    _hasLocalPos = true;

                    if (e.IsAlive && !_playerDead)
                    {
                        if (!_hasServerBaseline)
                        {
                            _lastServerShield = e.Shield;
                            _lastServerHull = e.Hp;
                            _hasServerBaseline = true;
                        }
                        else
                        {
                            float netDrop = ComputeUncreditedServerDamage(
                                _lastServerShield,
                                e.Shield,
                                _lastServerHull,
                                e.Hp,
                                _playerShield,
                                _playerHp,
                                ref _pendingLocalDamage);
                            _lastServerShield = e.Shield;
                            _lastServerHull = e.Hp;
                            if (netDrop > 0.05f)
                            {
                                ApplyPlayerDamageDirect(netDrop, _localCurrPos);
                            }
                        }
                    }
                    else if (!e.IsAlive)
                    {
                        _hasServerBaseline = false;
                    }

                    if (_wasServerAlive && !e.IsAlive && !_playerDead)
                    {
                        if (_environment.IsNearObstacle(_localCurrPos))
                        {
                            _audio.PlayCollision(130f);
                        }
                        KillLocalPlayer(_localCurrPos);
                    }
                    _wasServerAlive = e.IsAlive;
                }
                else
                {
                    if (e.IsAlive && vis.ClientAlive)
                    {
                        if (!vis.HasServerBaseline)
                        {
                            vis.LastServerShield = e.Shield;
                            vis.LastServerHull = e.Hp;
                            vis.HasServerBaseline = true;
                        }
                        else
                        {
                            float netDrop = ComputeUncreditedServerDamage(
                                vis.LastServerShield,
                                e.Shield,
                                vis.LastServerHull,
                                e.Hp,
                                vis.Shield,
                                vis.Hp,
                                ref vis.PendingClientDamage);
                            vis.LastServerShield = e.Shield;
                            vis.LastServerHull = e.Hp;
                            if (netDrop > 0.05f)
                            {
                                ApplyShieldHullDamage(netDrop, ref vis.Shield, ref vis.Hp, out _, out _);
                                vis.ShieldRegenTimer = ShieldRegenDelay;
                                if (vis.Hp <= 0f)
                                {
                                    vis.ClientAlive = false;
                                    vis.RespawnTimer = RespawnDelay;
                                    vis.Root.SetActive(false);
                                    SpawnExplosion(vis.CurrentPos);
                                }
                            }
                        }
                    }
                    else if (!e.IsAlive)
                    {
                        vis.HasServerBaseline = false;
                    }

                    if (vis.Velocity.sqrMagnitude > 0.5f)
                    {
                        Vector3 dir = vis.Velocity.normalized;
                        Vector3 refUp = Mathf.Abs(dir.y) > 0.95f ? vis.HullPivot.up : Vector3.up;
                        float bank = Mathf.Clamp(-Vector3.Dot(vis.HullPivot.right, dir) * 38f, -35f, 35f);
                        Quaternion desired = Quaternion.LookRotation(dir, refUp) * Quaternion.Euler(0f, 0f, bank);
                        vis.HullPivot.rotation = Quaternion.Slerp(vis.HullPivot.rotation, desired, 1f - Mathf.Exp(-9f * dt));
                    }
                }

                UpdateShipPlumesAndBar(vis, dt);
            }

            _staleIds.Clear();
            foreach (ulong id in _ships.Keys)
            {
                if (!_seenIds.Contains(id))
                {
                    _staleIds.Add(id);
                }
            }

            for (int i = 0; i < _staleIds.Count; i++)
            {
                ulong id = _staleIds[i];
                if (_lockedTargetId == id)
                {
                    _lockedTargetId = 0;
                    _matchSpeed = false;
                }
                ShipVisual stale = _ships[id];
                if (stale.ShieldFillMat != null)
                {
                    Destroy(stale.ShieldFillMat);
                }
                if (stale.HpFillMat != null)
                {
                    Destroy(stale.HpFillMat);
                }
                if (stale.Root != null)
                {
                    Destroy(stale.Root);
                }
                _ships.Remove(id);
            }
        }

        private void SyncLocalShipHullRotation()
        {
            if (_client != null
                && _client.TryGetLocalPlayerEntity(out PopgunEntity own)
                && _ships.TryGetValue(own.Id, out ShipVisual localVis)
                && localVis.HullPivot != null)
            {
                localVis.HullPivot.rotation = OwnRotation;
            }
        }

        private void UpdateShipPlumesAndBar(ShipVisual vis, float dt)
        {
            float speedNorm = vis.IsLocalPlayer
                ? Mathf.Clamp01(LocalSpeed / 220f) + (IsBoosting ? 0.35f : 0f)
                : Mathf.Clamp01(vis.Velocity.magnitude / 220f);
            float tNorm = Mathf.Clamp01(speedNorm);
            float pulse = 0.92f + 0.10f * Mathf.Sin(Time.time * 26f + vis.Id * 1.7f);
            float plumeLen = Mathf.Lerp(0.05f, 0.26f, tNorm) * pulse;
            float plumeRad = Mathf.Lerp(0.045f, 0.095f, tNorm);
            float trailWidth = speedNorm < 0.03f ? 0f : Mathf.Lerp(0.45f, 1.15f, tNorm);

            if (vis.LeftPlume != null)
            {
                vis.LeftPlume.localScale = new Vector3(plumeRad, plumeRad, plumeLen);
            }
            if (vis.RightPlume != null)
            {
                vis.RightPlume.localScale = new Vector3(plumeRad, plumeRad, plumeLen);
            }
            if (vis.LeftTrail != null)
            {
                vis.LeftTrail.widthMultiplier = trailWidth;
            }
            if (vis.RightTrail != null)
            {
                vis.RightTrail.widthMultiplier = trailWidth;
            }

            if (vis.HitFlashTimer > 0f)
            {
                vis.HitFlashTimer = Mathf.Max(0f, vis.HitFlashTimer - dt);
            }

            if (!vis.IsLocalPlayer && vis.ClientAlive)
            {
                vis.PendingClientDamage = Mathf.Max(0f, vis.PendingClientDamage - dt * 8f);
                if (vis.ShieldRegenTimer > 0f)
                {
                    vis.ShieldRegenTimer = Mathf.Max(0f, vis.ShieldRegenTimer - dt);
                }
                else if (vis.Shield < EnemyMaxShield)
                {
                    vis.Shield = Mathf.Min(EnemyMaxShield, vis.Shield + ShieldRegenRate * dt);
                }
            }

            if (vis.HpBarRoot != null && !vis.IsLocalPlayer)
            {
                float dist = _camera != null ? Vector3.Distance(_camera.transform.position, vis.CurrentPos) : 999f;
                bool damaged = vis.Shield < EnemyMaxShield - 0.5f || vis.Hp < EnemyMaxHp - 0.5f;
                bool showBar = vis.ClientAlive && damaged && dist < 440f;
                if (vis.HpBarRoot.activeSelf != showBar)
                {
                    vis.HpBarRoot.SetActive(showBar);
                }

                if (showBar && _camera != null)
                {
                    vis.HpBarRoot.transform.rotation = _camera.transform.rotation;
                    if (vis.ShieldFillPivot != null)
                    {
                        bool hasShield = vis.Shield > 0.5f;
                        if (vis.ShieldFillPivot.gameObject.activeSelf != hasShield)
                        {
                            vis.ShieldFillPivot.gameObject.SetActive(hasShield);
                        }
                        if (hasShield)
                        {
                            float sFrac = Mathf.Clamp01(vis.Shield / EnemyMaxShield);
                            vis.ShieldFillPivot.localScale = new Vector3(Mathf.Max(sFrac, 0.02f), 1f, 1f);
                        }
                    }

                    float frac = Mathf.Clamp01(vis.Hp / EnemyMaxHp);
                    vis.HpFillPivot.localScale = new Vector3(Mathf.Max(frac, 0.02f), 1f, 1f);
                    Color barCol = frac > 0.55f
                        ? new Color(0.22f, 0.96f, 0.58f)
                        : (frac > 0.28f ? new Color(1.00f, 0.76f, 0.20f) : new Color(1.00f, 0.24f, 0.30f));
                    vis.HpFillMat.color = barCol;
                    if (vis.HpFillMat.HasProperty("_BaseColor"))
                    {
                        vis.HpFillMat.SetColor("_BaseColor", barCol);
                    }
                }
            }
        }

        private void CheckArenaInteractions(float dt)
        {
            if (!_hasLocalPos || !_client.IsConnected || _playerDead)
            {
                _isOutOfBounds = false;
                _oobWarningSeconds = 0f;
                return;
            }

            float impact = _environment.CheckCollisionImpact(_localCurrPos, _localPrevVel, _localVel);
            if (impact > 0f && _environment.TryConsumeCollisionSfx())
            {
                _audio.PlayCollision(impact);
                _camShake = Mathf.Max(_camShake, Mathf.Clamp(impact / 110f, 0.18f, 0.55f));
                SpawnSparkBurst(_localCurrPos, _sparkGoldMat, 10);
            }

            _environment.CheckPlayerTriggers(_localCurrPos, out bool overdrive, out bool repair);
            if (overdrive)
            {
                _overdriveTimer = 6.0f;
                _bannerText = "OVERDRIVE GATE — 2X FIRE RATE (6.0s)";
                _bannerIsRepair = false;
                _bannerTimer = 2.8f;
                _audio.PlayHit(0.70f, 0.15f);
            }

            if (repair)
            {
                float maxHull = _hasServerBaseline ? Mathf.Min(PlayerMaxHp, _lastServerHull) : PlayerMaxHp;
                _playerShield = Mathf.Min(PlayerMaxShield, _playerShield + 50f);
                _playerHp = Mathf.Min(maxHull, _playerHp + 35f);
                _bannerText = "REPAIR BEACON — +50 SHIELD / +35 HULL";
                _bannerIsRepair = true;
                _bannerTimer = 2.6f;
                _audio.PlayShieldHit(0.70f, 0.08f);
            }

            float distFromOrigin = _localCurrPos.magnitude;
            if (distFromOrigin > SpaceArenaEnvironment.ArenaBoundaryRadius)
            {
                _isOutOfBounds = true;
                _oobWarningSeconds = Mathf.Max(0f, _oobWarningSeconds == 0f ? 5.0f : _oobWarningSeconds - dt);
            }
            else if (distFromOrigin > SpaceArenaEnvironment.ArenaWarnRadius)
            {
                _isOutOfBounds = true;
                _oobWarningSeconds = 5.0f;
            }
            else
            {
                _isOutOfBounds = false;
                _oobWarningSeconds = 0f;
            }
        }

        private void StepBotFire(float dt)
        {
            if (!_hasLocalPos || _playerDead || !_client.IsConnected)
            {
                return;
            }

            float maxRange = _botDifficulty == 0 ? 205f : (_botDifficulty == 1 ? 265f : 315f);
            float minCos = _botDifficulty == 0 ? 0.68f : (_botDifficulty == 1 ? 0.60f : 0.52f);
            float cdMin = _botDifficulty == 0 ? 0.55f : (_botDifficulty == 1 ? 0.28f : 0.18f);
            float cdMax = _botDifficulty == 0 ? 0.95f : (_botDifficulty == 1 ? 0.52f : 0.34f);
            int maxBurst = _botDifficulty == 0 ? 3 : (_botDifficulty == 1 ? 4 : 5);
            float coolMin = _botDifficulty == 0 ? 2.6f : (_botDifficulty == 1 ? 2.4f : 2.2f);
            float coolMax = _botDifficulty == 0 ? 3.2f : (_botDifficulty == 1 ? 2.9f : 2.6f);
            float dmg = _botDifficulty == 0 ? 8f : (_botDifficulty == 1 ? 12f : 16f);

            foreach (KeyValuePair<ulong, ShipVisual> kv in _ships)
            {
                ShipVisual bot = kv.Value;
                if (bot.IsLocalPlayer || !bot.ClientAlive || !bot.Root.activeInHierarchy)
                {
                    continue;
                }

                bot.BurstCooldown = Mathf.Max(0f, bot.BurstCooldown - dt);
                bot.FireCooldown -= dt;
                if (bot.BurstCooldown > 0f || bot.FireCooldown > 0f)
                {
                    continue;
                }

                Vector3 toPlayer = _localCurrPos - bot.CurrentPos;
                float dist = toPlayer.magnitude;
                if (dist < 12f || dist > maxRange)
                {
                    bot.FireCooldown = UnityEngine.Random.Range(0.14f, 0.28f);
                    continue;
                }

                Vector3 botFwd = bot.HullPivot.forward;
                if (Vector3.Dot(botFwd, toPlayer / dist) < minCos)
                {
                    bot.FireCooldown = UnityEngine.Random.Range(0.12f, 0.24f);
                    continue;
                }

                if (_environment.RaycastObstacle(bot.CurrentPos, _localCurrPos, out _))
                {
                    bot.FireCooldown = UnityEngine.Random.Range(0.22f, 0.40f);
                    continue;
                }

                bot.FireCooldown = UnityEngine.Random.Range(cdMin, cdMax);
                if (bot.BurstShotsRemaining <= 0)
                {
                    bot.BurstShotsRemaining = maxBurst;
                }
                bot.BurstShotsRemaining--;
                if (bot.BurstShotsRemaining <= 0)
                {
                    bot.BurstCooldown = UnityEngine.Random.Range(coolMin, coolMax);
                }

                float approxBoltSpeed = LaserSpeed + Mathf.Clamp(Vector3.Dot(botFwd, bot.Velocity), 0f, 250f);
                float tof = dist / approxBoltSpeed;
                Vector3 leadPos = _localCurrPos + _localSmoothedVel * (tof * 0.85f);
                Vector3 aimDir = (leadPos - bot.CurrentPos).normalized;
                float spread = _botDifficulty == 0 ? 0.050f : (_botDifficulty == 1 ? 0.028f : 0.014f);
                aimDir = (aimDir + UnityEngine.Random.insideUnitSphere * spread).normalized;
                float boltSpd = LaserSpeed + Mathf.Clamp(Vector3.Dot(aimDir, bot.Velocity), 0f, 250f);

                Vector3 right = bot.HullPivot.right;
                SpawnLaserBolt(bot.CurrentPos + botFwd * 2.4f - right * 0.95f, aimDir, boltSpd, 13.5f, _laserBotMat, _laserSheathBotMat, false, bot.Id, dmg);
                SpawnLaserBolt(bot.CurrentPos + botFwd * 2.4f + right * 0.95f, aimDir, boltSpd, 13.5f, _laserBotMat, _laserSheathBotMat, false, bot.Id, dmg);
                _audio.PlayLaserBot(Mathf.Clamp01(dist / maxRange));
            }
        }

        private ShipVisual CreateShipVisual(in PopgunEntity entity)
        {
            GameObject root = new GameObject($"Ship_{entity.Id}_Owner_{entity.Owner}");
            root.transform.localScale = Vector3.one * 1.35f;

            Transform pivot = new GameObject("HullPivot").transform;
            pivot.SetParent(root.transform, false);

            string modelKey = entity.IsLocalPlayer
                ? PlayerShipKeys[_playerShipChoice]
                : (entity.IsLocalBot ? BotShipKeys[(int)(entity.Owner % (uint)BotShipKeys.Length)] : "cobalt_phantom");

            Material plumeMat = entity.IsLocalPlayer
                ? _plumePlayerMat
                : (entity.IsLocalBot ? _plumeBotMat : _plumeRemoteMat);

            ShipVisual vis = new ShipVisual
            {
                Id = entity.Id,
                Owner = entity.Owner,
                IsLocalPlayer = entity.IsLocalPlayer,
                IsLocalBot = entity.IsLocalBot,
                Root = root,
                HullPivot = pivot,
                FireCooldown = UnityEngine.Random.Range(0.35f, 1.05f),
            };

            RebuildShipHull(vis, modelKey);
            vis.LeftPlume = CreatePlume(pivot, new Vector3(-0.46f, 0.02f, -1.58f), plumeMat, out vis.LeftTrail);
            vis.RightPlume = CreatePlume(pivot, new Vector3(0.46f, 0.02f, -1.58f), plumeMat, out vis.RightTrail);

            if (!entity.IsLocalPlayer)
            {
                BuildEnemyHpBar(vis);
            }

            return vis;
        }

        private void RebuildShipHull(ShipVisual vis, string modelKey)
        {
            Transform existing = vis.HullPivot.Find("HullModel");
            if (existing != null)
            {
                Destroy(existing.gameObject);
            }

            vis.ModelKey = modelKey;
            bool isKenneyCraft = modelKey.StartsWith("ships/", StringComparison.Ordinal);
            GameObject loaded = SpaceArenaGlbLoader.Instantiate(modelKey, centerChildren: isKenneyCraft);

            if (loaded != null)
            {
                loaded.name = "HullModel";
                loaded.transform.SetParent(vis.HullPivot, false);
                if (isKenneyCraft)
                {
                    loaded.transform.localScale = Vector3.one * 1.75f;
                    loaded.transform.localPosition = new Vector3(0f, -0.60f, 0f);
                }
            }
            else
            {
                GameObject fallback = new GameObject("HullModel");
                fallback.transform.SetParent(vis.HullPivot, false);
                GameObject body = CreateMeshObject("FallbackHull", fallback.transform, _plumeRemoteMat);
                body.transform.localScale = new Vector3(1.6f, 0.55f, 3.2f);
                loaded = fallback;
            }

            vis.HullRenderers = loaded.GetComponentsInChildren<Renderer>(true);
        }

        private Transform CreatePlume(Transform parent, Vector3 localPos, Material mat, out TrailRenderer trail)
        {
            GameObject nozzle = CreateMeshObject("ThrusterPlume", parent, mat);
            nozzle.transform.localPosition = localPos;
            nozzle.transform.localScale = new Vector3(0.055f, 0.055f, 0.12f);

            trail = nozzle.AddComponent<TrailRenderer>();
            trail.time = 0.20f;
            trail.minVertexDistance = 0.30f;
            trail.startWidth = 0.085f;
            trail.endWidth = 0f;
            trail.numCapVertices = 4;
            trail.numCornerVertices = 4;
            trail.sharedMaterial = mat;
            trail.shadowCastingMode = ShadowCastingMode.Off;
            trail.receiveShadows = false;
            Gradient grad = new Gradient();
            grad.SetKeys(
                new[]
                {
                    new GradientColorKey(Color.white, 0f),
                    new GradientColorKey(new Color(0.75f, 0.92f, 1f), 0.45f),
                    new GradientColorKey(new Color(0.45f, 0.72f, 1f), 1f),
                },
                new[]
                {
                    new GradientAlphaKey(0.55f, 0f),
                    new GradientAlphaKey(0.20f, 0.45f),
                    new GradientAlphaKey(0f, 1f),
                });
            trail.colorGradient = grad;
            return nozzle.transform;
        }

        private static void ClearShipTrails(ShipVisual vis)
        {
            if (vis.LeftTrail != null)
            {
                vis.LeftTrail.Clear();
            }
            if (vis.RightTrail != null)
            {
                vis.RightTrail.Clear();
            }
        }

        private void BuildEnemyHpBar(ShipVisual vis)
        {
            GameObject barRoot = new GameObject("HpBar");
            barRoot.transform.SetParent(vis.Root.transform, false);
            barRoot.transform.localPosition = new Vector3(0f, 3.30f, 0f);

            GameObject bg = CreateMeshObject("Bg", barRoot.transform, _hpBackMat);
            bg.transform.localScale = new Vector3(2.36f, 0.31f, 0.04f);

            GameObject shieldPivot = new GameObject("ShieldFillPivot");
            shieldPivot.transform.SetParent(barRoot.transform, false);
            shieldPivot.transform.localPosition = new Vector3(-1.12f, 0.068f, -0.02f);

            Material shieldMat = MakeFlatUnlitMat(new Color(0.28f, 0.90f, 1.00f));
            GameObject shieldFill = CreateMeshObject("ShieldFill", shieldPivot.transform, shieldMat);
            shieldFill.transform.localPosition = new Vector3(1.12f, 0f, 0f);
            shieldFill.transform.localScale = new Vector3(2.24f, 0.095f, 0.04f);

            GameObject fillPivot = new GameObject("FillPivot");
            fillPivot.transform.SetParent(barRoot.transform, false);
            fillPivot.transform.localPosition = new Vector3(-1.12f, -0.062f, -0.02f);

            Material fillMat = MakeFlatUnlitMat(new Color(0.22f, 0.96f, 0.58f));
            GameObject fill = CreateMeshObject("Fill", fillPivot.transform, fillMat);
            fill.transform.localPosition = new Vector3(1.12f, 0f, 0f);
            fill.transform.localScale = new Vector3(2.24f, 0.115f, 0.04f);

            barRoot.SetActive(false);
            vis.HpBarRoot = barRoot;
            vis.ShieldFillPivot = shieldPivot.transform;
            vis.ShieldFillMat = shieldMat;
            vis.HpFillPivot = fillPivot.transform;
            vis.HpFillMat = fillMat;
        }

        private GameObject CreateMeshObject(string objName, Transform parent, Material sharedMat, Mesh meshOverride = null)
        {
            GameObject go = new GameObject(objName);
            if (parent != null)
            {
                go.transform.SetParent(parent, false);
            }

            MeshFilter mf = go.AddComponent<MeshFilter>();
            mf.sharedMesh = meshOverride != null ? meshOverride : _sharedCubeMesh;
            MeshRenderer mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = sharedMat;
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;
            return go;
        }

        private void SpawnLaserBolt(
            Vector3 origin,
            Vector3 dir,
            float boltSpeed,
            float maxBeamLength,
            Material coreMat,
            Material sheathMat,
            bool fromPlayer,
            ulong shooterId,
            float damage)
        {
            const float initialLen = 2.4f;
            GameObject root = new GameObject("LaserBolt");
            root.transform.SetParent(_fxRoot, false);
            root.transform.position = origin;
            Vector3 refUp = Mathf.Abs(dir.y) > 0.95f ? Vector3.forward : Vector3.up;
            root.transform.rotation = Quaternion.LookRotation(dir, refUp);

            TrailRenderer streak = root.AddComponent<TrailRenderer>();
            streak.time = 0.032f;
            streak.minVertexDistance = 0.45f;
            streak.startWidth = 0.11f;
            streak.endWidth = 0f;
            streak.numCapVertices = 3;
            streak.sharedMaterial = sheathMat;
            streak.shadowCastingMode = ShadowCastingMode.Off;
            streak.receiveShadows = false;
            Gradient streakGrad = new Gradient();
            streakGrad.SetKeys(
                new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
                new[] { new GradientAlphaKey(0.65f, 0f), new GradientAlphaKey(0f, 1f) });
            streak.colorGradient = streakGrad;

            GameObject core = CreateMeshObject("Core", root.transform, coreMat);
            core.transform.localScale = new Vector3(0.055f, 0.055f, initialLen);
            core.transform.localPosition = new Vector3(0f, 0f, -initialLen * 0.5f);

            GameObject sheath = CreateMeshObject("Sheath", root.transform, sheathMat);
            sheath.transform.localScale = new Vector3(0.19f, 0.19f, initialLen);
            sheath.transform.localPosition = new Vector3(0f, 0f, -initialLen * 0.5f);

            _lasers.Add(new LaserBolt
            {
                Go = root,
                Core = core.transform,
                Sheath = sheath.transform,
                Velocity = dir * boltSpeed,
                Speed = boltSpeed,
                DistanceTravelled = 0f,
                MaxBeamLength = maxBeamLength,
                RemainingLife = LaserLifetime,
                Damage = damage,
                FromPlayer = fromPlayer,
                ShooterId = shooterId,
            });
        }

        private void UpdateLasers(float dt)
        {
            for (int i = _lasers.Count - 1; i >= 0; i--)
            {
                LaserBolt bolt = _lasers[i];
                bolt.RemainingLife -= dt;
                if (bolt.RemainingLife <= 0f || bolt.Go == null)
                {
                    if (bolt.Go != null)
                    {
                        Destroy(bolt.Go);
                    }
                    _lasers.RemoveAt(i);
                    continue;
                }

                Vector3 prevPos = bolt.Go.transform.position;
                Vector3 nextPos = prevPos + bolt.Velocity * dt;

                bool hitObstacle = _environment.RaycastObstacle(prevPos, nextPos, out Vector3 obsHit);
                Vector3 segEnd = hitObstacle ? obsHit : nextPos;
                bool consumed = false;

                if (bolt.FromPlayer)
                {
                    foreach (KeyValuePair<ulong, ShipVisual> kv in _ships)
                    {
                        ShipVisual target = kv.Value;
                        if (target.IsLocalPlayer || !target.ClientAlive || target.Id == bolt.ShooterId)
                        {
                            continue;
                        }

                        Vector3 closest = ClosestPointOnSegment(target.CurrentPos, prevPos, segEnd);
                        if ((closest - target.CurrentPos).sqrMagnitude <= 4.2f * 4.2f)
                        {
                            ApplyEnemyHit(target, closest, bolt.Damage);
                            consumed = true;
                            break;
                        }
                    }
                }
                else if (_hasLocalPos && !_playerDead)
                {
                    Vector3 closest = ClosestPointOnSegment(_localCurrPos, prevPos, segEnd);
                    if ((closest - _localCurrPos).sqrMagnitude <= 3.6f * 3.6f)
                    {
                        ApplyLocalPlayerHit(closest, bolt.Damage);
                        consumed = true;
                    }
                }

                if (!consumed && hitObstacle)
                {
                    SpawnSparkBurst(obsHit, bolt.FromPlayer ? _sparkEmeraldMat : _sparkCrimsonMat, 8);
                    consumed = true;
                }

                if (consumed)
                {
                    Destroy(bolt.Go);
                    _lasers.RemoveAt(i);
                }
                else
                {
                    bolt.Go.transform.position = nextPos;
                    bolt.DistanceTravelled += bolt.Speed * dt;
                    float len = Mathf.Clamp(2.4f + bolt.DistanceTravelled, 2.4f, bolt.MaxBeamLength);
                    if (bolt.Core != null)
                    {
                        bolt.Core.localScale = new Vector3(0.055f, 0.055f, len);
                        bolt.Core.localPosition = new Vector3(0f, 0f, -len * 0.5f);
                    }
                    if (bolt.Sheath != null)
                    {
                        bolt.Sheath.localScale = new Vector3(0.19f, 0.19f, len);
                        bolt.Sheath.localPosition = new Vector3(0f, 0f, -len * 0.5f);
                    }
                }
            }
        }

        private void ApplyEnemyHit(ShipVisual target, Vector3 hitPos, float damage)
        {
            float prevHp = target.Hp;
            ApplyShieldHullDamage(damage, ref target.Shield, ref target.Hp, out bool shieldAbsorbed, out bool shieldBroken);
            target.ShieldRegenTimer = ShieldRegenDelay;
            target.PendingClientDamage += damage;
            target.HitFlashTimer = 0.12f;
            _hitMarkerTimer = 0.18f;

            bool hullDamaged = target.Hp < prevHp - 0.01f;
            if (shieldAbsorbed && !hullDamaged)
            {
                _audio.PlayShieldHit(0.86f, 0.08f);
                SpawnSparkBurst(hitPos, _sparkCyanMat, shieldBroken ? 18 : 12);
            }
            else
            {
                _audio.PlayHit(0.88f, 0.08f);
                SpawnSparkBurst(hitPos, _overdriveTimer > 0f ? _sparkGoldMat : _sparkEmeraldMat, 14);
            }

            if (target.Hp <= 0f)
            {
                target.ClientAlive = false;
                target.RespawnTimer = RespawnDelay;
                target.Root.SetActive(false);
                if (_lockedTargetId == target.Id)
                {
                    _lockedTargetId = 0;
                    _matchSpeed = false;
                }
                if (_missileLockTargetId == target.Id)
                {
                    _missileLockTargetId = 0;
                    _missileLockProgress = 0f;
                    _missileIsLocked = false;
                }

                _kills++;
                LogTelemetryEvent($"Destroyed target #{target.Owner} (kills={_kills})");
                _camShake = Mathf.Max(_camShake, 0.45f);
                _audio.PlayExplosion(0.95f, 0.08f);
                SpawnExplosion(target.CurrentPos);
            }
        }

        private void StepPlayerMissileLock(float dt, bool inArena)
        {
            bool canLock = inArena && !_playerDead && _hasLocalPos && _enemyContacts.Count > 0;
            ulong candidateId = canLock
                ? PickSeekerCandidate(_localCurrPos, OwnForward, _missileLockTargetId, _enemyContacts)
                : 0UL;

            ulong prevTarget = _missileLockTargetId;
            StepMissileLock(
                candidateId,
                canLock,
                dt,
                ref _missileLockTargetId,
                ref _missileLockProgress,
                ref _missileIsLocked,
                out bool justAcquired);

            if (!canLock || candidateId == 0UL || prevTarget != _missileLockTargetId)
            {
                _missileBeepTimer = 0f;
            }

            if (justAcquired)
            {
                _audio.PlayLockAcquired();
                _missileBeepTimer = 0f;
            }
            else if (canLock && candidateId != 0UL && !_missileIsLocked)
            {
                _missileBeepTimer -= dt;
                if (_missileBeepTimer <= 0f)
                {
                    _audio.PlayLockBeep(_missileLockProgress);
                    _missileBeepTimer = Mathf.Lerp(0.36f, 0.095f, _missileLockProgress);
                }
            }
        }

        private bool TryFirePlayerMissile(Quaternion headingRot, Quaternion hullRot)
        {
            if (!_missileIsLocked
                || _missileLockTargetId == 0UL
                || _missileCooldownTimer > 0f
                || _missileReloadTimer > 0f
                || _missileAmmo <= 0)
            {
                if (_missileDeniedCooldown <= 0f)
                {
                    _audio.PlayLockDenied();
                    _missileDeniedCooldown = 0.35f;
                    if (_missileReloadTimer > 0f)
                    {
                        _bannerText = $"MISSILE RELOADING ({_missileReloadTimer:0.0}s)";
                    }
                    else if (_missileCooldownTimer > 0f)
                    {
                        _bannerText = $"MISSILE CYCLING ({_missileCooldownTimer:0.0}s)";
                    }
                    else
                    {
                        _bannerText = "NO MISSILE LOCK — HOLD TARGET IN SEEKER CONE";
                    }
                    _bannerIsRepair = false;
                    _bannerTimer = 1.15f;
                }
                return false;
            }

            _missileAmmo--;
            _missileCooldownTimer = MissileCooldown;
            if (_missileAmmo <= 0)
            {
                _missileReloadTimer = MissileReloadSecs;
            }

            _missileWingSide = -_missileWingSide;
            Vector3 hullFwd = hullRot * Vector3.forward;
            Vector3 hullRight = hullRot * Vector3.right;
            Vector3 hullUp = hullRot * Vector3.up;
            Vector3 spawnPos = _localCurrPos + hullFwd * 2.2f + hullRight * (_missileWingSide * 1.45f) - hullUp * 0.35f;
            Vector3 initDir = (headingRot * Vector3.forward).normalized;

            ulong ownId = _client.TryGetLocalPlayerEntity(out PopgunEntity own) ? own.Id : 0UL;
            float fwdShipSpeed = Mathf.Max(0f, Vector3.Dot(initDir, _localSmoothedVel));
            float launchSpeed = ComputeMissileLaunchSpeed(fwdShipSpeed);
            GameObject missileGo = CreateMissileVisual(spawnPos, initDir);
            _missiles.Add(new ActiveMissile
            {
                Go = missileGo,
                Velocity = initDir * launchSpeed,
                Speed = launchSpeed,
                TargetId = _missileLockTargetId,
                Ttl = MissileTtl,
                OwnerId = ownId,
            });

            _camShake = Mathf.Min(0.75f, _camShake + 0.14f);
            _audio.PlayMissileLaunch();
            return true;
        }

        private GameObject CreateMissileVisual(Vector3 spawnPos, Vector3 initDir)
        {
            GameObject root = new GameObject("HomingMissile");
            root.transform.SetParent(_fxRoot, false);
            Vector3 refUp = Mathf.Abs(initDir.y) < 0.96f ? Vector3.up : Vector3.right;
            root.transform.SetPositionAndRotation(spawnPos, Quaternion.LookRotation(initDir, refUp));

            // Cylindrical metallic fuselage aligned with +Z (matching Godot missile_system.gd)
            GameObject body = CreateMeshObject("Body", root.transform, _missileBodyMat, _sharedCylinderMesh);
            body.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            body.transform.localScale = new Vector3(0.22f, 0.725f, 0.22f);

            // Tapered bright-orange warhead cone at +Z nose
            GameObject nose = CreateMeshObject("WarheadCone", root.transform, _explosionFireMat, _sharedConeMesh);
            nose.transform.localPosition = new Vector3(0f, 0f, 0.725f);

            // Aft hot thruster glow sphere at -Z
            GameObject plume = CreateMeshObject("ExhaustGlow", root.transform, _missilePlumeMat, _sharedSphereMesh);
            plume.transform.localPosition = new Vector3(0f, 0f, -0.78f);
            plume.transform.localScale = new Vector3(0.46f, 0.46f, 0.46f);

            TrailRenderer trail = root.AddComponent<TrailRenderer>();
            trail.time = 0.48f;
            trail.minVertexDistance = 0.40f;
            trail.startWidth = 0.40f;
            trail.endWidth = 0.08f;
            trail.numCapVertices = 4;
            trail.sharedMaterial = _missilePlumeMat;
            trail.shadowCastingMode = ShadowCastingMode.Off;
            trail.receiveShadows = false;
            Gradient grad = new Gradient();
            grad.SetKeys(
                new[]
                {
                    new GradientColorKey(new Color(1.0f, 0.92f, 0.65f), 0f),
                    new GradientColorKey(new Color(1.0f, 0.48f, 0.14f), 0.45f),
                    new GradientColorKey(new Color(0.55f, 0.28f, 0.18f), 1f),
                },
                new[]
                {
                    new GradientAlphaKey(0.85f, 0f),
                    new GradientAlphaKey(0.38f, 0.45f),
                    new GradientAlphaKey(0f, 1f),
                });
            trail.colorGradient = grad;
            return root;
        }

        private void UpdateMissiles(float dt)
        {
            const float hitRadiusSq = MissileHitRadius * MissileHitRadius;

            for (int i = _missiles.Count - 1; i >= 0; i--)
            {
                ActiveMissile m = _missiles[i];
                if (m.Go == null)
                {
                    _missiles.RemoveAt(i);
                    continue;
                }

                m.Ttl -= dt;
                Vector3 prevPos = m.Go.transform.position;
                Vector3 curDir = m.Velocity.sqrMagnitude > 0.0001f ? m.Velocity.normalized : Vector3.forward;

                if (m.TargetId != 0UL
                    && _ships.TryGetValue(m.TargetId, out ShipVisual lockedTarget)
                    && lockedTarget.ClientAlive
                    && lockedTarget.Root != null
                    && lockedTarget.Root.activeInHierarchy)
                {
                    curDir = StepHomingDirection(curDir, lockedTarget.CurrentPos - prevPos, MissileTurnRateRad, dt);
                }

                float curSpeed = m.Speed > 0f ? Mathf.MoveTowards(m.Speed, MissileSpeed, 55f * dt) : MissileSpeed;
                m.Speed = curSpeed;
                m.Velocity = curDir * curSpeed;
                Vector3 nextPos = prevPos + m.Velocity * dt;

                bool hitObstacle = _environment.RaycastObstacle(prevPos, nextPos, out Vector3 obsHit);
                Vector3 segEnd = hitObstacle ? obsHit : nextPos;

                ShipVisual hitShip = null;
                Vector3 impactPos = segEnd;
                if (m.TargetId != 0UL
                    && _ships.TryGetValue(m.TargetId, out ShipVisual primaryTarget)
                    && !primaryTarget.IsLocalPlayer
                    && primaryTarget.ClientAlive
                    && primaryTarget.Id != m.OwnerId)
                {
                    Vector3 closestLocked = ClosestPointOnSegment(primaryTarget.CurrentPos, prevPos, segEnd);
                    if ((closestLocked - primaryTarget.CurrentPos).sqrMagnitude <= hitRadiusSq)
                    {
                        hitShip = primaryTarget;
                        impactPos = closestLocked;
                    }
                }

                if (hitShip == null)
                {
                    foreach (KeyValuePair<ulong, ShipVisual> kv in _ships)
                    {
                        ShipVisual candidate = kv.Value;
                        if (candidate.IsLocalPlayer || !candidate.ClientAlive || candidate.Id == m.OwnerId)
                        {
                            continue;
                        }

                        Vector3 closest = ClosestPointOnSegment(candidate.CurrentPos, prevPos, segEnd);
                        if ((closest - candidate.CurrentPos).sqrMagnitude <= hitRadiusSq)
                        {
                            hitShip = candidate;
                            impactPos = closest;
                            break;
                        }
                    }
                }

                if (hitShip != null || hitObstacle || m.Ttl <= 0f)
                {
                    Destroy(m.Go);
                    _missiles.RemoveAt(i);
                    SpawnExplosion(impactPos);
                    _audio.PlayExplosion(1.0f, 0.06f);
                    _camShake = Mathf.Min(0.75f, _camShake + 0.28f);
                    if (hitShip != null)
                    {
                        ApplyEnemyHit(hitShip, impactPos, MissileDamage);
                    }
                }
                else
                {
                    Vector3 upHint = Mathf.Abs(curDir.y) < 0.96f ? Vector3.up : Vector3.right;
                    m.Go.transform.SetPositionAndRotation(nextPos, Quaternion.LookRotation(curDir, upHint));
                }
            }
        }

        private void ResetMissileStateOnRespawn()
        {
            _missileAmmo = MissileMaxAmmo;
            _missileCooldownTimer = 0f;
            _missileReloadTimer = 0f;
            _missileDeniedCooldown = 0f;
            _missileLockTargetId = 0UL;
            _missileLockProgress = 0f;
            _missileIsLocked = false;
            _missileBeepTimer = 0f;
        }

        private void ClearActiveMissiles()
        {
            for (int i = 0; i < _missiles.Count; i++)
            {
                if (_missiles[i].Go != null)
                {
                    Destroy(_missiles[i].Go);
                }
            }
            _missiles.Clear();
        }

        private void ApplyLocalPlayerHit(Vector3 hitPos, float damage)
        {
            if (_playerHitIframe > 0f)
            {
                return;
            }

            _playerHitIframe = 0.14f;
            _pendingLocalDamage += damage;
            ApplyPlayerDamageDirect(damage, hitPos);
        }

        private void ApplyPlayerDamageDirect(float damage, Vector3 hitPos)
        {
            float prevHp = _playerHp;
            ApplyShieldHullDamage(damage, ref _playerShield, ref _playerHp, out bool shieldAbsorbed, out bool shieldBroken);
            _shieldRegenDelay = ShieldRegenDelay;

            bool hullDamaged = _playerHp < prevHp - 0.01f;
            if (shieldBroken)
            {
                _bannerText = "SHIELDS DOWN — HULL EXPOSED!";
                _bannerIsRepair = false;
                _bannerTimer = 2.1f;
            }

            if (shieldAbsorbed && !hullDamaged)
            {
                _shieldFlash = Mathf.Min(1.0f, _shieldFlash + (shieldBroken ? 0.80f : 0.50f));
                _camShake = Mathf.Max(_camShake, shieldBroken ? 0.34f : 0.22f);
                _audio.PlayShieldHit(0.92f, 0.06f);
                SpawnSparkBurst(hitPos, _sparkCyanMat, shieldBroken ? 16 : 10);
            }
            else
            {
                if (shieldBroken)
                {
                    _shieldFlash = Mathf.Min(1.0f, _shieldFlash + 0.55f);
                }
                _damageFlash = Mathf.Min(1.0f, _damageFlash + 0.55f);
                _camShake = Mathf.Max(_camShake, 0.38f);
                _audio.PlayHit(0.95f, 0.06f);
                SpawnSparkBurst(hitPos, _sparkCrimsonMat, 12);
            }

            if (_playerHp <= 0f)
            {
                KillLocalPlayer(_localCurrPos);
            }
        }

        private void KillLocalPlayer(Vector3 pos)
        {
            _playerShield = 0f;
            _playerHp = 0f;
            _playerDead = true;
            _matchSpeed = false;
            _missileLockTargetId = 0UL;
            _missileLockProgress = 0f;
            _missileIsLocked = false;
            _missileBeepTimer = 0f;
            _localSmoothedVel = Vector3.zero;
            _playerRespawnTimer = RespawnDelay;
            _deaths++;
            LogTelemetryEvent($"Hull destroyed (deaths={_deaths})");
            _camShake = Mathf.Max(_camShake, 0.70f);
            _damageFlash = 1.0f;
            _audio.PlayExplosion(1.0f, 0.04f);
            SpawnExplosion(pos);
        }

        private void SpawnSparkBurst(Vector3 pos, Material mat, int count)
        {
            for (int i = 0; i < count; i++)
            {
                GameObject p = CreateMeshObject("Spark", _fxRoot, mat);
                p.transform.position = pos;
                p.transform.rotation = UnityEngine.Random.rotation;
                float scale = UnityEngine.Random.Range(0.14f, 0.30f);
                p.transform.localScale = Vector3.one * scale;

                _particles.Add(new ParticlePiece
                {
                    Tf = p.transform,
                    Velocity = UnityEngine.Random.onUnitSphere * UnityEngine.Random.Range(16f, 44f),
                    Lifetime = UnityEngine.Random.Range(0.20f, 0.38f),
                    InitialScale = scale,
                    Expand = false,
                });
            }
        }

        private void SpawnExplosion(Vector3 pos)
        {
            // Core flash sphere/cube that rapidly expands + debris shrapnel + fireballs.
            GameObject core = CreateMeshObject("BlastCore", _fxRoot, _explosionCoreMat);
            core.transform.position = pos;
            core.transform.localScale = Vector3.one * 2.2f;
            _particles.Add(new ParticlePiece
            {
                Tf = core.transform,
                Velocity = Vector3.zero,
                Lifetime = 0.26f,
                InitialScale = 9.5f,
                Expand = true,
            });

            for (int i = 0; i < 36; i++)
            {
                Material mat = (i % 3 == 0) ? _explosionCoreMat : _explosionFireMat;
                GameObject p = CreateMeshObject("BlastEmber", _fxRoot, mat);
                p.transform.position = pos + UnityEngine.Random.insideUnitSphere * 1.2f;
                p.transform.rotation = UnityEngine.Random.rotation;
                float scale = UnityEngine.Random.Range(0.35f, 1.05f);
                p.transform.localScale = Vector3.one * scale;

                _particles.Add(new ParticlePiece
                {
                    Tf = p.transform,
                    Velocity = UnityEngine.Random.onUnitSphere * UnityEngine.Random.Range(14f, 62f),
                    Lifetime = UnityEngine.Random.Range(0.45f, 0.95f),
                    InitialScale = scale,
                    Expand = false,
                });
            }
        }

        private void UpdateParticles(float dt)
        {
            for (int i = _particles.Count - 1; i >= 0; i--)
            {
                ParticlePiece p = _particles[i];
                p.Age += dt;
                if (p.Age >= p.Lifetime || p.Tf == null)
                {
                    if (p.Tf != null)
                    {
                        Destroy(p.Tf.gameObject);
                    }
                    _particles.RemoveAt(i);
                    continue;
                }

                float t = p.Age / p.Lifetime;
                if (p.Expand)
                {
                    float s = Mathf.Lerp(1.8f, p.InitialScale, Mathf.Sqrt(t)) * (1f - t * 0.65f);
                    p.Tf.localScale = Vector3.one * Mathf.Max(s, 0.05f);
                }
                else
                {
                    p.Tf.position += p.Velocity * dt;
                    p.Velocity *= Mathf.Exp(-2.2f * dt);
                    p.Tf.localScale = Vector3.one * (p.InitialScale * (1f - t));
                }
            }
        }

        private void RebuildEnemyContacts()
        {
            _enemyContacts.Clear();
            if (_camera == null)
            {
                return;
            }

            if (_lockedTargetId != 0
                && (!_ships.TryGetValue(_lockedTargetId, out ShipVisual lockedVis)
                    || !lockedVis.ClientAlive
                    || !lockedVis.Root.activeInHierarchy))
            {
                _lockedTargetId = 0;
                _matchSpeed = false;
            }

            Vector3 camPos = _camera.transform.position;
            Vector3 camFwd = _camera.transform.forward;
            ulong bestReticleId = 0;
            float bestCos = 0.94f;

            foreach (KeyValuePair<ulong, ShipVisual> kv in _ships)
            {
                ShipVisual vis = kv.Value;
                if (vis.IsLocalPlayer || !vis.ClientAlive || !vis.Root.activeInHierarchy)
                {
                    continue;
                }

                Vector3 toVis = vis.CurrentPos - camPos;
                float dist = toVis.magnitude;
                if (dist > 0.01f)
                {
                    float cos = Vector3.Dot(camFwd, toVis / dist);
                    if (cos > bestCos)
                    {
                        bestCos = cos;
                        bestReticleId = vis.Id;
                    }
                }
            }

            ulong primaryId = _lockedTargetId != 0 ? _lockedTargetId : bestReticleId;

            foreach (KeyValuePair<ulong, ShipVisual> kv in _ships)
            {
                ShipVisual vis = kv.Value;
                if (vis.IsLocalPlayer || !vis.ClientAlive || !vis.Root.activeInHierarchy)
                {
                    continue;
                }

                _enemyContacts.Add(new EnemyContact
                {
                    Id = vis.Id,
                    Owner = vis.Owner,
                    Position = vis.CurrentPos,
                    Velocity = vis.Velocity,
                    Shield = vis.Shield,
                    MaxShield = EnemyMaxShield,
                    Hp = vis.Hp,
                    MaxHp = EnemyMaxHp,
                    IsBot = vis.IsLocalBot,
                    IsLocked = vis.Id == _lockedTargetId && _lockedTargetId != 0,
                    IsPrimary = vis.Id == primaryId && primaryId != 0,
                });
            }

            _enemyContacts.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        }

        private void HandleTargetHotkeys(bool inArena)
        {
            if (!inArena)
            {
                return;
            }

            if (Input.GetKeyDown(KeyCode.T))
            {
                if (_enemyContacts.Count == 0)
                {
                    _lockedTargetId = 0;
                    _matchSpeed = false;
                    _bannerText = "NO CONTACTS IN SCAN RANGE";
                    _bannerIsRepair = false;
                    _bannerTimer = 1.3f;
                    return;
                }

                Vector3 origin = _camera != null ? _camera.transform.position : _localCurrPos;
                Vector3 aimDir = _camera != null ? _camera.transform.forward : OwnForward;
                ulong picked = PickReticleTarget(origin, aimDir, _enemyContacts);
                if (picked != 0)
                {
                    _lockedTargetId = picked;
                    SyncContactLockFlags();
                    if (_ships.TryGetValue(picked, out ShipVisual vis))
                    {
                        float dist = Vector3.Distance(_localCurrPos, vis.CurrentPos);
                        _bannerText = $"TARGET LOCKED — #{vis.Owner} ({dist:F0}m)";
                        _bannerIsRepair = true;
                        _bannerTimer = 1.4f;
                    }
                }
            }
            else if (Input.GetKeyDown(KeyCode.Tab) && _enemyContacts.Count > 0)
            {
                int idx = -1;
                for (int i = 0; i < _enemyContacts.Count; i++)
                {
                    if (_enemyContacts[i].Id == _lockedTargetId)
                    {
                        idx = i;
                        break;
                    }
                }
                int next = (idx + 1) % _enemyContacts.Count;
                _lockedTargetId = _enemyContacts[next].Id;
                SyncContactLockFlags();
                float dist = Vector3.Distance(_localCurrPos, _enemyContacts[next].Position);
                _bannerText = $"TARGET LOCKED — #{_enemyContacts[next].Owner} ({dist:F0}m)";
                _bannerIsRepair = true;
                _bannerTimer = 1.4f;
            }
        }

        private void SyncContactLockFlags()
        {
            for (int i = 0; i < _enemyContacts.Count; i++)
            {
                EnemyContact c = _enemyContacts[i];
                c.IsLocked = c.Id == _lockedTargetId && _lockedTargetId != 0;
                c.IsPrimary = c.IsLocked;
                _enemyContacts[i] = c;
            }
        }

        private void UpdateCamera(float dt)
        {
            if (_camera == null)
            {
                return;
            }

            Vector3 shakeOffset = _camShake > 0.001f
                ? UnityEngine.Random.insideUnitSphere * (_camShake * 0.65f)
                : Vector3.zero;

            if (_client.IsConnected && _hasLocalPos)
            {
                Quaternion headingRot = _shipRotation;
                Quaternion hullRot = OwnRotation;
                float speedNorm = Mathf.Clamp01(LocalSpeed / 220f);

                if (_cockpitCamera)
                {
                    Vector3 fwd = hullRot * Vector3.forward;
                    Vector3 up = hullRot * Vector3.up;
                    _camera.transform.position = _localCurrPos + up * 0.42f + fwd * 0.85f + shakeOffset * 0.25f;
                    _camera.transform.rotation = hullRot;
                    float targetFov = 66f + speedNorm * 7.5f + (IsBoosting ? 4f : 0f);
                    _camera.fieldOfView = Mathf.Lerp(_camera.fieldOfView, targetFov, 1f - Mathf.Exp(-8f * dt));
                }
                else
                {
                    Vector3 fwd = headingRot * Vector3.forward;
                    Vector3 up = headingRot * Vector3.up;
                    Vector3 right = headingRot * Vector3.right;
                    float thrustNorm = Mathf.Max(speedNorm, Mathf.Clamp01(EffectiveThrottle));
                    float pullback = thrustNorm * 2.4f + (IsBoosting ? 1.5f : 0f);
                    float lateral = _lastStrafeX * 0.55f + Mathf.Sin(_turnBankDeg * Mathf.Deg2Rad) * 1.35f;
                    Vector3 desiredPos = _localCurrPos - fwd * (9.8f + pullback) + right * lateral + up * 2.8f + shakeOffset;
                    _camera.transform.position = Vector3.Lerp(
                        _camera.transform.position,
                        desiredPos,
                        1f - Mathf.Exp(-14f * dt));

                    Vector3 camUp = Quaternion.AngleAxis(_turnBankDeg * 0.30f, fwd) * up;
                    Quaternion desiredRot = Quaternion.LookRotation(
                        (_localCurrPos + fwd * 36f + up * 1.1f) - _camera.transform.position,
                        camUp);
                    _camera.transform.rotation = Quaternion.Slerp(
                        _camera.transform.rotation,
                        desiredRot,
                        1f - Mathf.Exp(-14f * dt));

                    float targetFov = 58f + thrustNorm * 8.5f + (IsBoosting ? 4.5f : 0f);
                    _camera.fieldOfView = Mathf.Lerp(_camera.fieldOfView, targetFov, 1f - Mathf.Exp(-8f * dt));
                }
            }
            else
            {
                float t = Time.time * 0.06f;
                _camera.transform.position = new Vector3(Mathf.Sin(t) * 210f, 62f, Mathf.Cos(t) * 210f);
                _camera.transform.LookAt(new Vector3(0f, 12f, 260f));
                _camera.fieldOfView = 60f;
            }
        }

        private void OnDestroy()
        {
            Application.deepLinkActivated -= OnDeepLinkActivated;

            foreach (KeyValuePair<ulong, ShipVisual> kv in _ships)
            {
                if (kv.Value.ShieldFillMat != null)
                {
                    Destroy(kv.Value.ShieldFillMat);
                }
                if (kv.Value.HpFillMat != null)
                {
                    Destroy(kv.Value.HpFillMat);
                }
                if (kv.Value.Root != null)
                {
                    Destroy(kv.Value.Root);
                }
            }
            _ships.Clear();
            ClearActiveMissiles();

            if (_serverGhostObj != null)
            {
                Destroy(_serverGhostObj);
                _serverGhostObj = null;
            }
            if (_aoiRingObj != null)
            {
                Destroy(_aoiRingObj);
                _aoiRingObj = null;
            }
            if (_sharedConeMesh != null)
            {
                Destroy(_sharedConeMesh);
                _sharedConeMesh = null;
            }

            DestroyMaterial(ref _plumePlayerMat);
            DestroyMaterial(ref _plumeBotMat);
            DestroyMaterial(ref _plumeRemoteMat);
            DestroyMaterial(ref _laserPlayerMat);
            DestroyMaterial(ref _laserOverdriveMat);
            DestroyMaterial(ref _laserBotMat);
            DestroyMaterial(ref _laserSheathPlayerMat);
            DestroyMaterial(ref _laserSheathOverdriveMat);
            DestroyMaterial(ref _laserSheathBotMat);
            DestroyMaterial(ref _sparkCyanMat);
            DestroyMaterial(ref _sparkEmeraldMat);
            DestroyMaterial(ref _sparkGoldMat);
            DestroyMaterial(ref _sparkCrimsonMat);
            DestroyMaterial(ref _explosionFireMat);
            DestroyMaterial(ref _explosionCoreMat);
            DestroyMaterial(ref _missileBodyMat);
            DestroyMaterial(ref _missilePlumeMat);
            DestroyMaterial(ref _serverGhostMat);
            DestroyMaterial(ref _aoiRingMat);
            DestroyMaterial(ref _hpBackMat);
        }

        private static void DestroyMaterial(ref Material mat)
        {
            if (mat != null)
            {
                Destroy(mat);
                mat = null;
            }
        }
    }
}
