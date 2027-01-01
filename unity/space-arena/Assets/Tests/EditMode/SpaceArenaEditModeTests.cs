using System.Reflection;
using NUnit.Framework;
using Popgun.Sdk;
using UnityEditor;
using UnityEngine;

namespace Popgun.SpaceArena.Tests
{
    public sealed class SpaceArenaEditModeTests
    {
        private static readonly string[] AllModelKeys =
        {
            "viper_mk2",
            "crimson_raider",
            "cobalt_phantom",
            "ships/craft_cargoA",
            "ships/craft_miner",
            "ships/craft_racer",
            "ships/craft_speederA",
            "ships/craft_speederB",
            "ships/craft_speederC",
            "ships/craft_speederD",
            "arena/gate_complex",
            "arena/hangar_largeA",
            "arena/hangar_roundGlass",
            "arena/machine_generatorLarge",
            "arena/meteor",
            "arena/meteor_detailed",
            "arena/rock_crystalsLargeA",
            "arena/rock_crystalsLargeB",
            "arena/rock_largeA",
            "arena/satelliteDish_large",
            "arena/structure_detailed",
            "arena/turret_double",
        };

        private static readonly string[] AllSfxClipPaths =
        {
            "Audio/Sfx/explosionCrunch_000",
            "Audio/Sfx/explosionCrunch_002",
            "Audio/Sfx/forceField_000",
            "Audio/Sfx/impactMetal_000",
            "Audio/Sfx/impactMetal_002",
            "Audio/Sfx/laserLarge_000",
            "Audio/Sfx/laserLarge_001",
            "Audio/Sfx/laserLarge_002",
            "Audio/Sfx/laserSmall_000",
            "Audio/Sfx/laserSmall_001",
            "Audio/Sfx/laserSmall_002",
            "Audio/Sfx/lowFrequency_explosion_000",
            "Audio/Sfx/spaceEngineLow_000",
            "Audio/Sfx/spaceEngineSmall_000",
            "Audio/Sfx/thrusterFire_000",
        };

        [Test]
        public void All22GlbModels_ParseWithNonEmptyMeshesAndMaterials()
        {
            Assert.AreEqual(22, AllModelKeys.Length);

            foreach (string key in AllModelKeys)
            {
                GameObject instance = SpaceArenaGlbLoader.Instantiate(key);
                Assert.IsNotNull(instance, $"Failed to instantiate GLB model '{key}'");
                try
                {
                    MeshFilter[] filters = instance.GetComponentsInChildren<MeshFilter>(true);
                    Assert.IsNotEmpty(filters, $"Model '{key}' has no MeshFilters");

                    int totalVerts = 0;
                    int totalIndices = 0;
                    foreach (MeshFilter mf in filters)
                    {
                        Assert.IsNotNull(mf.sharedMesh, $"Null mesh on '{key}'");
                        totalVerts += mf.sharedMesh.vertexCount;
                        totalIndices += (int)mf.sharedMesh.GetIndexCount(0);
                    }

                    Assert.Greater(totalVerts, 0, $"Model '{key}' has zero vertices");
                    Assert.Greater(totalIndices, 0, $"Model '{key}' has zero triangle indices");
                }
                finally
                {
                    Object.DestroyImmediate(instance);
                }
            }

            // Verify double-prefix normalization ("Models/viper_mk2") resolves identically.
            GameObject prefixed = SpaceArenaGlbLoader.Instantiate("Models/viper_mk2");
            Assert.IsNotNull(prefixed);
            Object.DestroyImmediate(prefixed);
        }

        [Test]
        public void AllMusicAndSfxResources_LoadSuccessfully()
        {
            var host = new GameObject("AudioTestHost");
            try
            {
                var audio = host.AddComponent<SpaceArenaAudio>();
                audio.LoadAudioClips();
                Assert.AreEqual(5, audio.LoadedMusicCount, "Expected 1 menu + 4 gameplay CC0 MP3 tracks");
                Assert.AreEqual(12, audio.LoadedSfxCount, "Expected 12 one-shot Kenney OGG SFX clips");

                foreach (string sfxPath in AllSfxClipPaths)
                {
                    AudioClip clip = Resources.Load<AudioClip>(sfxPath);
                    Assert.IsNotNull(clip, $"Missing AudioClip resource '{sfxPath}'");
                    Assert.Greater(clip.length, 0.01f, $"Zero-length AudioClip '{sfxPath}'");
                }
            }
            finally
            {
                Object.DestroyImmediate(host);
            }
        }

        [Test]
        public void CustomUrpShadersAndLitTemplate_CompileWithoutErrors()
        {
            string[] shaderResources =
            {
                "Shaders/SpaceSkybox",
                "Shaders/GasGiant",
                "Shaders/PlanetRing",
            };

            foreach (string resPath in shaderResources)
            {
                Shader shader = Resources.Load<Shader>(resPath);
                Assert.IsNotNull(shader, $"Missing shader resource '{resPath}'");
                Assert.IsFalse(ShaderUtil.ShaderHasError(shader), $"Shader '{shader.name}' has compile errors");
            }

            Material litTemplate = Resources.Load<Material>("Materials/LitTemplate");
            Assert.IsNotNull(litTemplate, "Missing Resources/Materials/LitTemplate.mat");

            Material litTransparentTemplate = Resources.Load<Material>("Materials/LitTransparentTemplate");
            Assert.IsNotNull(litTransparentTemplate, "Missing Resources/Materials/LitTransparentTemplate.mat");

            Material unlitTemplate = Resources.Load<Material>("Materials/UnlitTemplate");
            Assert.IsNotNull(unlitTemplate, "Missing Resources/Materials/UnlitTemplate.mat");

            Material glColoredTemplate = Resources.Load<Material>("Materials/GlColoredTemplate");
            Assert.IsNotNull(glColoredTemplate, "Missing Resources/Materials/GlColoredTemplate.mat");
        }

        [Test]
        public void LaunchServerAddressParser_HandlesCliFlagsAndUrlSchemes()
        {
            Assert.IsTrue(SpaceArenaGame.TryParseLaunchServerAddress(
                new[] { "/Applications/PopGun Arena Unity.app/Contents/MacOS/PopGun Arena Unity", "--server", "10.0.0.5:7777" },
                string.Empty,
                out string cliAddr));
            Assert.AreEqual("10.0.0.5:7777", cliAddr);

            Assert.IsTrue(SpaceArenaGame.TryParseLaunchServerAddress(
                new[] { "app", "--server=play.popgun.gg:7780" },
                null,
                out string eqAddr));
            Assert.AreEqual("play.popgun.gg:7780", eqAddr);

            Assert.IsTrue(SpaceArenaGame.TryParseLaunchServerAddress(
                null,
                "popgun-unity://172.19.0.84:7777/join?mode=arena",
                out string unityUrlAddr));
            Assert.AreEqual("172.19.0.84:7777", unityUrlAddr);

            Assert.IsTrue(SpaceArenaGame.TryParseLaunchServerAddress(
                new[] { "app", "popgun://127.0.0.1:7777/" },
                string.Empty,
                out string legacyUrlAddr));
            Assert.AreEqual("127.0.0.1:7777", legacyUrlAddr);

            Assert.IsFalse(SpaceArenaGame.TryParseLaunchServerAddress(
                new[] { "app", "-psn_0_12345" },
                string.Empty,
                out _));
        }

        [Test]
        public void Environment_BuildMapObstacles_BuildsVisualsCollidersAndHasNoLegacyBuilders()
        {
            var root = new GameObject("EnvTestRoot");
            try
            {
                var env = root.AddComponent<SpaceArenaEnvironment>();
                env.BuildArena();

                Assert.AreEqual(0, env.Obstacles.Count, "BuildArena must not populate hardcoded obstacles");
                Assert.AreEqual(0, env.ObstacleVisualCount, "BuildArena must not spawn hardcoded obstacle visuals");

                var obstacles = new[]
                {
                    new PopgunObstacle { X = 120f, Y = 40f, Z = 250f, Radius = 25f },
                    new PopgunObstacle { X = -300f, Y = -20f, Z = -180f, Radius = 18f },
                    new PopgunObstacle { X = 0f, Y = 10f, Z = 500f, Radius = 30f },
                };
                env.BuildMapObstacles(obstacles);

                Assert.AreEqual(obstacles.Length, env.Obstacles.Count, "Expected one obstacle entry per injected obstacle");
                Assert.AreEqual(obstacles.Length, env.ObstacleVisualCount, "Expected one visual per injected obstacle");

                Vector3 expectedPos = PopgunCoords.ServerToUnityPosition(obstacles[2]);
                bool hit = env.RaycastObstacle(
                    expectedPos + new Vector3(0f, 0f, -80f),
                    expectedPos + new Vector3(0f, 0f, 80f),
                    out Vector3 hitPoint);
                Assert.IsTrue(hit, "Segment piercing injected obstacle must be blocked");
                Assert.Less(hitPoint.z, expectedPos.z);

                bool clearHit = env.RaycastObstacle(
                    new Vector3(0f, 0f, -50f),
                    new Vector3(0f, 0f, 50f),
                    out _);
                Assert.IsFalse(clearHit, "Open corridor should not hit an injected obstacle");

                env.BuildMapObstacles(new[] { obstacles[0] });
                Assert.AreEqual(1, env.Obstacles.Count, "Rebuilding map obstacles should replace previous set");
                Assert.AreEqual(1, env.ObstacleVisualCount, "Rebuilding map obstacles should replace previous visuals");

                const BindingFlags allMembers = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                string[] removedLegacyMethods =
                {
                    "BuildOrbitalStation",
                    "BuildSouthOutpost",
                    "BuildOverdriveGates",
                    "BuildRepairBeacons",
                    "BuildAsteroidField",
                    "AddAuthoritativeFallbackObstacles",
                    "CheckPlayerTriggers",
                };
                foreach (string methodName in removedLegacyMethods)
                {
                    Assert.IsNull(
                        typeof(SpaceArenaEnvironment).GetMethod(methodName, allMembers),
                        $"Legacy method {methodName} must be removed");
                }
            }
            finally
            {
                Object.DestroyImmediate(root);
            }
        }

        [Test]
        public void CombatAndFlightMath_BehavesAccurately()
        {
            // ClosestPointOnSegment: grazing laser hit vs wide miss.
            Vector3 segA = new Vector3(0f, 0f, 0f);
            Vector3 segB = new Vector3(0f, 0f, 100f);
            Vector3 shipPos = new Vector3(3.5f, 0f, 62f);
            Vector3 closest = SpaceArenaGame.ClosestPointOnSegment(shipPos, segA, segB);
            Assert.AreEqual(0f, closest.x, 1e-4f);
            Assert.AreEqual(62f, closest.z, 1e-4f);
            Assert.Less(Vector3.Distance(shipPos, closest), 5.4f);

            // Virtual Joystick deadzone & quadratic ramp.
            Assert.AreEqual(Vector2.zero, SpaceArenaGame.ComputeVJoyTurnInput(new Vector2(8f, -5f)));
            Vector2 fullRight = SpaceArenaGame.ComputeVJoyTurnInput(new Vector2(SpaceArenaGame.VJoyMaxRadius, 0f));
            Assert.AreEqual(1f, fullRight.x, 1e-4f);
            Assert.AreEqual(0f, fullRight.y, 1e-4f);

            // Off-screen target behind camera (+X right, +Y up, -Z behind) still points top-right on HUD, never inverted.
            Vector2 dirBehind = SpaceArenaHud.ComputeOffscreenDirection(new Vector3(40f, 30f, -120f));
            Assert.Greater(dirBehind.x, 0.5f);
            Assert.Less(dirBehind.y, -0.5f);

            // Fullscreen / Retina UI scale clamps at [1.0, 4.0] relative to 1280x720 reference.
            Assert.AreEqual(1.0f, SpaceArenaHud.ComputeUiScale(1280, 720), 1e-4f);
            Assert.AreEqual(1.5f, SpaceArenaHud.ComputeUiScale(1920, 1080), 1e-4f);
            Assert.Greater(SpaceArenaHud.ComputeUiScale(3456, 2234), 2.5f);

            // Continuous 360° barrel roll on A/D (and Q/E): holding D (-1) or A (+1) rolls past 360° without clamping,
            // and releasing auto-levels smoothly to the nearest 360° upright multiple.
            float rollRight = 0f;
            float rollLeft = 0f;
            for (int i = 0; i < 200; i++)
            {
                rollRight = SpaceArenaGame.StepShipRoll(rollRight, -1f, 0f, 0.016f);
                rollLeft = SpaceArenaGame.StepShipRoll(rollLeft, 1f, 0f, 0.016f);
            }
            Assert.Less(rollRight, -650f, "Holding D should continuously barrel-roll right past -360 degrees");
            Assert.Greater(rollLeft, 650f, "Holding A should continuously barrel-roll left past +360 degrees");

            float partialPastHalf = 220f;
            for (int i = 0; i < 90; i++)
            {
                partialPastHalf = SpaceArenaGame.StepShipRoll(partialPastHalf, 0f, 0f, 0.016f);
            }
            Assert.AreEqual(360f, partialPastHalf, 1.0f, "Releasing roll past 180° should auto-level to nearest 360° upright");

            // Energy Shield -> Hull damage depletion: Shield absorbs hits first, and only overflows into Hull once Shield == 0.
            float shd = 100f;
            float hull = 100f;
            SpaceArenaGame.ApplyShieldHullDamage(40f, ref shd, ref hull, out bool absorbed1, out bool broken1);
            Assert.IsTrue(absorbed1);
            Assert.IsFalse(broken1);
            Assert.AreEqual(60f, shd, 1e-4f);
            Assert.AreEqual(100f, hull, 1e-4f);

            SpaceArenaGame.ApplyShieldHullDamage(75f, ref shd, ref hull, out bool absorbed2, out bool broken2);
            Assert.IsTrue(absorbed2);
            Assert.IsTrue(broken2);
            Assert.AreEqual(0f, shd, 1e-4f);
            Assert.AreEqual(85f, hull, 1e-4f);

            SpaceArenaGame.ApplyShieldHullDamage(20f, ref shd, ref hull, out bool absorbed3, out bool broken3);
            Assert.IsFalse(absorbed3);
            Assert.IsFalse(broken3);
            Assert.AreEqual(0f, shd, 1e-4f);
            Assert.AreEqual(65f, hull, 1e-4f);

            // Reticle target selection picks enemy closest to forward bore-sight, switching cleanly when aiming at a new contact.
            var contacts = new[]
            {
                new SpaceArenaGame.EnemyContact { Id = 10UL, Position = new Vector3(90f, 0f, 180f) },
                new SpaceArenaGame.EnemyContact { Id = 20UL, Position = new Vector3(4f, 0f, 220f) },
            };
            ulong picked = SpaceArenaGame.PickReticleTarget(Vector3.zero, Vector3.forward, contacts);
            Assert.AreEqual(20UL, picked);

            // Closed-loop match speed throttle converges toward target speed against rules-space 250 m/s max_speed.
            float speedUp = SpaceArenaGame.ComputeMatchSpeedThrottle(200f, 100f);
            float cruiseHold = SpaceArenaGame.ComputeMatchSpeedThrottle(200f, 200f);
            float slowDown = SpaceArenaGame.ComputeMatchSpeedThrottle(120f, 240f);
            Assert.Greater(speedUp, cruiseHold);
            Assert.AreEqual(200f / SpaceArenaGame.SimMaxCruiseSpeed, cruiseHold, 1e-3f);
            Assert.Less(slowDown, cruiseHold);
        }

        [Test]
        public void ShieldReconciliation_PreventsPhantomRegenReset_AndPreservesRealServerHits()
        {
            // Fast dogfight shield recovery constants: <= 2.0s delay and >= 25/s recharge.
            Assert.LessOrEqual(SpaceArenaGame.ShieldRegenDelay, 2.0f);
            Assert.GreaterOrEqual(SpaceArenaGame.ShieldRegenRate, 25.0f);

            // Case 1: Client shield is at 40 (recovering after visual laser hits), server shield drops 100 -> 88.
            // Server shield (88) is still ABOVE client shield (40), so net uncredited drop MUST be 0 (no regen timer reset!).
            float pending1 = 0f;
            float drop1 = SpaceArenaGame.ComputeUncreditedServerDamage(
                prevServerShield: 100f,
                currServerShield: 88f,
                prevServerHull: 100f,
                currServerHull: 100f,
                clientShield: 40f,
                clientHull: 100f,
                ref pending1);
            Assert.AreEqual(0f, drop1, 1e-4f);

            // Case 2: Client took 12 visual damage (clientShield = 88, pending = 12), server hitscan drops 100 -> 75 (rawDrop = 25).
            // Credited 12 leaves 13 uncredited, matching client excess (88 - 75 = 13), so client reconciles cleanly to 75 without double damage.
            float pending2 = 12f;
            float drop2 = SpaceArenaGame.ComputeUncreditedServerDamage(
                prevServerShield: 100f,
                currServerShield: 75f,
                prevServerHull: 100f,
                currServerHull: 100f,
                clientShield: 88f,
                clientHull: 100f,
                ref pending2);
            Assert.AreEqual(0f, pending2, 1e-4f);
            Assert.AreEqual(13f, drop2, 1e-4f);

            // Case 3: Client hull is 70 from an earlier visual hit while client shield regenerated to 100;
            // server asteroid collision drops server shield 100 -> 60 (server hull 100). Per-pool excess still applies full 40 shield hit.
            float pending3 = 0f;
            float drop3 = SpaceArenaGame.ComputeUncreditedServerDamage(
                prevServerShield: 100f,
                currServerShield: 60f,
                prevServerHull: 100f,
                currServerHull: 100f,
                clientShield: 100f,
                clientHull: 70f,
                ref pending3);
            Assert.AreEqual(40f, drop3, 1e-4f);
        }

        [Test]
        public void AirplaneTurnBankAndArcFlight_BanksIntoTurnAndCarvesCurvedArc()
        {
            // Moderate mouse deflection (50% radius) gives responsive turn input (> 0.30) instead of sluggish pure-quadratic 0.25.
            float midX = SpaceArenaGame.VJoyDeadzone + 0.5f * (SpaceArenaGame.VJoyMaxRadius - SpaceArenaGame.VJoyDeadzone);
            Vector2 midTurn = SpaceArenaGame.ComputeVJoyTurnInput(new Vector2(midX, 0f));
            Assert.Greater(midTurn.x, 0.30f);

            // Manual A/D roll is cleanly decoupled from mouse yaw so steady turns do not double-bank.
            float manualRollOnly = SpaceArenaGame.StepShipRoll(0f, 0f, 1.0f, 0.016f);
            Assert.AreEqual(0f, manualRollOnly, 1e-4f);

            // Right mouse turn (+X) banks right wing DOWN (negative Z roll in Unity); left turn (-X) banks left wing DOWN (+Z).
            float bankRight = 0f;
            float bankLeft = 0f;
            for (int i = 0; i < 35; i++)
            {
                bankRight = SpaceArenaGame.StepAirplaneTurnBank(bankRight, 0.85f, 0.016f);
                bankLeft = SpaceArenaGame.StepAirplaneTurnBank(bankLeft, -0.85f, 0.016f);
            }
            Assert.Less(bankRight, -30f, "Steering right should visibly bank right wing down");
            Assert.Greater(bankLeft, 30f, "Steering left should visibly bank left wing down");

            // Centering mouse smoothly returns airplane bank to level (0°).
            for (int i = 0; i < 60; i++)
            {
                bankRight = SpaceArenaGame.StepAirplaneTurnBank(bankRight, 0f, 0.016f);
            }
            Assert.AreEqual(0f, bankRight, 0.75f);

            // Banked right turn (bank < 0) even from idle throttle (baseForwardCmd == 0) automatically engages forward arc thrust (+Z)
            // AND inward centripetal carve (+X right) so the ship flies along a curved airplane arc instead of spinning in place.
            Vector3 arcRight = SpaceArenaGame.ComputeAirplaneArcMove(
                Quaternion.identity,
                baseForwardCmd: 0f,
                strafeX: 0f,
                strafeY: 0f,
                turnBankDeg: -34f,
                suppressAutoThrust: false,
                out float effThrottle);
            Assert.Greater(effThrottle, 0.45f, "Banked mouse turn should engage forward arc thrust");
            Assert.Greater(arcRight.z, 0.40f, "Arc flight must carry the ship forward through the turn");
            Assert.Greater(arcRight.x, 0.06f, "Right bank must carve inward (+X) into the turn");

            // Holding brake/reverse suppresses auto-arc forward thrust.
            Vector3 brakedArc = SpaceArenaGame.ComputeAirplaneArcMove(
                Quaternion.identity,
                baseForwardCmd: 0f,
                strafeX: 0f,
                strafeY: 0f,
                turnBankDeg: -34f,
                suppressAutoThrust: true,
                out float brakedThrottle);
            Assert.AreEqual(0f, brakedThrottle, 1e-4f);
            Assert.AreEqual(0f, brakedArc.z, 1e-4f);
        }

        [Test]
        public void SixDofLoops_FlyFullInsideAndInvertedOutsideLoopsWithoutClamping()
        {
            const float dt = 0.02f;
            const float noseUpPitchRate = -90f; // Unity +X right-hand rule: negative X-angle pitches nose up (+Y)
            const float noseDownPitchRate = 90f;

            // 1. Inside loop (pulling nose up continuously through +90° vertical, inverted top, -90° dive, back to level +Z)
            Quaternion rot = Quaternion.identity;
            for (int i = 0; i < 50; i++)
            {
                rot = SpaceArenaGame.StepFlightRotation(rot, 0f, noseUpPitchRate, 0f, dt);
            }
            Vector3 fwdVerticalUp = rot * Vector3.forward;
            Assert.Greater(fwdVerticalUp.y, 0.98f, "Nose must pitch straight up (+Y) with zero 80-degree clamp");

            for (int i = 0; i < 50; i++)
            {
                rot = SpaceArenaGame.StepFlightRotation(rot, 0f, noseUpPitchRate, 0f, dt);
            }
            Vector3 fwdInvertedTop = rot * Vector3.forward;
            Vector3 upInvertedTop = rot * Vector3.up;
            Assert.Less(fwdInvertedTop.z, -0.98f, "At top of inside loop (180°), nose points backward (-Z)");
            Assert.Less(upInvertedTop.y, -0.98f, "At top of inside loop (180°), ship is cleanly inverted (-Y up) without gimbal flip");

            for (int i = 0; i < 100; i++)
            {
                rot = SpaceArenaGame.StepFlightRotation(rot, 0f, noseUpPitchRate, 0f, dt);
            }
            Assert.Greater((rot * Vector3.forward).z, 0.98f, "Completing 360° inside loop returns smoothly to +Z forward");
            Assert.Greater((rot * Vector3.up).y, 0.98f, "Completing 360° inside loop returns upright (+Y up)");

            // 2. Outside / inverted loop (pushing nose down continuously through -90° vertical dive and inverted bottom)
            Quaternion outRot = Quaternion.identity;
            for (int i = 0; i < 50; i++)
            {
                outRot = SpaceArenaGame.StepFlightRotation(outRot, 0f, noseDownPitchRate, 0f, dt);
            }
            Assert.Less((outRot * Vector3.forward).y, -0.98f, "Nose must pitch straight down (-Y) without clamping");

            for (int i = 0; i < 50; i++)
            {
                outRot = SpaceArenaGame.StepFlightRotation(outRot, 0f, noseDownPitchRate, 0f, dt);
            }
            Assert.Less((outRot * Vector3.forward).z, -0.98f, "At bottom of outside loop, nose points -Z");
            Assert.Less((outRot * Vector3.up).y, -0.98f, "At bottom of outside loop, ship is inverted (-Y up)");

            // 3. Q/E permanent 6DoF roll rotates the local pitch plane in 3D space
            Quaternion rolled = SpaceArenaGame.StepFlightRotation(Quaternion.identity, 0f, 0f, 90f, 0.5f);
            Assert.AreNotEqual(0f, (rolled * Vector3.up).x, "Q/E roll must permanently rotate the 6DoF local up axis");

            // 4. Vertical pitch deflection engages maneuver auto-thrust so loops carry momentum from 0% manual throttle
            Vector3 loopMove = SpaceArenaGame.ComputeAirplaneArcMove(
                rot,
                baseForwardCmd: 0f,
                strafeX: 0f,
                strafeY: 0f,
                turnBankDeg: 0f,
                pitchRateDegPerSec: 68f,
                suppressAutoThrust: false,
                out float loopThrottle);
            Assert.Greater(loopThrottle, 0.45f, "Vertical loop pitch must engage maneuver auto-thrust");
            Assert.Greater(loopMove.magnitude, 0.45f);
        }

        [Test]
        public void HomingMissiles_AspectSeekerLockAndProportionalPursuit_MatchFreeSpace2Model()
        {
            var enemies = new[]
            {
                new SpaceArenaGame.EnemyContact
                {
                    Id = 101UL,
                    Position = new Vector3(0f, 0f, 320f), // dead ahead within 20° cone & 400m range
                    Hp = 100f,
                },
                new SpaceArenaGame.EnemyContact
                {
                    Id = 202UL,
                    Position = new Vector3(260f, 0f, 100f), // outside 20° seeker cone
                    Hp = 100f,
                },
            };

            ulong cand = SpaceArenaGame.PickSeekerCandidate(Vector3.zero, Vector3.forward, 0UL, enemies);
            Assert.AreEqual(101UL, cand, "Seeker must pick contact inside 20-degree cone and 400m range");

            // Accumulate >= 1.4s of aspect lock -> acquires full lock cleanly
            ulong lockId = 0UL;
            float prog = 0f;
            bool locked = false;
            bool justLockedEver = false;
            for (int i = 0; i < 75; i++)
            {
                SpaceArenaGame.StepMissileLock(cand, canLock: true, 0.02f, ref lockId, ref prog, ref locked, out bool justNow);
                justLockedEver |= justNow;
            }
            Assert.IsTrue(locked, "Holding target in cone >= 1.4s must acquire missile lock");
            Assert.IsTrue(justLockedEver, "Lock acquisition must fire justAcquired edge trigger once");
            Assert.AreEqual(1f, prog, 1e-4f);

            // Losing cone decays lock at 1.8/s instead of snapping to zero immediately
            SpaceArenaGame.StepMissileLock(0UL, canLock: true, 0.20f, ref lockId, ref prog, ref locked, out _);
            Assert.AreEqual(101UL, lockId, "Target ID stays latched while lock progress decays");
            Assert.Greater(prog, 0.60f);
            Assert.IsFalse(locked);

            // Proportional pursuit homing turns smoothly toward off-axis target capped by MissileTurnRateRad * dt
            Vector3 dir0 = Vector3.forward;
            Vector3 targetOffAxis = new Vector3(80f, 30f, 100f);
            Vector3 dir1 = SpaceArenaGame.StepHomingDirection(dir0, targetOffAxis, SpaceArenaGame.MissileTurnRateRad, 0.05f);
            float stepAngleRad = Mathf.Acos(Mathf.Clamp(Vector3.Dot(dir0, dir1), -1f, 1f));
            Assert.LessOrEqual(stepAngleRad, SpaceArenaGame.MissileTurnRateRad * 0.05f + 1e-3f);
            Assert.Greater(Vector3.Dot(dir1, targetOffAxis.normalized), Vector3.Dot(dir0, targetOffAxis.normalized));

            // Boost launch separation: stationary ship launches at 220 m/s; 400 m/s boost launches at 465 m/s (+65 m/s ahead of nose)
            Assert.AreEqual(SpaceArenaGame.MissileSpeed, SpaceArenaGame.ComputeMissileLaunchSpeed(0f), 1e-3f);
            Assert.AreEqual(465f, SpaceArenaGame.ComputeMissileLaunchSpeed(400f), 1e-3f);

            // Optical 20° seeker cone HUD projection tracks live vertical FOV
            float r60 = SpaceArenaHud.ComputeSeekerConeRadius(720f, 60f);
            float r71 = SpaceArenaHud.ComputeSeekerConeRadius(720f, 71f);
            Assert.Greater(r60, 220f);
            Assert.Less(r60, 235f);
            Assert.Less(r71, r60, "Wider boost FOV shrinks projected 20-degree cone radius on screen");
        }

        [Test]
        public void GodotParity_FourShipClassesMenuLabelsAndProceduralMissileSfx()
        {
            Assert.AreEqual(4, SpaceArenaGame.PlayerShipKeys.Length);
            Assert.AreEqual(4, SpaceArenaGame.PlayerShipLabels.Length);
            Assert.AreEqual("Viper Mk III (Fighter)", SpaceArenaGame.PlayerShipLabels[0]);
            Assert.AreEqual("Nova (Interceptor)", SpaceArenaGame.PlayerShipLabels[1]);
            Assert.AreEqual("Wraith (Stealth)", SpaceArenaGame.PlayerShipLabels[2]);
            Assert.AreEqual("Bastion (Gunship)", SpaceArenaGame.PlayerShipLabels[3]);

            CollectionAssert.AreEqual(new[] { "Easy", "Normal", "Hard" }, SpaceArenaHud.DifficultyLabels);
            CollectionAssert.AreEqual(new[] { "Windowed", "Maximized", "Fullscreen", "Borderless" }, SpaceArenaHud.WindowModeLabels);
            CollectionAssert.AreEqual(new[] { "1280x720", "1600x900", "1920x1080", "2560x1440" }, SpaceArenaHud.ResolutionLabels);

            var host = new GameObject("ParityAudioTestHost");
            try
            {
                var audio = host.AddComponent<SpaceArenaAudio>();
                audio.LoadAudioClips();
                audio.BuildProceduralMissileSfx();
                Assert.AreEqual(12, audio.LoadedSfxCount);
                Assert.AreEqual(4, audio.ProceduralSfxCount);
            }
            finally
            {
                Object.DestroyImmediate(host);
            }
        }
    }
}
