// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using C3Runtime;
using UnityEngine;

namespace C3Presentation
{
    // Where the menu runs a local match's server.
    public static class C3ServerProcessSettings
    {
        public const string EnabledKey = "C3.Match.ServerInChildProcess";
        public const string ExecutableKey = "C3.Match.ServerExecutable";
#if UNITY_EDITOR_OSX
        public const string DefaultExecutable = "Build/Server/C3Server.app";
#elif UNITY_EDITOR_LINUX
        public const string DefaultExecutable = "Build/Server/C3Server.x86_64";
#else
        public const string DefaultExecutable = "Build/Player/C3.exe";
#endif

        // The folders of the addons this player found, the built-in ones
        // aside: a child server reads the same ones rather than looking
        // again, wherever this player found them. With them, which of them
        // the player turned on, in what order and versions: a child server
        // never opens the settings file.
        public static string[] AddonArguments(C3Process process)
        {
            C3SettingsValues settings = process.Settings.Current;
            string addonSettings = C3World.C3MatchArgument.Write(new Dictionary<string, string>
            {
                [nameof(C3SettingsValues.Addons)] = settings.Addons ?? string.Empty,
                [nameof(C3SettingsValues.AddonOrder)] = settings.AddonOrder ?? string.Empty,
                [nameof(C3SettingsValues.AddonVersions)] = settings.AddonVersions ?? string.Empty
            });
            return process.Install.Addons.Addons
                .Where(addon => addon.Source != C3AddonSource.BuiltIn)
                .SelectMany(addon => new[] { "-c3-addon", Path.GetFullPath(addon.Directory) })
                .Concat(new[] { "-c3-settings", addonSettings })
                .Concat(process.Config.Server.DefaultEnabledAddons
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .SelectMany(id => new[] { "-c3-default-enabled-addon", id }))
                .ToArray();
        }

        // Process.Start needs the executable inside a macOS bundle, not the bundle directory.
        private static string ExecutablePath(string path)
        {
            path = Path.GetFullPath(path);
            if (!Directory.Exists(path) || !path.EndsWith(".app", System.StringComparison.OrdinalIgnoreCase))
                return path;
            string plist = Path.Combine(path, "Contents", "Info.plist");
            XElement? dictionary = XDocument.Load(plist).Root?.Element("dict");
            XElement? key = dictionary?.Elements("key").SingleOrDefault(element => element.Value == "CFBundleExecutable");
            if (key?.NextNode is not XElement value || value.Name.LocalName != "string" ||
                string.IsNullOrWhiteSpace(value.Value) || Path.GetFileName(value.Value) != value.Value)
                throw new InvalidDataException($"The app bundle {path} has no valid CFBundleExecutable.");
            string executable = value.Value;
            return Path.Combine(path, "Contents", "MacOS", executable);
        }

#if UNITY_EDITOR
        // Kept in this project's UserSettings/, so an editor never starts
        // another worktree's build.
        public static bool Enabled(C3EditorPreferences preferences) =>
            preferences.Get(EnabledKey) == bool.TrueString;

        public static void SetEnabled(C3EditorPreferences preferences, bool value) =>
            preferences.Set(EnabledKey, value.ToString());

        // Empty selects this project's DefaultExecutable.
        public static string Executable(C3EditorPreferences preferences)
        {
            string? configured = preferences.Get(ExecutableKey);
            return Path.GetFullPath(string.IsNullOrEmpty(configured) ? DefaultExecutable : configured);
        }

        public static void SetExecutable(C3EditorPreferences preferences, string value) =>
            preferences.Set(ExecutableKey, value);
#endif

        // The executable to start as the child server, or null to run the
        // server in this process.
        public static string? ResolveExecutable(C3Process process)
        {
#if UNITY_EDITOR
            if (!Enabled(process.EditorPreferences))
            {
                return null;
            }

            string path = ExecutablePath(Executable(process.EditorPreferences));
            if (File.Exists(path))
            {
                return path;
            }

            Debug.LogWarning(
                $"C3 server executable {path} is missing; the server runs in-process.");
            return null;
#else
            return process.Config.Dev.InProcessServer ? null : PlayerServerExecutable(process);
#endif
        }

        // A LAN room always runs its server in a child process; the editor
        // uses the built player. Null when there is none.
        public static string? ResolveLanExecutable(C3Process process)
        {
#if UNITY_EDITOR
            string path = ExecutablePath(Executable(process.EditorPreferences));
            return File.Exists(path) ? path : null;
#else
            return PlayerServerExecutable(process);
#endif
        }

#if !UNITY_EDITOR
        private static string PlayerServerExecutable(C3Process process)
        {
#if UNITY_STANDALONE_OSX
            return ExecutablePath(Path.Combine(Application.dataPath, "Helpers", "C3Server.app"));
#else
            return process.Config.AppImage ?? process.Config.CommandLine.Executable;
#endif
        }
#endif
    }
}
