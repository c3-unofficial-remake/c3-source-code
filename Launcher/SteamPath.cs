// SPDX-License-Identifier: MIT

// Adapted from SteamPath 1.2.1: https://github.com/nex3/SteamPath
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Gameloop.Vdf;
using Gameloop.Vdf.Linq;

namespace SteamPath
{
    public static class SteamPath
    {
        // The Workshop content folder of an app in every library Steam lists (libraryfolders.vdf).
        public static IEnumerable<string> FindWorkshopRoots(uint appId)
        {
            foreach (string steamRoot in FindSteamRoots(CurrentPlatform()))
                foreach (string library in FindLibraries(steamRoot))
                    yield return Path.GetFullPath(Path.Combine(library, "steamapps", "workshop", "content",
                        appId.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        public static string? Find(uint appId) => Find(appId, CurrentPlatform());

        internal static string? Find(uint appId, OSPlatform platform)
        {
            foreach (string steamRoot in FindSteamRoots(platform))
            {
                foreach (string library in FindLibraries(steamRoot))
                {
                    string manifest = Path.Combine(
                        library,
                        "steamapps",
                        $"appmanifest_{appId}.acf");
                    if (!File.Exists(manifest))
                    {
                        continue;
                    }

                    VProperty app = VdfConvert.Deserialize(File.ReadAllText(manifest));
                    VToken? installToken = app.Value["installdir"];
                    string? installDirectory = installToken?.Value<string>();
                    if (string.IsNullOrWhiteSpace(installDirectory))
                    {
                        throw new InvalidDataException(
                            $"Steam manifest {manifest} has no install directory.");
                    }
                    string path = Path.Combine(library, "steamapps", "common", installDirectory);
                    if (Directory.Exists(path))
                    {
                        return Path.GetFullPath(path);
                    }
                }
            }

            return null;
        }

        // Chosen at run time, not by Unity's defines: the launcher compiles
        // this file too.
        private static OSPlatform CurrentPlatform() =>
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? OSPlatform.Windows
            : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? OSPlatform.OSX
            : OSPlatform.Linux;

        private static IEnumerable<string> FindSteamRoots(OSPlatform platform)
        {
            HashSet<string> roots = new(StringComparer.OrdinalIgnoreCase);

            if (platform == OSPlatform.Windows)
            {
                AddIfDirectory(roots, ReadWindowsSteamRoot());
                AddIfDirectory(
                    roots,
                    Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                        "Steam"));
                AddIfDirectory(
                    roots,
                    Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                        "Steam"));
                return roots;
            }

            string home = Home();
            if (platform == OSPlatform.OSX)
            {
                AddIfDirectory(roots, Path.Combine(home, "Library", "Application Support", "Steam"));
                return roots;
            }

            AddIfDirectory(roots, Path.Combine(home, ".steam", "root"));
            AddIfDirectory(roots, Path.Combine(home, ".steam", "steam"));
            AddIfDirectory(roots, Path.Combine(home, ".local", "share", "Steam"));
            AddIfDirectory(
                roots,
                Path.Combine(
                    home,
                    ".var",
                    "app",
                    "com.valvesoftware.Steam",
                    "data",
                    "Steam"));
            return roots;
        }

        // Not SpecialFolder.Personal: .NET maps it to the documents folder on
        // Linux and macOS, where Unity's Mono maps it to the home.
        internal static string Home()
        {
            string? home = Environment.GetEnvironmentVariable("HOME");
            return string.IsNullOrEmpty(home) ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : home!;
        }

        private static string? ReadWindowsSteamRoot() =>
            ReadRegistryString(machine: false, @"Software\Valve\Steam", "SteamPath");

        internal static string? ReadLocalMachineString(string subKey, string valueName) =>
            ReadRegistryString(machine: true, subKey, valueName);

        // A plain string value only, as RegGetValue's REG_SZ filter read it.
        private static string? ReadRegistryString(bool machine, string subKey, string valueName)
        {
            if (!OperatingSystem.IsWindows()) return null;
            using RegistryKey root = RegistryKey.OpenBaseKey(machine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser,
                RegistryView.Default);
            using RegistryKey? key = root.OpenSubKey(subKey);
            // GetValueKind throws for a missing value, so the value comes first.
            if (key?.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string { Length: > 0 } value)
                return null;
            return key.GetValueKind(valueName) == RegistryValueKind.String ? value : null;
        }

        private static IEnumerable<string> FindLibraries(string steamRoot)
        {
            HashSet<string> libraries = new(StringComparer.OrdinalIgnoreCase)
            {
                steamRoot
            };
            string libraryFolders = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(libraryFolders))
            {
                return libraries;
            }

            VProperty folders = VdfConvert.Deserialize(File.ReadAllText(libraryFolders));
            foreach (VProperty child in folders.Value.Cast<VProperty>())
            {
                try
                {
                    VToken? pathToken = child.Value["path"];
                    string? path = pathToken?.Value<string>();
                    AddIfDirectory(libraries, path);
                }
                catch (InvalidOperationException)
                {
                    string? path = child.Value.Value<string>();
                    AddIfDirectory(libraries, path);
                }
            }

            return libraries;
        }

        private static void AddIfDirectory(ISet<string> paths, string? path)
        {
            if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
            {
                paths.Add(Path.GetFullPath(path));
            }
        }
    }
}
