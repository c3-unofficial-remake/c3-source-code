// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using C3Runtime;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace C3Editor
{
    // The player under a server's name, run headless.
    public static class C3HeadlessBuild
    {
#if UNITY_EDITOR_OSX
        private const BuildTarget Target = BuildTarget.StandaloneOSX;
        private const string ExecutableName = "C3Server.app";
#elif UNITY_EDITOR_LINUX
        private const BuildTarget Target = BuildTarget.StandaloneLinux64;
        private const string ExecutableName = "C3Server.x86_64";
#else
        private const BuildTarget Target = BuildTarget.StandaloneWindows64;
        private const string ExecutableName = "C3Server.exe";
#endif
        private static readonly string[] Scenes =
        {
            "Assets/Scenes/SampleScene.unity"
        };

        [MenuItem("C3/Build/Dedicated Server")]
        public static void BuildDedicatedServer()
        {
            BuildDedicatedServer(ReadOutputPath());
        }

        internal static string BuildDedicatedServer(string outputPath) =>
            Build(
                Path.GetFullPath(outputPath),
                BuildOptions.StrictMode);

        [MenuItem("C3/Build/Profiled Dedicated Server")]
        public static void BuildProfiledDedicatedServer()
        {
            string outputPath = Path.GetFullPath(Path.Combine(
                "Build",
                "ProfiledServer",
                ExecutableName));
            Build(
                outputPath,
                BuildOptions.StrictMode | BuildOptions.Development);
        }

        [MenuItem("C3/Build/Clean Profiled Dedicated Server")]
        public static void BuildCleanProfiledDedicatedServer()
        {
            string outputPath = Path.GetFullPath(Path.Combine(
                "Build",
                "ProfiledServer",
                ExecutableName));
            Build(
                outputPath,
                BuildOptions.StrictMode |
                BuildOptions.Development |
                BuildOptions.CleanBuildCache);
        }

        private static string Build(
            string outputPath,
            BuildOptions buildOptions)
        {
            string outputDirectory = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(outputDirectory))
            {
                Directory.CreateDirectory(outputDirectory);
            }

            BuildPlayerOptions options = new()
            {
                scenes = Scenes,
                locationPathName = outputPath,
                target = Target,
                options = buildOptions
            };
            BuildReport report;
#if UNITY_EDITOR_OSX
            // The bundled transport is ARM64-only; universal builds omit it.
            string architecture = EditorUserBuildSettings.GetPlatformSettings("OSXUniversal", "Architecture");
            try
            {
                EditorUserBuildSettings.SetPlatformSettings("OSXUniversal", "Architecture", "ARM64");
                report = C3PlayerBuild.BuildWithManagedCodeVariant(options);
            }
            finally
            {
                EditorUserBuildSettings.SetPlatformSettings("OSXUniversal", "Architecture", architecture);
            }
#else
            report = C3PlayerBuild.BuildWithManagedCodeVariant(options);
#endif
            if (report.summary.result != BuildResult.Succeeded)
            {
                throw new InvalidOperationException(
                    $"Dedicated server build failed: {report.summary.result}.");
            }

            Debug.Log($"C3 headless host build: {outputPath}");
            return outputPath;
        }

        private static string ReadOutputPath() =>
            C3EditorProcess.Process.Config.Dev.BuildOutput.Length != 0 ? C3EditorProcess.Process.Config.Dev.BuildOutput : Path.Combine("Build", "Server", ExecutableName);
    }
}
