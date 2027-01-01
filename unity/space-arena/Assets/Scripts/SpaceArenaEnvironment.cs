using System.Collections.Generic;
using Popgun.Sdk;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Popgun.SpaceArena
{
    /// <summary>
    /// Builds the Space Arena backdrop (HDR deep-space skybox, lighting, celestials)
    /// and instantiates obstacle visuals/colliders dynamically from FastDL map data.
    /// </summary>
    public sealed class SpaceArenaEnvironment : MonoBehaviour
    {
        // Sun & Gas Giant directions converted from server (-Z forward) to Unity (+Z forward).
        private static readonly Vector3 SunDirection = new Vector3(0.433f, 0.156f, 0.888f).normalized;
        private static readonly Vector3 PlanetDirection = new Vector3(-0.438f, 0.052f, 0.897f).normalized;
        private const float PlanetDistance = 8500f;
        private const float PlanetRadius = 1487.5f;
        private const float MoonOrbitRadius = 2928f;
        private const float MoonOrbitSpeed = (Mathf.PI * 2f) / 480f;

        private static readonly int SunDirId = Shader.PropertyToID("_SunDir");
        private static readonly int PlanetCenterId = Shader.PropertyToID("_PlanetCenter");
        private static readonly int PlanetRadiusId = Shader.PropertyToID("_PlanetRadius");
        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");

        public struct ObstacleSphere
        {
            public Vector3 Center;
            public float Radius;
        }

        private readonly List<ObstacleSphere> _obstacles = new List<ObstacleSphere>(64);

        private Transform _arenaRoot;
        private Transform _obstaclesRoot;
        private Transform _celestialAnchor;
        private Transform _planetNode;
        private Transform _moonNode;
        private Material _skyboxMat;
        private Material _planetMat;
        private Material _ringsMat;
        private Material _obstacleMat;
        private Mesh _ringPlaneMesh;
        private VolumeProfile _volumeProfile;
        private float _moonAngle = 0.85f;
        private float _collisionSfxCooldown;

        public IReadOnlyList<ObstacleSphere> Obstacles => _obstacles;
        public int ObstacleVisualCount => _obstaclesRoot != null ? _obstaclesRoot.childCount : 0;

        public void BuildArena()
        {
            ClearArena();

            _arenaRoot = new GameObject("OrbitalArena").transform;
            _arenaRoot.SetParent(transform, false);

            SetupSkyboxAndVolume();
            SetupLighting();
            BuildCelestials();
        }

        /// <summary>
        /// Replaces dynamic map obstacle spheres and visuals/colliders from server map obstacles.
        /// </summary>
        public void BuildMapObstacles(PopgunObstacle[] obstacles)
        {
            ClearMapObstacles();
            if (obstacles == null || obstacles.Length == 0)
            {
                return;
            }

            Transform parent = _arenaRoot != null ? _arenaRoot : transform;
            _obstaclesRoot = new GameObject("MapObstacles").transform;
            _obstaclesRoot.SetParent(parent, false);

            if (_obstacleMat == null)
            {
                _obstacleMat = MakeLitMaterial(new Color(0.42f, 0.44f, 0.48f), 0.12f, 0.18f);
                _obstacleMat.name = "SpaceArena_MapObstacle";
            }

            for (int i = 0; i < obstacles.Length; i++)
            {
                PopgunObstacle obs = obstacles[i];
                if (obs.Radius <= 0f)
                {
                    continue;
                }

                Vector3 center = PopgunCoords.ServerToUnityPosition(in obs);
                _obstacles.Add(new ObstacleSphere { Center = center, Radius = obs.Radius });

                var sphereGo = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                sphereGo.name = $"MapObstacle_{i}";
                sphereGo.transform.SetParent(_obstaclesRoot, false);
                sphereGo.transform.localPosition = center;
                sphereGo.transform.localScale = Vector3.one * (obs.Radius * 2f);

                var renderer = sphereGo.GetComponent<Renderer>();
                if (renderer != null)
                {
                    renderer.sharedMaterial = _obstacleMat;
                    renderer.shadowCastingMode = ShadowCastingMode.Off;
                    renderer.receiveShadows = false;
                }
            }
        }

        public void ClearMapObstacles()
        {
            if (_obstaclesRoot != null)
            {
                DestroySafe(_obstaclesRoot.gameObject);
                _obstaclesRoot = null;
            }

            _obstacles.Clear();
        }

        private void ClearArena()
        {
            ClearMapObstacles();

            if (_arenaRoot != null)
            {
                DestroySafe(_arenaRoot.gameObject);
                _arenaRoot = null;
            }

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
            DestroySafe(_obstacleMat);
            DestroySafe(_ringPlaneMesh);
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
            _collisionSfxCooldown = Mathf.Max(0f, _collisionSfxCooldown - dt);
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
            var sunGo = new GameObject("SunKeyLight");
            sunGo.transform.SetParent(_arenaRoot, false);
            sunGo.transform.rotation = Quaternion.LookRotation(-SunDirection, Vector3.up);
            var sun = sunGo.AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.color = new Color(1.0f, 0.953f, 0.839f);
            sun.intensity = 1.95f;
            sun.shadows = LightShadows.None;

            Vector3 rimFrom = new Vector3(-0.6f, 0.35f, -0.75f).normalized;
            var rimGo = new GameObject("NebulaRimLight");
            rimGo.transform.SetParent(_arenaRoot, false);
            rimGo.transform.rotation = Quaternion.LookRotation(-rimFrom, Vector3.up);
            var rim = rimGo.AddComponent<Light>();
            rim.type = LightType.Directional;
            rim.color = new Color(0.55f, 0.68f, 1.0f);
            rim.intensity = 0.42f;
            rim.shadows = LightShadows.None;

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

            Vector3 localOrbit = new Vector3(
                Mathf.Cos(_moonAngle) * MoonOrbitRadius,
                Mathf.Sin(_moonAngle) * MoonOrbitRadius * 0.28f,
                -Mathf.Sin(_moonAngle) * MoonOrbitRadius * 0.92f);
            _moonNode.localPosition = _planetNode.localPosition + localOrbit;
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
    }
}
