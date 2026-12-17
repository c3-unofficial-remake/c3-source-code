// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.IO;
using C3Runtime;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;

namespace C3Editor
{
    // Copies the repository's builtin folder into the built player's
    // StreamingAssets, where the player reads it (C3GameInstallation.Builtin).
    // It lives outside Assets so its files carry no .meta and Unity imports
    // none of them; every build, a server's or a test player's too, passes here.
    internal sealed class C3BuiltinBuild : IPostprocessBuildWithReport
    {
        public int callbackOrder => 0;

        public void OnPostprocessBuild(BuildReport report)
        {
            string output = report.summary.outputPath;
            string data = report.summary.platform switch
            {
                BuildTarget.StandaloneOSX => Path.Combine(output, "Contents", "Resources", "Data"),
                BuildTarget.StandaloneWindows64 or BuildTarget.StandaloneLinux64 =>
                    Path.Combine(Path.GetDirectoryName(output)!, Path.GetFileNameWithoutExtension(output) + "_Data"),
                _ => throw new BuildFailedException($"No builtin folder location for a {report.summary.platform} build.")
            };
            string destination = Path.Combine(data, "StreamingAssets", C3GameInstallation.BuiltinFolder);
            // A reused output folder keeps the files of an earlier build.
            if (Directory.Exists(destination)) Directory.Delete(destination, true);
            Copy(C3GameInstallation.Builtin, destination);
        }

        private static void Copy(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (string file in Directory.GetFiles(source))
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
            foreach (string folder in Directory.GetDirectories(source))
                Copy(folder, Path.Combine(destination, Path.GetFileName(folder)));
        }
    }
}
