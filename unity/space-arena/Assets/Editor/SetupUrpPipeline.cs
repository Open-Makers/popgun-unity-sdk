using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Popgun.SpaceArena.Editor
{
    [InitializeOnLoad]
    public static class SetupUrpPipeline
    {
        private const string SettingsDir = "Assets/Settings";
        private const string RendererPath = SettingsDir + "/SpaceArena_Renderer.asset";
        private const string PipelinePath = SettingsDir + "/SpaceArena_URP.asset";
        private const string ResourcesDir = "Assets/Resources";
        private const string MaterialsDir = ResourcesDir + "/Materials";
        private const string LitTemplatePath = MaterialsDir + "/LitTemplate.mat";
        private const string LitTransparentTemplatePath = MaterialsDir + "/LitTransparentTemplate.mat";
        private const string UnlitTemplatePath = MaterialsDir + "/UnlitTemplate.mat";
        private const string GlColoredTemplatePath = MaterialsDir + "/GlColoredTemplate.mat";

        static SetupUrpPipeline()
        {
            EditorApplication.delayCall += () =>
            {
                if (EditorApplication.isPlayingOrWillChangePlaymode)
                {
                    return;
                }

                var pipeline = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>(PipelinePath);
                var litMat = AssetDatabase.LoadAssetAtPath<Material>(LitTemplatePath);
                var litTransMat = AssetDatabase.LoadAssetAtPath<Material>(LitTransparentTemplatePath);
                var unlitMat = AssetDatabase.LoadAssetAtPath<Material>(UnlitTemplatePath);
                var glMat = AssetDatabase.LoadAssetAtPath<Material>(GlColoredTemplatePath);
                if (pipeline == null || !pipeline.supportsHDR || litMat == null || litTransMat == null || unlitMat == null || glMat == null)
                {
                    CreateAndAssign();
                }
            };
        }

        [MenuItem("PopGun/Setup URP Pipeline")]
        public static void CreateAndAssign()
        {
            if (!AssetDatabase.IsValidFolder(SettingsDir))
            {
                AssetDatabase.CreateFolder("Assets", "Settings");
            }

            var rendererData = AssetDatabase.LoadAssetAtPath<UniversalRendererData>(RendererPath);
            if (rendererData == null)
            {
                rendererData = ScriptableObject.CreateInstance<UniversalRendererData>();
                AssetDatabase.CreateAsset(rendererData, RendererPath);
            }

            var pipelineAsset = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>(PipelinePath);
            if (pipelineAsset == null)
            {
                pipelineAsset = UniversalRenderPipelineAsset.Create(rendererData);
                AssetDatabase.CreateAsset(pipelineAsset, PipelinePath);
            }

            pipelineAsset.supportsHDR = true;
            EditorUtility.SetDirty(pipelineAsset);

            GraphicsSettings.defaultRenderPipeline = pipelineAsset;
            for (int i = 0; i < QualitySettings.names.Length; i++)
            {
                QualitySettings.SetQualityLevel(i, false);
                QualitySettings.renderPipeline = pipelineAsset;
            }

            EnsureLitTemplateMaterial();

            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Debug.Log("[PopGun] URP HDR pipeline asset and LitTemplate material configured.");
        }

        private static void EnsureLitTemplateMaterial()
        {
            if (!AssetDatabase.IsValidFolder(ResourcesDir))
            {
                AssetDatabase.CreateFolder("Assets", "Resources");
            }
            if (!AssetDatabase.IsValidFolder(MaterialsDir))
            {
                AssetDatabase.CreateFolder(ResourcesDir, "Materials");
            }

            Shader litShader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard");
            if (litShader == null)
            {
                return;
            }

            Material mat = AssetDatabase.LoadAssetAtPath<Material>(LitTemplatePath);
            if (mat == null)
            {
                mat = new Material(litShader) { name = "LitTemplate" };
                AssetDatabase.CreateAsset(mat, LitTemplatePath);
            }
            else
            {
                mat.shader = litShader;
            }

            mat.EnableKeyword("_EMISSION");
            if (mat.HasProperty("_EmissionColor"))
            {
                mat.SetColor("_EmissionColor", Color.black);
            }
            EditorUtility.SetDirty(mat);

            Material transMat = AssetDatabase.LoadAssetAtPath<Material>(LitTransparentTemplatePath);
            if (transMat == null)
            {
                transMat = new Material(litShader) { name = "LitTransparentTemplate" };
                AssetDatabase.CreateAsset(transMat, LitTransparentTemplatePath);
            }
            else
            {
                transMat.shader = litShader;
            }

            if (transMat.HasProperty("_Surface"))
            {
                transMat.SetFloat("_Surface", 1f);
                transMat.SetFloat("_Blend", 0f);
                transMat.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
                transMat.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
                transMat.SetInt("_ZWrite", 0);
                transMat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                transMat.SetOverrideTag("RenderType", "Transparent");
                transMat.renderQueue = (int)RenderQueue.Transparent;
            }
            transMat.EnableKeyword("_EMISSION");
            if (transMat.HasProperty("_EmissionColor"))
            {
                transMat.SetColor("_EmissionColor", Color.black);
            }
            EditorUtility.SetDirty(transMat);

            Shader unlitShader = Shader.Find("Universal Render Pipeline/Unlit") ?? Shader.Find("Unlit/Color") ?? litShader;
            if (unlitShader != null)
            {
                Material unlitMat = AssetDatabase.LoadAssetAtPath<Material>(UnlitTemplatePath);
                if (unlitMat == null)
                {
                    unlitMat = new Material(unlitShader) { name = "UnlitTemplate" };
                    AssetDatabase.CreateAsset(unlitMat, UnlitTemplatePath);
                }
                else
                {
                    unlitMat.shader = unlitShader;
                }
                EditorUtility.SetDirty(unlitMat);
            }

            Shader glShader = Shader.Find("Hidden/Internal-Colored");
            if (glShader != null)
            {
                Material glMat = AssetDatabase.LoadAssetAtPath<Material>(GlColoredTemplatePath);
                if (glMat == null)
                {
                    glMat = new Material(glShader) { name = "GlColoredTemplate" };
                    AssetDatabase.CreateAsset(glMat, GlColoredTemplatePath);
                }
                else
                {
                    glMat.shader = glShader;
                }
                EditorUtility.SetDirty(glMat);
            }
        }
    }
}
