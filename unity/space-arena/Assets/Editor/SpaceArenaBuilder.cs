using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace Popgun.SpaceArena.Editor
{
    public static class SpaceArenaBuilder
    {
        private const string MainScenePath = "Assets/Scenes/SpaceArena.unity";
        private const string AppIconPath = "Assets/Branding/AppIcon.png";
        private const string CompanyName = "Open-Makers";
        private const string ProductName = "PopGun Arena Unity";
        private const string BundleId = "gg.maxc.popgun.arena.unity";

        [MenuItem("PopGun/Configure Standalone Player Settings")]
        public static void ConfigureProjectSettings()
        {
            SetupUrpPipeline.CreateAndAssign();

            PlayerSettings.companyName = CompanyName;
            PlayerSettings.productName = ProductName;
            PlayerSettings.SetApplicationIdentifier(NamedBuildTarget.Standalone, BundleId);
            PlayerSettings.resizableWindow = true;
            PlayerSettings.runInBackground = true;
            PlayerSettings.fullScreenMode = FullScreenMode.Windowed;
            PlayerSettings.defaultScreenWidth = 1600;
            PlayerSettings.defaultScreenHeight = 900;
            PlayerSettings.macRetinaSupport = true;

            TextureImporter iconImporter = AssetImporter.GetAtPath(AppIconPath) as TextureImporter;
            if (iconImporter != null && iconImporter.textureType != TextureImporterType.GUI)
            {
                iconImporter.textureType = TextureImporterType.GUI;
                iconImporter.alphaIsTransparency = true;
                iconImporter.mipmapEnabled = false;
                iconImporter.textureCompression = TextureImporterCompression.Uncompressed;
                iconImporter.SaveAndReimport();
            }

            Texture2D icon = AssetDatabase.LoadAssetAtPath<Texture2D>(AppIconPath);
            if (icon != null)
            {
                int[] sizes = PlayerSettings.GetIconSizes(NamedBuildTarget.Standalone, IconKind.Application);
                if (sizes != null && sizes.Length > 0)
                {
                    Texture2D[] icons = new Texture2D[sizes.Length];
                    for (int i = 0; i < sizes.Length; i++)
                    {
                        icons[i] = icon;
                    }
                    PlayerSettings.SetIcons(NamedBuildTarget.Standalone, icons, IconKind.Application);
                }
            }

            EditorBuildSettings.scenes = new[]
            {
                new EditorBuildSettingsScene(MainScenePath, true),
            };

            AssetDatabase.SaveAssets();
            Debug.Log("[PopGun] Standalone PlayerSettings and AppIcon configured.");
        }

        [MenuItem("PopGun/Build macOS Standalone")]
        public static void BuildMacOS()
        {
            BuildStandalone(
                BuildTarget.StandaloneOSX,
                "macOS Universal",
                "Builds/macOS/PopGun Arena Unity.app",
                () => EditorUserBuildSettings.SetPlatformSettings("Standalone", "OSXUniversal", "Architecture", "x64ARM64"));
        }

        [MenuItem("PopGun/Build Windows x64 Standalone")]
        public static void BuildWindows64()
        {
            BuildStandalone(
                BuildTarget.StandaloneWindows64,
                "Windows x64",
                "Builds/Windows/PopGunArenaUnity.exe",
                () => PlayerSettings.SetScriptingBackend(NamedBuildTarget.Standalone, ScriptingImplementation.Mono2x));
        }

        [MenuItem("PopGun/Build Linux x64 Standalone")]
        public static void BuildLinux64()
        {
            BuildStandalone(
                BuildTarget.StandaloneLinux64,
                "Linux x64",
                "Builds/Linux/popgun-arena-unity",
                () => PlayerSettings.SetScriptingBackend(NamedBuildTarget.Standalone, ScriptingImplementation.Mono2x));
        }

        private static void BuildStandalone(BuildTarget target, string label, string defaultRelativeOutput, Action configureTarget)
        {
            ConfigureProjectSettings();

            string outputPath = GetCliArg("-buildOutput");
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                outputPath = Path.GetFullPath(defaultRelativeOutput);
            }

            string parentDir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            configureTarget?.Invoke();

            BuildPlayerOptions opts = new BuildPlayerOptions
            {
                scenes = new[] { MainScenePath },
                locationPathName = outputPath,
                target = target,
                options = BuildOptions.None,
            };

            Debug.Log($"[PopGun] Building {label} player -> {outputPath}");
            BuildReport report = BuildPipeline.BuildPlayer(opts);
            BuildSummary summary = report.summary;
            Debug.Log($"[PopGun] Build result: {summary.result}, size={summary.totalSize} bytes, errors={summary.totalErrors}");

            if (summary.result != BuildResult.Succeeded)
            {
                if (Application.isBatchMode)
                {
                    EditorApplication.Exit(1);
                }
                throw new InvalidOperationException($"{label} standalone build failed: {summary.result}");
            }
        }

        private static string GetCliArg(string flag)
        {
            string[] args = System.Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], flag, StringComparison.Ordinal))
                {
                    return args[i + 1];
                }
            }
            return null;
        }
    }
}
