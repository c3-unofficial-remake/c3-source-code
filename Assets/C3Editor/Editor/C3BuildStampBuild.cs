// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.IO;
using C3Runtime;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;

namespace C3Editor
{
    // Writes the build's commit into the player's Resources for C3Build.Commit,
    // and removes it after the build: CI passes it, a local build asks git. A
    // resource, not a define, so a new commit recompiles nothing. The file is
    // ignored by git, so a build that fails before the cleanup leaves nothing
    // to commit.
    internal sealed class C3BuildStampBuild : IPreprocessBuildWithReport, IPostprocessBuildWithReport
    {
        public const string CommitArgument = "-buildCommit";
        private const string AssetPath = "Assets/Resources/" + C3Build.CommitResourcePath + ".txt";

        public int callbackOrder => 0;

        public void OnPreprocessBuild(BuildReport report)
        {
            C3CommandLine commandLine = C3EditorProcess.Process.Config.CommandLine;
            string commit = commandLine.Has(CommitArgument) ? commandLine.Required(CommitArgument).Trim() : string.Empty;
            if (commit.Length == 0) commit = C3Build.CheckoutCommit();
            File.WriteAllText(AssetPath, commit);
            AssetDatabase.ImportAsset(AssetPath);
        }

        public void OnPostprocessBuild(BuildReport report)
        {
            AssetDatabase.DeleteAsset(AssetPath);
        }
    }
}
