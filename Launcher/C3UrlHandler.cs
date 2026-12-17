// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using C3Runtime;
using Microsoft.Win32;

namespace C3Launcher
{
    // Makes this launcher the user's handler of c3:// links on every start,
    // so a moved install stays the one links start. Per
    // user, without elevation. macOS reads the scheme from the bundle's
    // Info.plist instead and hands links to the player itself.
    internal static class C3UrlHandler
    {
        internal const string DesktopFileName = "c3-url.desktop";
        internal const string SchemeMimeType = "x-scheme-handler/" + C3GameLink.Scheme;

        public static void Register(string launcher, Action<string> log)
        {
            try
            {
                if (OperatingSystem.IsWindows()) RegisterWindows(launcher);
                else if (OperatingSystem.IsLinux()) RegisterLinux(launcher, log);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                                  System.Security.SecurityException)
            {
                log($"C3 launcher: c3:// links are not registered: {exception.Message}");
            }
        }

        // The values under HKCU\Software\Classes: key, value name (empty for
        // the default), value.
        internal static IEnumerable<(string Key, string Name, string Value)> WindowsEntries(string launcher)
        {
            string root = @"Software\Classes\" + C3GameLink.Scheme;
            yield return (root, string.Empty, "URL:Cossacks 3 link");
            yield return (root, "URL Protocol", string.Empty);
            yield return (root + @"\DefaultIcon", string.Empty, $"\"{launcher}\",0");
            yield return (root + @"\shell\open\command", string.Empty, $"\"{launcher}\" \"%1\"");
        }

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        private static void RegisterWindows(string launcher)
        {
            foreach ((string key, string name, string value) in WindowsEntries(launcher))
            {
                using RegistryKey opened = Registry.CurrentUser.CreateSubKey(key, writable: true);
                if (opened.GetValue(name) as string != value) opened.SetValue(name, value, RegistryValueKind.String);
            }
        }

        // The desktop entry under the user's applications; hidden from menus.
        internal static string DesktopEntry(string launcher) => string.Join("\n",
            "[Desktop Entry]",
            "Type=Application",
            "Name=Cossacks 3 (C3) links",
            $"Exec={DesktopExecArgument(launcher)} %u",
            "NoDisplay=true",
            "Terminal=false",
            $"MimeType={SchemeMimeType};",
            string.Empty);

        // Quoted as the Desktop Entry spec's Exec wants, then escaped as its
        // string values do.
        internal static string DesktopExecArgument(string path)
        {
            var quoted = new StringBuilder("\"");
            foreach (char character in path)
            {
                if (character is '"' or '`' or '$' or '\\') quoted.Append('\\');
                quoted.Append(character);
            }
            quoted.Append('"');
            return quoted.ToString().Replace("\\", "\\\\");
        }

        internal static string? LinuxApplicationsFolder(Func<string, string?> variable)
        {
            string? data = variable("XDG_DATA_HOME");
            if (!string.IsNullOrEmpty(data) && Path.IsPathRooted(data)) return Path.Combine(data, "applications");
            string? home = variable("HOME");
            return string.IsNullOrEmpty(home) ? null : Path.Combine(home, ".local", "share", "applications");
        }

        private static void RegisterLinux(string launcher, Action<string> log)
        {
            string? folder = LinuxApplicationsFolder(Environment.GetEnvironmentVariable);
            if (folder == null)
            {
                log("C3 launcher: c3:// links are not registered: no HOME.");
                return;
            }

            string file = Path.Combine(folder, DesktopFileName);
            string entry = DesktopEntry(launcher);
            if (File.Exists(file) && File.ReadAllText(file) == entry) return;
            Directory.CreateDirectory(folder);
            File.WriteAllText(file, entry);
            try
            {
                using Process? process = Process.Start(new ProcessStartInfo("xdg-mime")
                {
                    ArgumentList = { "default", DesktopFileName, SchemeMimeType },
                    UseShellExecute = false
                });
                process?.WaitForExit(5000);
                if (process is { HasExited: true, ExitCode: not 0 })
                    log($"C3 launcher: xdg-mime could not make {DesktopFileName} the c3:// handler (exit {process.ExitCode}).");
            }
            catch (Win32Exception exception)
            {
                log($"C3 launcher: xdg-mime is missing ({exception.Message}); {file} names the c3:// handler, " +
                    "which desktops read without it.");
            }
        }
    }
}
