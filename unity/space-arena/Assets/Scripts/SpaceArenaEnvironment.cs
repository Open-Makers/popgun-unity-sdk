using System;
using System.Collections.Generic;
using Popgun.Sdk;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Popgun.SpaceArena
{
    /// <summary>
    /// Builds the 6 km PopGun Space Arena matching the Godot reference demo:
    /// - Procedural HDR deep-space skybox, blazing sun, ringed gas giant, and orbiting moon
    /// - Sun key + Nebula rim + Deep-space fill directional lights + URP Global Volume (ACES + Bloom)
    /// - North Orbital Relay Station, South Deep-Space Outpost, 5 East Overdrive Jump Gates,
    ///   3 Repair Energy Beacons, and 16 spinning cover asteroids matching <c>rules-space</c>
    /// - Solid-obstacle collision detection, laser raycasting, and trigger pickups
    /// </summary>
    public sealed class SpaceArenaEnvironment : MonoBehaviour
    {
        public const float ArenaWarnRadius = 2750f;
        public const float ArenaBoundaryRadius = 3000f;
        private const float GateTriggerRadius = 22f;
        private const float GateCooldownSecs = 10f;
        private const float BeaconTriggerRadius = 20f;
        private const float BeaconCooldownSecs = 15f;

        // Sun & Gas Giant directions converted from Godot (-Z forward) to Unity (+Z forward).
        private static readonly Vector3 SunDirection = new Vector3(0.433f, 0.156f, 0.888f).normalized;
        private static readonly Vector3 PlanetDirection = new Vector3(-0.438f, 0.052f, 0.897f).normalized;
        private const float PlanetDistance = 8500f;
        private const float PlanetRadius = 1487.5f; // Exact 0.175 angular radius matching Godot (882 / 5040)
        private const float MoonOrbitRadius = 2928f;
        private const float MoonOrbitSpeed = (Mathf.PI * 2f) / 480f;

        private static readonly int SunDirId = Shader.PropertyToID("_SunDir");
        private static readonly int PlanetCenterId = Shader.PropertyToID("_PlanetCenter");
        private static readonly int PlanetRadiusId = Shader.PropertyToID("_PlanetRadius");
        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        private static readonly int EmissionColorId = Shader.PropertyToID("_EmissionColor");

        public struct ObstacleSphere
        {
            public Vector3 Center;
            public float Radius;
            public bool IsStation;
        }

        private sealed class SpinningAsteroid
        {
            public Transform Node;
            public Vector3 Axis;
            public float SpeedDegPerSec;
        }

        private sealed class OverdriveGateState
        {
            public Vector3 Position;
            public Material RingMaterial;
            public float Cooldown;
        }

        private sealed class RepairBeaconState
        {
            public Vector3 Position;
            public Transform Node;
            public Material CoreMaterial;
            public float Cooldown;
        }

        private readonly List<ObstacleSphere> _obstacles = new List<ObstacleSphere>(40);
        private readonly List<SpinningAsteroid> _asteroids = new List<SpinningAsteroid>(20);
        private readonly List<Transform> _stationRotators = new List<Transform>(4);
        private readonly List<OverdriveGateState> _gates = new List<OverdriveGateState>(6);
        private readonly List<RepairBeaconState> _beacons = new List<RepairBeaconState>(4);

        private Transform _arenaRoot;
        private Transform _celestialAnchor;
        private Transform _planetNode;
        private Transform _moonNode;
        private Material _skyboxMat;
        private Material _planetMat;
        private Material _ringsMat;
        private Mesh _ringPlaneMesh;
        private Mesh _gateTorusMesh;
        private VolumeProfile _volumeProfile;
        private float _moonAngle = 0.85f;
        private float _pulseTime;
        private float _collisionSfxCooldown;

        public IReadOnlyList<ObstacleSphere> Obstacles => _obstacles;

        public void BuildArena()
        {
            ClearArena();

            _arenaRoot = new GameObject("OrbitalArena").transform;
            _arenaRoot.SetParent(transform, false);

            SetupSkyboxAndVolume();
            SetupLighting();
            BuildCelestials();
            LoadObstacleSpheres();
            BuildOrbitalStation();
            BuildSouthOutpost();
            BuildOverdriveGates();
            BuildRepairBeacons();
            BuildAsteroidField();
        }

        private void ClearArena()
        {
            if (_arenaRoot != null)
            {
                if (Application.isPlaying)
                {
                    Destroy(_arenaRoot.gameObject);
                }
                else
                {
                    DestroyImmediate(_arenaRoot.gameObject);
                }
                _arenaRoot = null;
            }

            _obstacles.Clear();
            _asteroids.Clear();
            _stationRotators.Clear();
            _gates.Clear();
            _beacons.Clear();
            _celestialAnchor = null;
            _planetNode = null;
            _moonNode = null;
            _collisionSfxCooldown = 0f;
        }

        private void OnDestroy()
        {
            DestroySafe(_skyboxMat);
            DestroySafe(_planetMat);
            DestroySafe(_ringsMat);
            DestroySafe(_ringPlaneMesh);
            DestroySafe(_gateTorusMesh);
            DestroySafe(_volumeProfile);
        }

        private static void DestroySafe(UnityEngine.Object obj)
        {
            if (obj == null)
            {
                return;
            }

            if (Application.isPlaying)
            {
                Destroy(obj);
            }
            else
            {
                DestroyImmediate(obj);
            }
        }

        private void Update()
        {
            float dt = Time.deltaTime;
            _pulseTime += dt;
            _collisionSfxCooldown = Mathf.Max(0f, _collisionSfxCooldown - dt);

            for (int i = 0; i < _asteroids.Count; i++)
            {
                SpinningAsteroid a = _asteroids[i];
                if (a.Node != null)
                {
                    a.Node.Rotate(a.Axis, a.SpeedDegPerSec * dt, Space.Self);
                }
            }

            for (int i = 0; i < _stationRotators.Count; i++)
            {
                if (_stationRotators[i] != null)
                {
                    // Godot +Y rotation (0.18 rad/s) maps to -Y in Unity left-handed space.
                    _stationRotators[i].Rotate(Vector3.up, -0.18f * Mathf.Rad2Deg * dt, Space.Self);
                }
            }

            for (int i = 0; i < _gates.Count; i++)
            {
                OverdriveGateState g = _gates[i];
                g.Cooldown = Mathf.Max(0f, g.Cooldown - dt);
                if (g.RingMaterial == null)
                {
                    continue;
                }

                if (g.Cooldown > 0f)
                {
                    SetEmissiveTint(
                        g.RingMaterial,
                        new Color(0.95f, 0.45f, 0.12f, 0.45f),
                        new Color(0.95f, 0.40f, 0.10f) * 0.8f);
                }
                else
                {
                    float pulse = 1.9f + 0.55f * Mathf.Sin(_pulseTime * 3.4f);
                    SetEmissiveTint(
                        g.RingMaterial,
                        new Color(0.15f, 0.92f, 1.0f, 0.85f),
                        new Color(0.15f, 0.90f, 1.0f) * pulse);
                }
            }

            for (int i = 0; i < _beacons.Count; i++)
            {
                RepairBeaconState b = _beacons[i];
                b.Cooldown = Mathf.Max(0f, b.Cooldown - dt);
                if (b.Node != null)
                {
                    b.Node.Rotate(Vector3.up, -0.55f * Mathf.Rad2Deg * dt, Space.Self);
                }

                if (b.CoreMaterial == null)
                {
                    continue;
                }

                if (b.Cooldown > 0f)
                {
                    SetEmissiveTint(
                        b.CoreMaterial,
                        new Color(0.35f, 0.45f, 0.45f, 0.45f),
                        new Color(0.25f, 0.35f, 0.35f) * 0.5f);
                }
                else
                {
                    float pulse = 2.0f + 0.65f * Mathf.Sin(_pulseTime * 4.2f);
                    SetEmissiveTint(
                        b.CoreMaterial,
                        new Color(0.18f, 1.0f, 0.58f, 0.90f),
                        new Color(0.15f, 1.0f, 0.55f) * pulse);
                }
            }

            _moonAngle = Mathf.Repeat(_moonAngle + MoonOrbitSpeed * dt, Mathf.PI * 2f);
            UpdateMoonPosition();
        }

        public void SyncBackdropToCamera(Transform cameraTransform)
        {
            if (_celestialAnchor == null || cameraTransform == null)
            {
                return;
            }

            _celestialAnchor.position = cameraTransform.position;
            if (_ringsMat != null && _planetNode != null)
            {
                _ringsMat.SetVector(PlanetCenterId, _planetNode.position);
            }
        }

        private void LateUpdate()
        {
            Camera cam = Camera.main;
            if (cam != null)
            {
                SyncBackdropToCamera(cam.transform);
            }
        }

        /// <summary>
        /// Checks whether the ship bounced off any solid arena obstacle.
        /// Returns estimated impact speed (&gt; 0) once per bounce, or 0 if none.
        /// </summary>
        public float CheckCollisionImpact(Vector3 pos, Vector3 prevVel, Vector3 currVel)
        {
            if (_collisionSfxCooldown > 0f)
            {
                return 0f;
            }

            for (int i = 0; i < _obstacles.Count; i++)
            {
                ObstacleSphere obs = _obstacles[i];
                float contactR = obs.Radius + 11f;
                Vector3 offset = pos - obs.Center;
                if (offset.sqrMagnitude > contactR * contactR || offset.sqrMagnitude < 1e-6f)
                {
                    continue;
                }

                Vector3 normal = offset.normalized;
                float vnPrev = Vector3.Dot(prevVel, normal);
                float dvn = Vector3.Dot(currVel - prevVel, normal);
                if (dvn > 8f || vnPrev < -8f)
                {
                    return Mathf.Max(-vnPrev, dvn * 0.85f);
                }
            }

            return 0f;
        }

        public bool IsNearObstacle(Vector3 pos)
        {
            for (int i = 0; i < _obstacles.Count; i++)
            {
                ObstacleSphere obs = _obstacles[i];
                float r = obs.Radius + 14f;
                if ((pos - obs.Center).sqrMagnitude <= r * r)
                {
                    return true;
                }
            }

            return false;
        }

        public bool TryConsumeCollisionSfx()
        {
            if (_collisionSfxCooldown > 0f)
            {
                return false;
            }

            _collisionSfxCooldown = 0.28f;
            return true;
        }

        /// <summary>
        /// Segment-sphere intersection against all solid arena obstacles.
        /// Returns true and the earliest contact point if blocked.
        /// </summary>
        public bool RaycastObstacle(Vector3 fromPos, Vector3 toPos, out Vector3 hitPoint)
        {
            Vector3 ab = toPos - fromPos;
            float aLenSq = ab.sqrMagnitude;
            float bestT = 2f;

            for (int i = 0; i < _obstacles.Count; i++)
            {
                ObstacleSphere obs = _obstacles[i];
                float rSq = obs.Radius * obs.Radius;
                Vector3 oc = fromPos - obs.Center;
                if (oc.sqrMagnitude <= rSq)
                {
                    hitPoint = fromPos;
                    return true;
                }

                if (aLenSq <= 1e-8f)
                {
                    continue;
                }

                float halfB = Vector3.Dot(oc, ab);
                float c = oc.sqrMagnitude - rSq;
                float disc = halfB * halfB - aLenSq * c;
                if (disc < 0f)
                {
                    continue;
                }

                float t = (-halfB - Mathf.Sqrt(disc)) / aLenSq;
                if (t >= 0f && t <= 1f && t < bestT)
                {
                    bestT = t;
                }
            }

            if (bestT <= 1f)
            {
                hitPoint = fromPos + ab * bestT;
                return true;
            }

            hitPoint = default;
            return false;
        }

        /// <summary>
        /// Checks whether the player flew through a ready Overdrive Gate or Repair Beacon.
        /// </summary>
        public void CheckPlayerTriggers(Vector3 playerPos, out bool triggeredOverdrive, out bool triggeredRepair)
        {
            triggeredOverdrive = false;
            triggeredRepair = false;

            for (int i = 0; i < _gates.Count; i++)
            {
                OverdriveGateState g = _gates[i];
                if (g.Cooldown <= 0f && (playerPos - g.Position).sqrMagnitude <= GateTriggerRadius * GateTriggerRadius)
                {
                    g.Cooldown = GateCooldownSecs;
                    triggeredOverdrive = true;
                    break;
                }
            }

            for (int i = 0; i < _beacons.Count; i++)
            {
                RepairBeaconState b = _beacons[i];
                if (b.Cooldown <= 0f && (playerPos - b.Position).sqrMagnitude <= BeaconTriggerRadius * BeaconTriggerRadius)
                {
                    b.Cooldown = BeaconCooldownSecs;
                    triggeredRepair = true;
                    break;
                }
            }
        }

        private void SetupSkyboxAndVolume()
        {
            Shader skyShader = LoadCustomShader("Shaders/SpaceSkybox", "Popgun/SpaceSkybox");
            if (skyShader != null)
            {
                DestroySafe(_skyboxMat);
                _skyboxMat = new Material(skyShader) { name = "SpaceArena_Skybox" };
                _skyboxMat.SetVector(SunDirId, new Vector4(SunDirection.x, SunDirection.y, SunDirection.z, 0f));
                RenderSettings.skybox = _skyboxMat;
            }

            RenderSettings.ambientMode = AmbientMode.Flat;
            RenderSettings.ambientLight = new Color(0.18f, 0.22f, 0.34f) * 0.65f;

            var volumeGo = new GameObject("GlobalPostProcessVolume");
            volumeGo.transform.SetParent(_arenaRoot, false);
            var volume = volumeGo.AddComponent<Volume>();
            volume.isGlobal = true;
            volume.priority = 10f;

            DestroySafe(_volumeProfile);
            _volumeProfile = ScriptableObject.CreateInstance<VolumeProfile>();
            _volumeProfile.name = "SpaceArena_VolumeProfile";

            Bloom bloom = _volumeProfile.Add<Bloom>(true);
            bloom.threshold.Override(0.98f);
            bloom.intensity.Override(0.85f);
            bloom.scatter.Override(0.65f);

            Tonemapping tonemapping = _volumeProfile.Add<Tonemapping>(true);
            tonemapping.mode.Override(TonemappingMode.ACES);

            ColorAdjustments colorAdj = _volumeProfile.Add<ColorAdjustments>(true);
            colorAdj.postExposure.Override(-0.12f);
            colorAdj.contrast.Override(8f);

            volume.sharedProfile = _volumeProfile;
        }

        private void SetupLighting()
        {
            // Primary warm sun directional light shining FROM SunDirection toward arena origin.
            var sunGo = new GameObject("SunKeyLight");
            sunGo.transform.SetParent(_arenaRoot, false);
            sunGo.transform.rotation = Quaternion.LookRotation(-SunDirection, Vector3.up);
            var sun = sunGo.AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.color = new Color(1.0f, 0.953f, 0.839f);
            sun.intensity = 1.95f;
            sun.shadows = LightShadows.None;

            // Cool nebula rim light from opposite side (Godot (-0.6, 0.35, 0.75) -> Unity (-0.6, 0.35, -0.75)).
            Vector3 rimFrom = new Vector3(-0.6f, 0.35f, -0.75f).normalized;
            var rimGo = new GameObject("NebulaRimLight");
            rimGo.transform.SetParent(_arenaRoot, false);
            rimGo.transform.rotation = Quaternion.LookRotation(-rimFrom, Vector3.up);
            var rim = rimGo.AddComponent<Light>();
            rim.type = LightType.Directional;
            rim.color = new Color(0.55f, 0.68f, 1.0f);
            rim.intensity = 0.42f;
            rim.shadows = LightShadows.None;

            // Subtle violet bounce fill from below so ship/station undersides stay legible.
            Vector3 fillFrom = new Vector3(0.1f, -0.8f, -0.4f).normalized;
            var fillGo = new GameObject("DeepSpaceFill");
            fillGo.transform.SetParent(_arenaRoot, false);
            fillGo.transform.rotation = Quaternion.LookRotation(-fillFrom, Vector3.up);
            var fill = fillGo.AddComponent<Light>();
            fill.type = LightType.Directional;
            fill.color = new Color(0.42f, 0.24f, 0.56f);
            fill.intensity = 0.20f;
            fill.shadows = LightShadows.None;
        }

        private void BuildCelestials()
        {
            _celestialAnchor = new GameObject("CelestialAnchor").transform;
            _celestialAnchor.SetParent(_arenaRoot, false);

            Vector3 planetOffset = PlanetDirection * PlanetDistance;
            Quaternion planetTilt = Quaternion.Euler(-13f, 0f, 19f);

            var planetGo = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            planetGo.name = "GasGiant";
            DestroyCollider(planetGo);
            _planetNode = planetGo.transform;
            _planetNode.SetParent(_celestialAnchor, false);
            _planetNode.localPosition = planetOffset;
            _planetNode.localRotation = planetTilt;
            _planetNode.localScale = Vector3.one * (PlanetRadius * 2f);

            var planetRenderer = planetGo.GetComponent<Renderer>();
            planetRenderer.shadowCastingMode = ShadowCastingMode.Off;
            planetRenderer.receiveShadows = false;

            Shader planetShader = LoadCustomShader("Shaders/GasGiant", "Popgun/GasGiant");
            if (planetShader != null)
            {
                DestroySafe(_planetMat);
                _planetMat = new Material(planetShader) { name = "SpaceArena_GasGiant" };
                _planetMat.SetVector(SunDirId, new Vector4(SunDirection.x, SunDirection.y, SunDirection.z, 0f));
                planetRenderer.sharedMaterial = _planetMat;
            }

            // Planetary rings (XZ plane quad matching Godot PlaneMesh size = PlanetRadius * 1.92 * 2)
            float ringHalf = PlanetRadius * 1.92f;
            if (_ringPlaneMesh == null)
            {
                _ringPlaneMesh = BuildXZQuadMesh(ringHalf);
            }

            var ringsGo = new GameObject("GasGiantRings");
            ringsGo.transform.SetParent(_celestialAnchor, false);
            ringsGo.transform.localPosition = planetOffset;
            ringsGo.transform.localRotation = planetTilt;
            ringsGo.AddComponent<MeshFilter>().sharedMesh = _ringPlaneMesh;
            var ringsRenderer = ringsGo.AddComponent<MeshRenderer>();
            ringsRenderer.shadowCastingMode = ShadowCastingMode.Off;
            ringsRenderer.receiveShadows = false;

            Shader ringsShader = LoadCustomShader("Shaders/PlanetRing", "Popgun/PlanetRing");
            if (ringsShader != null)
            {
                DestroySafe(_ringsMat);
                _ringsMat = new Material(ringsShader) { name = "SpaceArena_PlanetRing" };
                _ringsMat.SetVector(SunDirId, new Vector4(SunDirection.x, SunDirection.y, SunDirection.z, 0f));
                _ringsMat.SetVector(PlanetCenterId, _planetNode.position);
                _ringsMat.SetFloat(PlanetRadiusId, PlanetRadius);
                ringsRenderer.sharedMaterial = _ringsMat;
            }

            // Orbiting rocky moon
            float moonRadius = PlanetRadius * 0.075f;
            var moonGo = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            moonGo.name = "GasGiantMoon";
            DestroyCollider(moonGo);
            _moonNode = moonGo.transform;
            _moonNode.SetParent(_celestialAnchor, false);
            _moonNode.localScale = Vector3.one * (moonRadius * 2f);
            var moonRenderer = moonGo.GetComponent<Renderer>();
            moonRenderer.shadowCastingMode = ShadowCastingMode.Off;
            moonRenderer.receiveShadows = false;
            moonRenderer.sharedMaterial = MakeLitMaterial(new Color(0.56f, 0.58f, 0.66f), 0.05f, 0.12f);

            UpdateMoonPosition();
        }

        private void UpdateMoonPosition()
        {
            if (_moonNode == null || _planetNode == null)
            {
                return;
            }

            // Z-flipped from Godot's (cos * R, sin * 0.28R, sin * 0.92R).
            Vector3 localOrbit = new Vector3(
                Mathf.Cos(_moonAngle) * MoonOrbitRadius,
                Mathf.Sin(_moonAngle) * MoonOrbitRadius * 0.28f,
                -Mathf.Sin(_moonAngle) * MoonOrbitRadius * 0.92f);
            _moonNode.localPosition = _planetNode.localPosition + localOrbit;
        }

        private void LoadObstacleSpheres()
        {
            _obstacles.Clear();
            try
            {
                PopgunObstacle[] native = PopgunClient.GetSpaceObstacles();
                if (native != null && native.Length > 0)
                {
                    for (int i = 0; i < native.Length; i++)
                    {
                        PopgunObstacle o = native[i];
                        _obstacles.Add(new ObstacleSphere
                        {
                            Center = PopgunCoords.ServerToUnityPosition(in o),
                            Radius = o.Radius,
                            IsStation = o.Kind == 0,
                        });
                    }
                    return;
                }
            }
            catch (DllNotFoundException)
            {
                // Fallback to the exact 35 authoritative spheres when running managed-only tests.
            }

            AddAuthoritativeFallbackObstacles();
        }

        private void AddAuthoritativeFallbackObstacles()
        {
            // Exact match with crates/rules-space/src/lib.rs::default_arena_obstacles() (Z negated for Unity).
            AddFallbackSphere(0f, 180f, 1850f, 42f, true);
            AddFallbackSphere(-62f, 184f, 1850f, 28f, true);
            AddFallbackSphere(62f, 184f, 1850f, 28f, true);
            AddFallbackSphere(0f, 224f, 1850f, 16f, true);

            AddFallbackSphere(120f, -160f, -1780f, 36f, true);
            AddFallbackSphere(120f, -118f, -1780f, 16f, true);

            AddFallbackSphere(-420f, 110f, 1520f, 9f, true);
            AddFallbackSphere(420f, 110f, 1520f, 9f, true);
            AddFallbackSphere(-260f, -110f, -1520f, 9f, true);

            float[] gateZ = { -1100f, -550f, 0f, 550f, 1100f };
            for (int i = 0; i < gateZ.Length; i++)
            {
                AddFallbackSphere(1134f, -6f, gateZ[i], 6.5f, false);
                AddFallbackSphere(1166f, -6f, gateZ[i], 6.5f, false);
            }

            for (int i = 0; i < AsteroidSpecs.Length; i++)
            {
                AsteroidSpec a = AsteroidSpecs[i];
                AddFallbackSphere(a.UnityPos.x, a.UnityPos.y, a.UnityPos.z, a.Radius, false);
            }
        }

        private void AddFallbackSphere(float x, float y, float z, float r, bool station)
        {
            _obstacles.Add(new ObstacleSphere
            {
                Center = new Vector3(x, y, z),
                Radius = r,
                IsStation = station,
            });
        }

        private void BuildOrbitalStation()
        {
            // Server (0, 180, -1850) -> Unity (0, 180, +1850)
            var station = new GameObject("OrbitalRelayStation").transform;
            station.SetParent(_arenaRoot, false);
            station.localPosition = new Vector3(0f, 180f, 1850f);

            AddArenaProp(station, "arena/hangar_roundGlass", Vector3.zero, 26f, Vector3.zero);
            AddArenaProp(station, "arena/hangar_largeA", new Vector3(-62f, 4f, 0f), 22f, new Vector3(0f, -90f, 0f));
            AddArenaProp(station, "arena/hangar_largeA", new Vector3(62f, 4f, 0f), 22f, new Vector3(0f, 90f, 0f));
            AddArenaProp(station, "arena/structure_detailed", new Vector3(0f, 34f, 0f), 22f, Vector3.zero);
            AddArenaProp(station, "arena/turret_double", new Vector3(-44f, 26f, -20f), 18f, Vector3.zero);
            AddArenaProp(station, "arena/turret_double", new Vector3(44f, 26f, -20f), 18f, Vector3.zero);

            var rotator = new GameObject("StationDishRotator").transform;
            rotator.SetParent(station, false);
            rotator.localPosition = new Vector3(0f, 56f, 0f);
            AddArenaProp(rotator, "arena/satelliteDish_large", Vector3.zero, 24f, Vector3.zero);
            _stationRotators.Add(rotator);

            AddBeaconPointLight(station, new Vector3(0f, 42f, -25f), new Color(0.28f, 0.85f, 1.0f), 320f, 8f);
        }

        private void BuildSouthOutpost()
        {
            // Server (120, -160, +1780) -> Unity (120, -160, -1780)
            var outpost = new GameObject("SouthResearchOutpost").transform;
            outpost.SetParent(_arenaRoot, false);
            outpost.localPosition = new Vector3(120f, -160f, -1780f);

            AddArenaProp(outpost, "arena/hangar_roundGlass", Vector3.zero, 23f, new Vector3(0f, -180f, 0f));
            AddArenaProp(outpost, "arena/structure_detailed", new Vector3(0f, 32f, 0f), 20f, new Vector3(0f, -45f, 0f));
            AddArenaProp(outpost, "arena/turret_double", new Vector3(-30f, 20f, 18f), 16f, new Vector3(0f, -180f, 0f));
            AddArenaProp(outpost, "arena/turret_double", new Vector3(30f, 20f, 18f), 16f, new Vector3(0f, -180f, 0f));

            var rotator = new GameObject("OutpostDishRotator").transform;
            rotator.SetParent(outpost, false);
            rotator.localPosition = new Vector3(0f, 52f, 0f);
            AddArenaProp(rotator, "arena/satelliteDish_large", Vector3.zero, 22f, Vector3.zero);
            _stationRotators.Add(rotator);

            AddBeaconPointLight(outpost, new Vector3(0f, 38f, 24f), new Color(1.0f, 0.65f, 0.25f), 320f, 8f);
        }

        private void BuildOverdriveGates()
        {
            if (_gateTorusMesh == null)
            {
                _gateTorusMesh = BuildTorusMesh(13.9f, 0.9f, 28, 12);
            }

            float[] gateZ = { -1100f, -550f, 0f, 550f, 1100f };
            for (int i = 0; i < gateZ.Length; i++)
            {
                Vector3 pos = new Vector3(1150f, 0f, gateZ[i]);
                var root = new GameObject($"OverdriveGate_{i}").transform;
                root.SetParent(_arenaRoot, false);
                root.localPosition = pos;

                AddArenaProp(root, "arena/gate_complex", new Vector3(0f, -15f, 0f), 30f, Vector3.zero);

                Material ringMat = MakeTransparentEmissiveMaterial(
                    new Color(0.15f, 0.92f, 1.0f, 0.85f),
                    new Color(0.15f, 0.90f, 1.0f) * 2.1f);

                var ringGo = new GameObject("EnergyPortalRing");
                ringGo.transform.SetParent(root, false);
                ringGo.AddComponent<MeshFilter>().sharedMesh = _gateTorusMesh;
                var mr = ringGo.AddComponent<MeshRenderer>();
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;
                mr.sharedMaterial = ringMat;

                _gates.Add(new OverdriveGateState
                {
                    Position = pos,
                    RingMaterial = ringMat,
                    Cooldown = 0f,
                });
            }
        }

        private void BuildRepairBeacons()
        {
            Vector3[] positions =
            {
                new Vector3(-420f, 110f, 1520f),
                new Vector3(420f, 110f, 1520f),
                new Vector3(-260f, -110f, -1520f),
            };

            for (int i = 0; i < positions.Length; i++)
            {
                var root = new GameObject($"RepairBeacon_{i}").transform;
                root.SetParent(_arenaRoot, false);
                root.localPosition = positions[i];

                AddArenaProp(root, "arena/machine_generatorLarge", new Vector3(0f, -5f, 0f), 11f, Vector3.zero);
                AddArenaProp(root, "arena/satelliteDish_large", new Vector3(0f, 4f, 0f), 9f, Vector3.zero);

                Material coreMat = MakeTransparentEmissiveMaterial(
                    new Color(0.18f, 1.0f, 0.58f, 0.90f),
                    new Color(0.15f, 1.0f, 0.55f) * 2.2f);

                var coreGo = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                coreGo.name = "RepairCore";
                DestroyCollider(coreGo);
                coreGo.transform.SetParent(root, false);
                coreGo.transform.localPosition = new Vector3(0f, 12f, 0f);
                coreGo.transform.localScale = Vector3.one * 8.4f;
                var mr = coreGo.GetComponent<Renderer>();
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;
                mr.sharedMaterial = coreMat;

                _beacons.Add(new RepairBeaconState
                {
                    Position = positions[i],
                    Node = root,
                    CoreMaterial = coreMat,
                    Cooldown = 0f,
                });
            }
        }

        private readonly struct AsteroidSpec
        {
            public readonly Vector3 UnityPos;
            public readonly float Radius;
            public readonly string ModelPath;

            public AsteroidSpec(float serverX, float serverY, float serverZ, float radius, string modelPath)
            {
                UnityPos = new Vector3(serverX, serverY, -serverZ);
                Radius = radius;
                ModelPath = modelPath;
            }
        }

        // Exact 16 asteroids from Godot space_arena.gd & crates/rules-space/src/lib.rs.
        private static readonly AsteroidSpec[] AsteroidSpecs =
        {
            new AsteroidSpec(-980f, 120f, -960f, 26f, "arena/meteor_detailed"),
            new AsteroidSpec(-1480f, -140f, -1120f, 32f, "arena/rock_crystalsLargeA"),
            new AsteroidSpec(-1120f, -90f, -340f, 28f, "arena/meteor"),
            new AsteroidSpec(-1680f, 210f, -480f, 34f, "arena/rock_largeA"),
            new AsteroidSpec(-960f, 260f, 260f, 25f, "arena/rock_crystalsLargeB"),
            new AsteroidSpec(-1460f, -240f, 220f, 36f, "arena/meteor_detailed"),
            new AsteroidSpec(-2060f, 40f, 80f, 38f, "arena/rock_largeA"),
            new AsteroidSpec(-1180f, 90f, 860f, 30f, "arena/rock_crystalsLargeB"),
            new AsteroidSpec(-1740f, -160f, 780f, 35f, "arena/meteor"),
            new AsteroidSpec(-1360f, 310f, 1340f, 29f, "arena/rock_crystalsLargeA"),
            new AsteroidSpec(-860f, -280f, 1180f, 27f, "arena/meteor_detailed"),
            new AsteroidSpec(-2140f, -80f, -680f, 34f, "arena/rock_largeA"),
            new AsteroidSpec(1550f, 260f, -1450f, 34f, "arena/rock_crystalsLargeA"),
            new AsteroidSpec(1950f, -180f, -650f, 36f, "arena/meteor_detailed"),
            new AsteroidSpec(1650f, -240f, 1350f, 35f, "arena/rock_largeA"),
            new AsteroidSpec(950f, 320f, 1650f, 30f, "arena/rock_crystalsLargeB"),
        };

        private void BuildAsteroidField()
        {
            var beltRoot = new GameObject("AsteroidField").transform;
            beltRoot.SetParent(_arenaRoot, false);

            var rng = new System.Random(42421337);
            for (int i = 0; i < AsteroidSpecs.Length; i++)
            {
                AsteroidSpec spec = AsteroidSpecs[i];
                float scale = spec.Radius * 1.45f;
                Vector3 rot = new Vector3(
                    NextRange(rng, 0f, 360f),
                    NextRange(rng, 0f, 360f),
                    NextRange(rng, 0f, 360f));

                GameObject node = AddArenaProp(beltRoot, spec.ModelPath, spec.UnityPos, scale, rot);
                if (node == null)
                {
                    continue;
                }

                Vector3 axis = new Vector3(
                    NextRange(rng, -1f, 1f),
                    NextRange(rng, -1f, 1f),
                    NextRange(rng, -1f, 1f));
                if (axis.sqrMagnitude < 0.01f)
                {
                    axis = Vector3.up;
                }
                else
                {
                    axis.Normalize();
                }

                _asteroids.Add(new SpinningAsteroid
                {
                    Node = node.transform,
                    Axis = axis,
                    SpeedDegPerSec = NextRange(rng, 0.04f, 0.16f) * Mathf.Rad2Deg,
                });
            }
        }

        private static float NextRange(System.Random rng, float min, float max)
        {
            return min + (float)rng.NextDouble() * (max - min);
        }

        private static GameObject AddArenaProp(
            Transform parent,
            string modelResourcePath,
            Vector3 localPos,
            float uniformScale,
            Vector3 localEulerDeg)
        {
            GameObject go = SpaceArenaGlbLoader.Instantiate(modelResourcePath, centerChildren: true);
            if (go == null)
            {
                return null;
            }

            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPos;
            go.transform.localScale = Vector3.one * uniformScale;
            go.transform.localRotation = Quaternion.Euler(localEulerDeg);
            return go;
        }

        private static void AddBeaconPointLight(Transform parent, Vector3 localPos, Color color, float range, float intensity)
        {
            var go = new GameObject("StationBeaconLight");
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPos;
            var light = go.AddComponent<Light>();
            light.type = LightType.Point;
            light.color = color;
            light.range = range;
            light.intensity = intensity;
            light.shadows = LightShadows.None;
        }

        private static Shader LoadCustomShader(string resourcePath, string shaderName)
        {
            Shader s = Resources.Load<Shader>(resourcePath);
            if (s != null)
            {
                return s;
            }

            return Shader.Find(shaderName);
        }

        private static Material MakeLitMaterial(Color color, float metallic, float smoothness)
        {
            Material template = Resources.Load<Material>("Materials/LitTemplate");
            Shader shader = template != null
                ? template.shader
                : (Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard"));
            var mat = template != null ? new Material(template) : new Material(shader);
            mat.color = color;
            if (mat.HasProperty(BaseColorId))
            {
                mat.SetColor(BaseColorId, color);
            }
            if (mat.HasProperty("_Metallic"))
            {
                mat.SetFloat("_Metallic", metallic);
            }
            if (mat.HasProperty("_Smoothness"))
            {
                mat.SetFloat("_Smoothness", smoothness);
            }
            return mat;
        }

        private static Material MakeTransparentEmissiveMaterial(Color baseColor, Color hdrEmission)
        {
            Material transTemplate = Resources.Load<Material>("Materials/LitTransparentTemplate");
            Material mat = transTemplate != null
                ? new Material(transTemplate)
                : MakeLitMaterial(baseColor, 0.1f, 0.65f);
            if (mat.HasProperty("_Surface"))
            {
                mat.SetFloat("_Surface", 1f);
                mat.SetFloat("_Blend", 0f);
                mat.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
                mat.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
                mat.SetInt("_ZWrite", 0);
                mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                mat.SetOverrideTag("RenderType", "Transparent");
                mat.renderQueue = (int)RenderQueue.Transparent;
            }

            SetEmissiveTint(mat, baseColor, hdrEmission);
            return mat;
        }

        private static void SetEmissiveTint(Material mat, Color baseColor, Color hdrEmission)
        {
            mat.color = baseColor;
            if (mat.HasProperty(BaseColorId))
            {
                mat.SetColor(BaseColorId, baseColor);
            }
            if (mat.HasProperty(EmissionColorId))
            {
                mat.EnableKeyword("_EMISSION");
                mat.SetColor(EmissionColorId, hdrEmission);
            }
        }

        private static void DestroyCollider(GameObject go)
        {
            Collider col = go.GetComponent<Collider>();
            if (col != null)
            {
                DestroySafe(col);
            }
        }

        private static Mesh BuildXZQuadMesh(float halfExtent)
        {
            var mesh = new Mesh { name = "PlanetRingQuad" };
            mesh.vertices = new[]
            {
                new Vector3(-halfExtent, 0f, -halfExtent),
                new Vector3(halfExtent, 0f, -halfExtent),
                new Vector3(halfExtent, 0f, halfExtent),
                new Vector3(-halfExtent, 0f, halfExtent),
            };
            mesh.uv = new[]
            {
                new Vector2(0f, 0f),
                new Vector2(1f, 0f),
                new Vector2(1f, 1f),
                new Vector2(0f, 1f),
            };
            mesh.normals = new[] { Vector3.up, Vector3.up, Vector3.up, Vector3.up };
            mesh.triangles = new[] { 0, 2, 1, 0, 3, 2 };
            mesh.RecalculateBounds();
            return mesh;
        }

        /// <summary>
        /// Builds a torus ring in the XY plane (opening faces ±Z so ships flying along the East jump lane pass through).
        /// </summary>
        private static Mesh BuildTorusMesh(float majorRadius, float tubeRadius, int majorSegments, int tubeSegments)
        {
            int vertCount = (majorSegments + 1) * (tubeSegments + 1);
            var vertices = new Vector3[vertCount];
            var normals = new Vector3[vertCount];
            var uvs = new Vector2[vertCount];
            var indices = new int[majorSegments * tubeSegments * 6];

            int v = 0;
            for (int i = 0; i <= majorSegments; i++)
            {
                float u = (i / (float)majorSegments) * Mathf.PI * 2f;
                float cu = Mathf.Cos(u);
                float su = Mathf.Sin(u);
                Vector3 center = new Vector3(cu * majorRadius, su * majorRadius, 0f);
                Vector3 radial = new Vector3(cu, su, 0f);

                for (int j = 0; j <= tubeSegments; j++)
                {
                    float w = (j / (float)tubeSegments) * Mathf.PI * 2f;
                    float cw = Mathf.Cos(w);
                    float sw = Mathf.Sin(w);
                    Vector3 n = radial * cw + Vector3.forward * sw;
                    vertices[v] = center + n * tubeRadius;
                    normals[v] = n;
                    uvs[v] = new Vector2(i / (float)majorSegments, j / (float)tubeSegments);
                    v++;
                }
            }

            int idx = 0;
            int ringStride = tubeSegments + 1;
            for (int i = 0; i < majorSegments; i++)
            {
                for (int j = 0; j < tubeSegments; j++)
                {
                    int a = i * ringStride + j;
                    int b = (i + 1) * ringStride + j;
                    int c = (i + 1) * ringStride + j + 1;
                    int d = i * ringStride + j + 1;
                    indices[idx++] = a;
                    indices[idx++] = b;
                    indices[idx++] = c;
                    indices[idx++] = a;
                    indices[idx++] = c;
                    indices[idx++] = d;
                }
            }

            var mesh = new Mesh { name = "GatePortalTorus" };
            mesh.vertices = vertices;
            mesh.normals = normals;
            mesh.uv = uvs;
            mesh.triangles = indices;
            mesh.RecalculateBounds();
            return mesh;
        }
    }
}
