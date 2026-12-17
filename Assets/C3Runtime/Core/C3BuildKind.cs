// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Diagnostics;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace C3Runtime
{
    // What a build is for. The build script compiles the
    // kind in as a scripting define; the editor and builds without one are
    // Development.
    public enum C3BuildKind : byte
    {
        Development,
        Nightly,
        Production
    }

    public static class C3Build
    {
#if C3_BUILD_NIGHTLY && C3_BUILD_PRODUCTION
#error A build has one kind.
#endif
        public const C3BuildKind Kind =
#if C3_BUILD_NIGHTLY
            C3BuildKind.Nightly;
#elif C3_BUILD_PRODUCTION
            C3BuildKind.Production;
#else
            C3BuildKind.Development;
#endif

        public const string CommitResourcePath = "C3Runtime/C3BuildCommit";
        public const string UnknownCommit = "unknown";
        [C3ProcessShared("the build's commit, the same for every game")]
        private static string? commit;

        // The commit the build was made from, UnknownCommit when it had none. A
        // match archive names it, and another build shows the archive as
        // incompatible. A player reads what its build
        // wrote into Resources; the editor asks git.
        public static string Commit => commit ??= ReadCommit();

        // The commit and kind, used to diagnose child server mismatches
        // (C3ServerProcess) and key per-build caches.
        public static string Identity => $"{Commit}/{Kind.ToString().ToLowerInvariant()}";

        // A strict build plays only with its own multiplayer protocol version;
        // Development and Nightly builds warn and still allow connecting.
        public static bool Strict => Kind == C3BuildKind.Production;

        public static string ShortCommit => Commit == UnknownCommit ? Commit : Commit[..Math.Min(7, Commit.Length)];

        // What a player quotes in a bug report: the build's version, kind and commit.
        public static string Version =>
            $"{Application.version} ({Kind.ToString().ToLowerInvariant()}) · {ShortCommit}";

        private static string ReadCommit()
        {
#if UNITY_EDITOR
            return CheckoutCommit();
#else
            TextAsset? asset = Resources.Load<TextAsset>(CommitResourcePath);
            string text = asset != null ? asset.text.Trim() : string.Empty;
            return text.Length != 0 ? text : UnknownCommit;
#endif
        }

#if UNITY_EDITOR
        // The HEAD of the checkout this project is in, UnknownCommit without
        // git. A pooled worktree's editor may run with another directory current.
        // The editor's only: a player has no Process.Start under IL2CPP.
        public static string CheckoutCommit()
        {
            try
            {
                using Process git = Process.Start(new ProcessStartInfo("git", "rev-parse HEAD")
                {
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = System.IO.Path.GetDirectoryName(Application.dataPath)
                })!;
                string output = git.StandardOutput.ReadToEnd().Trim();
                git.WaitForExit();
                return git.ExitCode == 0 && output.Length != 0 ? output : UnknownCommit;
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or
                InvalidOperationException)
            {
                return UnknownCommit;
            }
        }
#endif

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        [C3ProcessShared("the build identity, logged once per OS process")]
        private static void LogBuild() => Debug.Log($"C3 build: {Version}, kind {Kind}, commit {Commit}.");
    }
}
