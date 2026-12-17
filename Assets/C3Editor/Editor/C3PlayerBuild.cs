// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using System.Linq;
using C3Runtime;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace C3Editor
{
    public static class C3PlayerBuild
    {
        private static readonly string[] Scenes =
        {
            "Assets/Scenes/SampleScene.unity"
        };
        private static readonly string[] PlayerShaderPaths =
        {
            "Assets/C3Clouds/C3Cloud.shader",
            "Assets/C3Decals/C3Decal.shader",
            "Assets/C3Effects/C3EffectSprite.shader",
            "Assets/C3Effects/C3FragmentTrail.shader",
            "Assets/C3Objects/C3FormationPreview.shader",
            "Assets/C3Objects/C3MapObject.shader",
            "Assets/C3Objects/C3RangeZoneDistance.shader",
            "Assets/C3Objects/C3SelectionHighlight.shader",
            "Assets/C3Presentation/C3PatrolRoute.shader",
            "Assets/C3Rendering/C3Tone.shader",
            "Assets/C3Sky/C3Sky.shader",
            "Assets/C3Stars/C3Star.shader",
            "Assets/C3Terrain/C3TerrainLayers.shader",
            "Assets/C3Water/C3Water.shader",
            "Assets/C3Water/C3WaterFoam.shader",
            "Assets/C3Water/C3WaterSpray.shader",
            "Assets/C3Water/C3WakeFoam.shader"
        };
        private const string PlayerShaderCatalogPath =
            "Assets/Resources/C3Runtime/C3PlayerShaderCatalog.asset";

        [MenuItem("C3/Build/Windows Player (Release)")]
        public static void BuildWindowsPlayer()
        {
            BuildWindowsPlayer(ReadOutputPath(Path.Combine("Build", "Player", "C3.exe")));
        }

        internal static string BuildWindowsPlayer(string outputPath) =>
            Build(outputPath, BuildTarget.StandaloneWindows64, BuildOptions.StrictMode);

        [MenuItem("C3/Build/Windows Player (Development + Profiler)")]
        public static void BuildProfiledWindowsPlayer()
        {
            Build(
                ReadOutputPath(Path.Combine("Build", "ProfiledPlayer", "C3.exe")),
                BuildTarget.StandaloneWindows64,
                BuildOptions.StrictMode |
                BuildOptions.Development |
                BuildOptions.ConnectWithProfiler);
        }

        [MenuItem("C3/Build/macOS Player (Release)")]
        public static void BuildMacPlayer()
        {
            Build(
                ReadOutputPath(Path.Combine("Build", "Player", "C3.app")),
                BuildTarget.StandaloneOSX,
                BuildOptions.StrictMode);
        }

        [MenuItem("C3/Build/macOS Player (Development + Profiler)")]
        public static void BuildProfiledMacPlayer()
        {
            Build(
                ReadOutputPath(Path.Combine("Build", "ProfiledPlayer", "C3.app")),
                BuildTarget.StandaloneOSX,
                BuildOptions.StrictMode | BuildOptions.Development | BuildOptions.ConnectWithProfiler);
        }

        [MenuItem("C3/Build/Linux Player (Release)")]
        public static void BuildLinuxPlayer()
        {
            Build(
                ReadOutputPath(Path.Combine("Build", "Player", "C3.x86_64")),
                BuildTarget.StandaloneLinux64,
                BuildOptions.StrictMode);
        }

        [MenuItem("C3/Build/Linux Player (Development + Profiler)")]
        public static void BuildProfiledLinuxPlayer()
        {
            Build(
                ReadOutputPath(Path.Combine("Build", "ProfiledPlayer", "C3.x86_64")),
                BuildTarget.StandaloneLinux64,
                BuildOptions.StrictMode | BuildOptions.Development | BuildOptions.ConnectWithProfiler);
        }

        private static string Build(string outputPath, BuildTarget target, BuildOptions buildOptions)
        {
            outputPath = Path.GetFullPath(outputPath);
            EnsurePlayerShaderCatalog();
            string directory = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            BuildPlayerOptions options = new BuildPlayerOptions
            {
                scenes = Scenes,
                locationPathName = outputPath,
                target = target,
                options = buildOptions
            };
            // CI names the version (its release tag), for display and logs only.
            // The committed version marks local builds.
            string version = PlayerSettings.bundleVersion;
            if (C3EditorProcess.Process.Config.Dev.BuildVersion.Length != 0) PlayerSettings.bundleVersion = C3EditorProcess.Process.Config.Dev.BuildVersion;
            try
            {
                return BuildPlayer(outputPath, target, options);
            }
            finally
            {
                PlayerSettings.bundleVersion = version;
            }
        }

        private static string BuildPlayer(string outputPath, BuildTarget target, BuildPlayerOptions options)
        {
            BuildReport report;
            if (target == BuildTarget.StandaloneOSX)
            {
                // Unity re-signs a reused output bundle, the packaged server helper
                // included; a stale helper plist can fail that signing step.
                string serverPath = Path.Combine(outputPath, "Contents", "Helpers", "C3Server.app");
                if (Directory.Exists(serverPath)) Directory.Delete(serverPath, true);

                // The bundled transport is ARM64-only; universal builds omit it.
                string architecture = EditorUserBuildSettings.GetPlatformSettings("OSXUniversal", "Architecture");
                FullScreenMode fullscreenMode = PlayerSettings.fullScreenMode;
                try
                {
                    EditorUserBuildSettings.SetPlatformSettings("OSXUniversal", "Architecture", "ARM64");
                    // Unity opens the first window before C3 can read preferences.
                    PlayerSettings.fullScreenMode = FullScreenMode.MaximizedWindow;
                    report = BuildWithManagedCodeVariant(options);
                }
                finally
                {
                    EditorUserBuildSettings.SetPlatformSettings("OSXUniversal", "Architecture", architecture);
                    PlayerSettings.fullScreenMode = fullscreenMode;
                }
            }
            else
            {
                report = BuildWithManagedCodeVariant(options);
            }
            if (report.summary.result != BuildResult.Succeeded)
            {
                throw new InvalidOperationException(
                    $"{target} build failed: {report.summary.result}.");
            }

            ShipFfmpeg(outputPath, target);
            Debug.Log($"C3 {target} build: {outputPath}");
            return outputPath;
        }

        // The video recorder's ffmpeg, its licence and its source note go in
        // the data folder, where the player looks (C3VideoEncoders.Ffmpeg).
        // The natives fetch brings them; a checkout without them builds a
        // player that cannot record, and says so.
        private static void ShipFfmpeg(string outputPath, BuildTarget target)
        {
            (string folder, string data) = target switch
            {
                BuildTarget.StandaloneWindows64 => ("Windows/x86_64",
                    Path.Combine(Path.GetDirectoryName(outputPath)!, Path.GetFileNameWithoutExtension(outputPath) + "_Data")),
                BuildTarget.StandaloneLinux64 => ("Linux/x86_64",
                    Path.Combine(Path.GetDirectoryName(outputPath)!, Path.GetFileNameWithoutExtension(outputPath) + "_Data")),
                BuildTarget.StandaloneOSX => ("macOS", Path.Combine(outputPath, "Contents")),
                _ => (string.Empty, string.Empty)
            };
            string source = Path.Combine("ThirdParty", "ffmpeg", folder);
            if (folder.Length == 0 || !Directory.Exists(source))
            {
                Debug.LogWarning($"C3 {target} build: no ffmpeg under {source}; this player cannot record videos (tools/natives.py fetch).");
                return;
            }
            string destination = Path.Combine(data, "ffmpeg");
            // A Mac bundle seals code in MacOS and the rest in Resources, where signing expects them.
            string code = target == BuildTarget.StandaloneOSX ? Path.Combine(data, "MacOS") : destination;
            if (target == BuildTarget.StandaloneOSX) destination = Path.Combine(data, "Resources", "ffmpeg");
            Directory.CreateDirectory(destination);
            foreach (string file in Directory.GetFiles(source))
            {
                if (file.EndsWith(".meta", StringComparison.Ordinal)) continue;
                string into = Path.GetExtension(file) == ".txt" ? destination : code;
                string copied = Path.Combine(into, Path.GetFileName(file));
                File.Copy(file, copied, overwrite: true);
                // The player runs ffmpeg and loads libva as shipped. A Windows
                // host has no Unix mode to set; the build machines are Linux.
                if (target != BuildTarget.StandaloneWindows64 && into == code &&
                    Application.platform != RuntimePlatform.WindowsEditor)
                    MakeExecutable(copied);
            }
        }

        private static void MakeExecutable(string path)
        {
            using var chmod = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("chmod", $"755 \"{path}\"")
                { UseShellExecute = false, CreateNoWindow = true });
            chmod?.WaitForExit();
            if (chmod == null || chmod.ExitCode != 0) throw new IOException($"chmod 755 failed for {path}.");
        }

        // Since Unity 6.6 the managed code variant, not the Development flag, decides
        // which diagnostics compile in (the load benchmark among them). A Development
        // build gets Checked, what a Development build compiled before; others Release.
        // Every build passes here, so it also compiles the build kind in.
        internal static BuildReport BuildWithManagedCodeVariant(BuildPlayerOptions options)
        {
            C3BuildKind kind = ReadBuildKind();
            string? define = kind switch
            {
                C3BuildKind.Nightly => "C3_BUILD_NIGHTLY",
                C3BuildKind.Production => "C3_BUILD_PRODUCTION",
                _ => null
            };
            if (define != null)
                options.extraScriptingDefines = new[] { define }.Concat(options.extraScriptingDefines ?? Array.Empty<string>()).ToArray();
            Debug.Log($"C3 build kind: {kind}.");
            NamedBuildTarget target = NamedBuildTarget.FromBuildTargetGroup(BuildPipeline.GetBuildTargetGroup(options.target));
            ManagedCodeVariant previous = PlayerSettings.GetManagedCodeVariant(target);
            PlayerSettings.SetManagedCodeVariant(target, (options.options & BuildOptions.Development) != 0
                ? ManagedCodeVariant.Checked
                : ManagedCodeVariant.Release);
            ScriptingImplementation previousBackend = PlayerSettings.GetScriptingBackend(target);
            ScriptingImplementation backend = ReadScriptingBackend(previousBackend);
            Debug.Log($"C3 scripting backend: {backend}.");
            PlayerSettings.SetScriptingBackend(target, backend);
            try
            {
                return BuildPipeline.BuildPlayer(options);
            }
            finally
            {
                PlayerSettings.SetManagedCodeVariant(target, previous);
                PlayerSettings.SetScriptingBackend(target, previousBackend);
            }
        }


        // -scriptingBackend il2cpp|mono; without it, the project setting (Mono).
        private const string ScriptingBackendArgument = "-scriptingBackend";

        private static ScriptingImplementation ReadScriptingBackend(ScriptingImplementation fallback)
        {
            C3CommandLine commandLine = C3EditorProcess.Process.Config.CommandLine;
            if (!commandLine.Has(ScriptingBackendArgument)) return fallback;
            string value = commandLine.Required(ScriptingBackendArgument);
            return value.ToLowerInvariant() switch
            {
                "il2cpp" => ScriptingImplementation.IL2CPP,
                "mono" => ScriptingImplementation.Mono2x,
                _ => throw new ArgumentException($"{ScriptingBackendArgument} {value} is not one of il2cpp, mono.")
            };
        }

        // A build input, so the build script's own argument, not runtime config
        // (every -c3- argument is C3Config's).
        private const string BuildKindArgument = "-buildKind";

        private static C3BuildKind ReadBuildKind()
        {
            C3CommandLine commandLine = C3EditorProcess.Process.Config.CommandLine;
            if (!commandLine.Has(BuildKindArgument)) return C3BuildKind.Development;
            string value = commandLine.Required(BuildKindArgument);
            string[] names = Enum.GetNames(typeof(C3BuildKind));
            string? name = Array.Find(names,
                candidate => string.Equals(candidate, value, StringComparison.OrdinalIgnoreCase));
            return name != null
                ? Enum.Parse<C3BuildKind>(name)
                : throw new ArgumentException($"{BuildKindArgument} {value} is not one of {string.Join(", ", names)}.");
        }

        private static void EnsurePlayerShaderCatalog()
        {
            C3PlayerShaderCatalog catalog = AssetDatabase.LoadAssetAtPath<
                C3PlayerShaderCatalog>(PlayerShaderCatalogPath);
            if (catalog == null)
            {
                const string resourcesPath = "Assets/Resources";
                const string catalogDirectory = resourcesPath + "/C3Runtime";
                if (!AssetDatabase.IsValidFolder(resourcesPath))
                {
                    AssetDatabase.CreateFolder("Assets", "Resources");
                }

                if (!AssetDatabase.IsValidFolder(catalogDirectory))
                {
                    AssetDatabase.CreateFolder(resourcesPath, "C3Runtime");
                }

                catalog = ScriptableObject.CreateInstance<C3PlayerShaderCatalog>();
                AssetDatabase.CreateAsset(catalog, PlayerShaderCatalogPath);
            }

            Shader[] shaders = new Shader[PlayerShaderPaths.Length];
            for (int index = 0; index < PlayerShaderPaths.Length; index++)
            {
                shaders[index] = AssetDatabase.LoadAssetAtPath<Shader>(
                    PlayerShaderPaths[index]) ?? throw new InvalidOperationException(
                        $"Player shader is missing: {PlayerShaderPaths[index]}.");
            }

            catalog.SetShaders(shaders);
            EditorUtility.SetDirty(catalog);
            AssetDatabase.SaveAssetIfDirty(catalog);
        }

        private static string ReadOutputPath(string fallback) =>
            C3EditorProcess.Process.Config.Dev.BuildOutput.Length != 0 ? C3EditorProcess.Process.Config.Dev.BuildOutput : fallback;
    }
}
