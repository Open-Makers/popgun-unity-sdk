using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

namespace Popgun.SpaceArena
{
    /// <summary>
    /// Minimal zero-dependency glTF 2.0 binary (.glb) loader for embedded Kenney Space Kit
    /// and custom PopGun fighter assets stored as <see cref="TextAsset"/> (.glb.bytes) under Resources/Models/.
    /// Converts glTF right-handed (-Z forward) meshes and node hierarchies into Unity left-handed (+Z forward).
    /// </summary>
    public static class SpaceArenaGlbLoader
    {
        private const uint GlbMagic = 0x46546C67u; // "glTF"
        private const uint ChunkJson = 0x4E4F534Au; // "JSON"
        private const uint ChunkBin = 0x004E4942u;  // "BIN\0"

        private const int ComponentUnsignedByte = 5121;
        private const int ComponentUnsignedShort = 5123;
        private const int ComponentUnsignedInt = 5125;
        private const int ComponentFloat = 5126;

        [Serializable]
        private sealed class GltfRoot
        {
            public int scene;
            public GltfScene[] scenes;
            public GltfNode[] nodes;
            public GltfMesh[] meshes;
            public GltfMaterial[] materials;
            public GltfAccessor[] accessors;
            public GltfBufferView[] bufferViews;
            public string[] extensionsUsed;
        }

        [Serializable]
        private sealed class GltfScene
        {
            public int[] nodes;
        }

        [Serializable]
        private sealed class GltfNode
        {
            public string name;
            public int mesh = -1;
            public int[] children;
            public float[] translation;
            public float[] rotation;
            public float[] scale;
        }

        [Serializable]
        private sealed class GltfMesh
        {
            public string name;
            public GltfPrimitive[] primitives;
        }

        [Serializable]
        private sealed class GltfPrimitive
        {
            public GltfAttributes attributes;
            public int indices = -1;
            public int material = -1;
            public int mode = 4;
        }

        [Serializable]
        private sealed class GltfAttributes
        {
            public int POSITION = -1;
            public int NORMAL = -1;
            public int TEXCOORD_0 = -1;
        }

        [Serializable]
        private sealed class GltfMaterial
        {
            public string name;
            public GltfPbr pbrMetallicRoughness;
            public float[] emissiveFactor;
            public string alphaMode;
            public bool doubleSided;
            public GltfMaterialExtensions extensions;
        }

        [Serializable]
        private sealed class GltfPbr
        {
            public float[] baseColorFactor;
            public float metallicFactor = -1f;
            public float roughnessFactor = -1f;
        }

        [Serializable]
        private sealed class GltfMaterialExtensions
        {
            public GltfEmissiveStrength KHR_materials_emissive_strength;
        }

        [Serializable]
        private sealed class GltfEmissiveStrength
        {
            public float emissiveStrength = 1f;
        }

        [Serializable]
        private sealed class GltfAccessor
        {
            public int bufferView = -1;
            public int byteOffset;
            public int componentType;
            public int count;
            public string type;
        }

        [Serializable]
        private sealed class GltfBufferView
        {
            public int buffer;
            public int byteOffset;
            public int byteLength;
            public int byteStride;
        }

        private sealed class CachedModel
        {
            public GltfRoot Doc;
            public Mesh[] Meshes;
            public Material[] Materials;
            public Material DefaultMaterial;
        }

        private static readonly Dictionary<string, CachedModel> Cache = new Dictionary<string, CachedModel>();
        private static Shader _litShader;

        /// <summary>
        /// Instantiates a hierarchy of <see cref="MeshFilter"/> + <see cref="MeshRenderer"/> objects
        /// from <c>Resources/Models/{resourceKey}.glb</c>.
        /// </summary>
        /// <param name="resourceKey">Model key relative to <c>Models/</c>, e.g. <c>"viper_mk2"</c> or <c>"arena/gate_complex"</c>.</param>
        /// <param name="centerChildren">When true, zeroes immediate child local positions to clear Kenney Space Kit tile offsets while preserving sub-child doors/turrets.</param>
        public static GameObject Instantiate(string resourceKey, bool centerChildren = false)
        {
            if (string.IsNullOrEmpty(resourceKey))
            {
                return null;
            }

            CachedModel model = GetOrLoad(resourceKey);
            if (model == null || model.Doc == null || model.Doc.nodes == null)
            {
                return null;
            }

            GameObject root = new GameObject(resourceKey);
            int[] rootIndices = ResolveRootNodes(model.Doc);
            for (int i = 0; i < rootIndices.Length; i++)
            {
                int idx = rootIndices[i];
                if (idx >= 0 && idx < model.Doc.nodes.Length)
                {
                    BuildNodeRecursive(model, idx, root.transform);
                }
            }

            if (centerChildren)
            {
                foreach (Transform child in root.transform)
                {
                    child.localPosition = Vector3.zero;
                }
            }

            return root;
        }

        public static void ClearCache()
        {
            Cache.Clear();
        }

        private static CachedModel GetOrLoad(string resourceKey)
        {
            string normalized = resourceKey.StartsWith("Models/", StringComparison.OrdinalIgnoreCase)
                ? resourceKey.Substring("Models/".Length)
                : resourceKey;

            if (Cache.TryGetValue(normalized, out CachedModel cached))
            {
                return cached;
            }

            string withGlb = normalized.EndsWith(".glb", StringComparison.OrdinalIgnoreCase)
                ? "Models/" + normalized
                : "Models/" + normalized + ".glb";
            string withoutGlb = normalized.EndsWith(".glb", StringComparison.OrdinalIgnoreCase)
                ? "Models/" + normalized.Substring(0, normalized.Length - 4)
                : "Models/" + normalized;

            TextAsset asset = Resources.Load<TextAsset>(withGlb) ?? Resources.Load<TextAsset>(withoutGlb);
            if (asset == null)
            {
                Debug.LogWarning($"[SpaceArenaGlbLoader] Missing GLB TextAsset at Resources/{withGlb} (.bytes)");
                Cache[normalized] = null;
                return null;
            }

            CachedModel parsed = ParseGlb(normalized, asset.bytes);
            Cache[normalized] = parsed;
            return parsed;
        }

        private static CachedModel ParseGlb(string name, byte[] bytes)
        {
            if (bytes == null || bytes.Length < 20)
            {
                return null;
            }

            uint magic = BitConverter.ToUInt32(bytes, 0);
            uint version = BitConverter.ToUInt32(bytes, 4);
            if (magic != GlbMagic || version != 2u)
            {
                Debug.LogWarning($"[SpaceArenaGlbLoader] Invalid GLB header in {name}");
                return null;
            }

            string json = null;
            byte[] bin = null;
            int offset = 12;
            while (offset + 8 <= bytes.Length)
            {
                int chunkLen = (int)BitConverter.ToUInt32(bytes, offset);
                uint chunkType = BitConverter.ToUInt32(bytes, offset + 4);
                int dataStart = offset + 8;
                if (chunkLen < 0 || dataStart + chunkLen > bytes.Length)
                {
                    break;
                }

                if (chunkType == ChunkJson)
                {
                    json = Encoding.UTF8.GetString(bytes, dataStart, chunkLen);
                }
                else if (chunkType == ChunkBin)
                {
                    bin = new byte[chunkLen];
                    Buffer.BlockCopy(bytes, dataStart, bin, 0, chunkLen);
                }

                offset = dataStart + chunkLen;
            }

            if (string.IsNullOrEmpty(json))
            {
                return null;
            }

            GltfRoot doc = JsonUtility.FromJson<GltfRoot>(json);
            if (doc == null)
            {
                return null;
            }

            bool usesUnlitExtension = false;
            if (doc.extensionsUsed != null)
            {
                for (int i = 0; i < doc.extensionsUsed.Length; i++)
                {
                    if (doc.extensionsUsed[i] == "KHR_materials_unlit")
                    {
                        usesUnlitExtension = true;
                        break;
                    }
                }
            }

            CachedModel result = new CachedModel
            {
                Doc = doc,
                DefaultMaterial = BuildMaterial(null, usesUnlitExtension)
            };

            int matCount = doc.materials != null ? doc.materials.Length : 0;
            result.Materials = new Material[matCount];
            for (int i = 0; i < matCount; i++)
            {
                result.Materials[i] = BuildMaterial(doc.materials[i], usesUnlitExtension);
            }

            int meshCount = doc.meshes != null ? doc.meshes.Length : 0;
            result.Meshes = new Mesh[meshCount];
            for (int i = 0; i < meshCount; i++)
            {
                result.Meshes[i] = BuildMesh(doc, bin, doc.meshes[i], $"{name}_mesh_{i}");
            }

            return result;
        }

        private static int[] ResolveRootNodes(GltfRoot doc)
        {
            if (doc.scenes != null && doc.scenes.Length > 0)
            {
                int sceneIdx = Mathf.Clamp(doc.scene, 0, doc.scenes.Length - 1);
                if (doc.scenes[sceneIdx] != null && doc.scenes[sceneIdx].nodes != null && doc.scenes[sceneIdx].nodes.Length > 0)
                {
                    return doc.scenes[sceneIdx].nodes;
                }
            }

            return doc.nodes != null && doc.nodes.Length > 0 ? new[] { 0 } : Array.Empty<int>();
        }

        private static void BuildNodeRecursive(CachedModel model, int nodeIdx, Transform parent)
        {
            GltfNode n = model.Doc.nodes[nodeIdx];
            GameObject go = new GameObject(string.IsNullOrEmpty(n.name) ? $"node_{nodeIdx}" : n.name);
            Transform tr = go.transform;
            tr.SetParent(parent, false);

            // Convert right-handed glTF (-Z forward) TRS to left-handed Unity (+Z forward) by flipping Z.
            if (n.translation != null && n.translation.Length >= 3)
            {
                tr.localPosition = new Vector3(n.translation[0], n.translation[1], -n.translation[2]);
            }

            if (n.rotation != null && n.rotation.Length >= 4)
            {
                tr.localRotation = new Quaternion(-n.rotation[0], -n.rotation[1], n.rotation[2], n.rotation[3]);
            }

            if (n.scale != null && n.scale.Length >= 3)
            {
                tr.localScale = new Vector3(n.scale[0], n.scale[1], n.scale[2]);
            }

            if (n.mesh >= 0 && model.Meshes != null && n.mesh < model.Meshes.Length && model.Meshes[n.mesh] != null)
            {
                GltfMesh gMesh = model.Doc.meshes[n.mesh];
                Mesh unityMesh = model.Meshes[n.mesh];

                MeshFilter mf = go.AddComponent<MeshFilter>();
                mf.sharedMesh = unityMesh;

                MeshRenderer mr = go.AddComponent<MeshRenderer>();
                int primCount = gMesh.primitives != null ? gMesh.primitives.Length : 0;
                Material[] mats = new Material[Mathf.Max(1, primCount)];
                for (int p = 0; p < mats.Length; p++)
                {
                    int matIdx = (gMesh.primitives != null && p < gMesh.primitives.Length) ? gMesh.primitives[p].material : -1;
                    mats[p] = (matIdx >= 0 && matIdx < model.Materials.Length)
                        ? model.Materials[matIdx]
                        : model.DefaultMaterial;
                }
                mr.sharedMaterials = mats;
            }

            if (n.children != null)
            {
                for (int c = 0; c < n.children.Length; c++)
                {
                    int childIdx = n.children[c];
                    if (childIdx >= 0 && childIdx < model.Doc.nodes.Length)
                    {
                        BuildNodeRecursive(model, childIdx, tr);
                    }
                }
            }
        }

        private static Mesh BuildMesh(GltfRoot doc, byte[] bin, GltfMesh gMesh, string fallbackName)
        {
            if (gMesh == null || gMesh.primitives == null || gMesh.primitives.Length == 0 || bin == null)
            {
                return null;
            }

            List<Vector3> allPositions = new List<Vector3>(512);
            List<Vector3> allNormals = new List<Vector3>(512);
            List<Vector2> allUvs = new List<Vector2>(512);
            List<int[]> subMeshTriangles = new List<int[]>(gMesh.primitives.Length);
            bool anyNormals = false;
            bool anyUvs = false;

            for (int p = 0; p < gMesh.primitives.Length; p++)
            {
                GltfPrimitive prim = gMesh.primitives[p];
                if (prim == null || prim.attributes == null || prim.attributes.POSITION < 0)
                {
                    subMeshTriangles.Add(Array.Empty<int>());
                    continue;
                }

                Vector3[] pos = ReadVec3Accessor(doc, bin, prim.attributes.POSITION, flipZ: true);
                if (pos == null || pos.Length == 0)
                {
                    subMeshTriangles.Add(Array.Empty<int>());
                    continue;
                }

                int baseVertex = allPositions.Count;
                allPositions.AddRange(pos);

                if (prim.attributes.NORMAL >= 0)
                {
                    Vector3[] norms = ReadVec3Accessor(doc, bin, prim.attributes.NORMAL, flipZ: true);
                    if (norms != null && norms.Length == pos.Length)
                    {
                        allNormals.AddRange(norms);
                        anyNormals = true;
                    }
                    else
                    {
                        for (int i = 0; i < pos.Length; i++)
                        {
                            allNormals.Add(Vector3.up);
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < pos.Length; i++)
                    {
                        allNormals.Add(Vector3.up);
                    }
                }

                if (prim.attributes.TEXCOORD_0 >= 0)
                {
                    Vector2[] uvs = ReadVec2Accessor(doc, bin, prim.attributes.TEXCOORD_0);
                    if (uvs != null && uvs.Length == pos.Length)
                    {
                        allUvs.AddRange(uvs);
                        anyUvs = true;
                    }
                    else
                    {
                        for (int i = 0; i < pos.Length; i++)
                        {
                            allUvs.Add(Vector2.zero);
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < pos.Length; i++)
                    {
                        allUvs.Add(Vector2.zero);
                    }
                }

                int[] tris;
                if (prim.indices >= 0)
                {
                    int[] raw = ReadIndicesAccessor(doc, bin, prim.indices);
                    tris = new int[raw.Length];
                    for (int t = 0; t + 2 < raw.Length; t += 3)
                    {
                        // Flip triangle winding after Z mirror so front faces stay outward.
                        tris[t] = baseVertex + raw[t];
                        tris[t + 1] = baseVertex + raw[t + 2];
                        tris[t + 2] = baseVertex + raw[t + 1];
                    }
                }
                else
                {
                    int triVertCount = (pos.Length / 3) * 3;
                    tris = new int[triVertCount];
                    for (int t = 0; t + 2 < triVertCount; t += 3)
                    {
                        tris[t] = baseVertex + t;
                        tris[t + 1] = baseVertex + t + 2;
                        tris[t + 2] = baseVertex + t + 1;
                    }
                }

                subMeshTriangles.Add(tris);
            }

            if (allPositions.Count == 0)
            {
                return null;
            }

            Mesh mesh = new Mesh
            {
                name = string.IsNullOrEmpty(gMesh.name) ? fallbackName : gMesh.name
            };
            if (allPositions.Count > 65535)
            {
                mesh.indexFormat = IndexFormat.UInt32;
            }

            mesh.SetVertices(allPositions);
            if (anyNormals)
            {
                mesh.SetNormals(allNormals);
            }
            if (anyUvs)
            {
                mesh.SetUVs(0, allUvs);
            }

            mesh.subMeshCount = subMeshTriangles.Count;
            for (int s = 0; s < subMeshTriangles.Count; s++)
            {
                mesh.SetTriangles(subMeshTriangles[s], s, calculateBounds: false);
            }

            if (!anyNormals)
            {
                mesh.RecalculateNormals();
            }
            mesh.RecalculateBounds();
            return mesh;
        }

        private static Vector3[] ReadVec3Accessor(GltfRoot doc, byte[] bin, int accIdx, bool flipZ)
        {
            if (doc.accessors == null || accIdx < 0 || accIdx >= doc.accessors.Length)
            {
                return null;
            }

            GltfAccessor acc = doc.accessors[accIdx];
            if (acc.componentType != ComponentFloat || acc.bufferView < 0 || acc.bufferView >= doc.bufferViews.Length)
            {
                return null;
            }

            GltfBufferView bv = doc.bufferViews[acc.bufferView];
            int stride = bv.byteStride > 0 ? bv.byteStride : 12;
            int start = bv.byteOffset + acc.byteOffset;
            Vector3[] outArr = new Vector3[acc.count];
            float zSign = flipZ ? -1f : 1f;

            for (int i = 0; i < acc.count; i++)
            {
                int pos = start + i * stride;
                if (pos + 12 > bin.Length)
                {
                    break;
                }
                float x = BitConverter.ToSingle(bin, pos);
                float y = BitConverter.ToSingle(bin, pos + 4);
                float z = BitConverter.ToSingle(bin, pos + 8) * zSign;
                outArr[i] = new Vector3(x, y, z);
            }

            return outArr;
        }

        private static Vector2[] ReadVec2Accessor(GltfRoot doc, byte[] bin, int accIdx)
        {
            if (doc.accessors == null || accIdx < 0 || accIdx >= doc.accessors.Length)
            {
                return null;
            }

            GltfAccessor acc = doc.accessors[accIdx];
            if (acc.componentType != ComponentFloat || acc.bufferView < 0 || acc.bufferView >= doc.bufferViews.Length)
            {
                return null;
            }

            GltfBufferView bv = doc.bufferViews[acc.bufferView];
            int stride = bv.byteStride > 0 ? bv.byteStride : 8;
            int start = bv.byteOffset + acc.byteOffset;
            Vector2[] outArr = new Vector2[acc.count];

            for (int i = 0; i < acc.count; i++)
            {
                int pos = start + i * stride;
                if (pos + 8 > bin.Length)
                {
                    break;
                }
                float u = BitConverter.ToSingle(bin, pos);
                float v = 1f - BitConverter.ToSingle(bin, pos + 4);
                outArr[i] = new Vector2(u, v);
            }

            return outArr;
        }

        private static int[] ReadIndicesAccessor(GltfRoot doc, byte[] bin, int accIdx)
        {
            if (doc.accessors == null || accIdx < 0 || accIdx >= doc.accessors.Length)
            {
                return Array.Empty<int>();
            }

            GltfAccessor acc = doc.accessors[accIdx];
            if (acc.bufferView < 0 || acc.bufferView >= doc.bufferViews.Length)
            {
                return Array.Empty<int>();
            }

            GltfBufferView bv = doc.bufferViews[acc.bufferView];
            int elemSize = acc.componentType == ComponentUnsignedByte ? 1
                : acc.componentType == ComponentUnsignedShort ? 2
                : acc.componentType == ComponentUnsignedInt ? 4
                : 0;
            if (elemSize == 0)
            {
                return Array.Empty<int>();
            }

            int stride = bv.byteStride > 0 ? bv.byteStride : elemSize;
            int start = bv.byteOffset + acc.byteOffset;
            int[] outArr = new int[acc.count];

            for (int i = 0; i < acc.count; i++)
            {
                int pos = start + i * stride;
                if (pos + elemSize > bin.Length)
                {
                    break;
                }

                outArr[i] = elemSize switch
                {
                    1 => bin[pos],
                    2 => BitConverter.ToUInt16(bin, pos),
                    _ => (int)BitConverter.ToUInt32(bin, pos)
                };
            }

            return outArr;
        }

        private static Material BuildMaterial(GltfMaterial gMat, bool usesUnlitExtension)
        {
            bool isBlend = gMat != null && string.Equals(gMat.alphaMode, "BLEND", StringComparison.OrdinalIgnoreCase);
            Material template = Resources.Load<Material>(isBlend ? "Materials/LitTransparentTemplate" : "Materials/LitTemplate");
            if (_litShader == null)
            {
                _litShader = template != null
                    ? template.shader
                    : (Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard"));
            }

            Material mat = template != null ? new Material(template) : new Material(_litShader);
            mat.name = gMat != null && !string.IsNullOrEmpty(gMat.name) ? gMat.name : "GlbDefault";

            Color baseColor = new Color(0.75f, 0.80f, 0.88f, 1f);
            float metallic = 0.22f;
            float smoothness = 0.45f;

            if (gMat != null && gMat.pbrMetallicRoughness != null)
            {
                float[] bc = gMat.pbrMetallicRoughness.baseColorFactor;
                if (bc != null && bc.Length >= 4)
                {
                    baseColor = new Color(bc[0], bc[1], bc[2], bc[3]);
                }

                // Kenney Space Kit models export KHR_materials_unlit alongside metallic=1, roughness=1.
                // Using satin dielectric values preserves crisp Sun + Nebula 3D shading without turning black.
                if (!usesUnlitExtension)
                {
                    float m = gMat.pbrMetallicRoughness.metallicFactor >= 0f ? gMat.pbrMetallicRoughness.metallicFactor : 0.35f;
                    float r = gMat.pbrMetallicRoughness.roughnessFactor >= 0f ? gMat.pbrMetallicRoughness.roughnessFactor : 0.45f;
                    metallic = Mathf.Clamp01(m);
                    smoothness = Mathf.Clamp01(1f - r);
                }
            }

            if (mat.HasProperty("_BaseColor"))
            {
                mat.SetColor("_BaseColor", baseColor);
            }
            if (mat.HasProperty("_Color"))
            {
                mat.SetColor("_Color", baseColor);
            }
            if (mat.HasProperty("_Metallic"))
            {
                mat.SetFloat("_Metallic", metallic);
            }
            if (mat.HasProperty("_Smoothness"))
            {
                mat.SetFloat("_Smoothness", smoothness);
            }

            if (gMat != null && gMat.doubleSided && mat.HasProperty("_Cull"))
            {
                mat.SetFloat("_Cull", (float)CullMode.Off);
            }

            if (isBlend)
            {
                if (mat.HasProperty("_Surface"))
                {
                    mat.SetFloat("_Surface", 1f);
                }
                if (mat.HasProperty("_Blend"))
                {
                    mat.SetFloat("_Blend", 0f);
                }
                if (mat.HasProperty("_SrcBlend"))
                {
                    mat.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
                }
                if (mat.HasProperty("_DstBlend"))
                {
                    mat.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
                }
                if (mat.HasProperty("_ZWrite"))
                {
                    mat.SetFloat("_ZWrite", 0f);
                }
                mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                mat.SetOverrideTag("RenderType", "Transparent");
                mat.renderQueue = (int)RenderQueue.Transparent;
            }

            Color emission = Color.black;
            if (gMat != null && gMat.emissiveFactor != null && gMat.emissiveFactor.Length >= 3)
            {
                float strength = 1f;
                if (gMat.extensions != null && gMat.extensions.KHR_materials_emissive_strength != null)
                {
                    strength = Mathf.Max(0f, gMat.extensions.KHR_materials_emissive_strength.emissiveStrength);
                }
                emission = new Color(
                    gMat.emissiveFactor[0] * strength,
                    gMat.emissiveFactor[1] * strength,
                    gMat.emissiveFactor[2] * strength,
                    1f);
            }
            else if (usesUnlitExtension && gMat != null && !string.IsNullOrEmpty(gMat.name))
            {
                string lower = gMat.name.ToLowerInvariant();
                if (lower.Contains("crystal") || lower.Contains("light") || lower.Contains("glow"))
                {
                    emission = new Color(baseColor.r * 1.15f, baseColor.g * 1.15f, baseColor.b * 1.15f, 1f);
                }
            }

            if (emission.maxColorComponent > 0.001f && mat.HasProperty("_EmissionColor"))
            {
                mat.EnableKeyword("_EMISSION");
                mat.SetColor("_EmissionColor", emission);
            }

            return mat;
        }
    }
}
