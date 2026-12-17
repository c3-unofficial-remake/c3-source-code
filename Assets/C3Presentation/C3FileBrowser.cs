// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Threading;
using C3Runtime;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace C3Presentation
{
    internal static class C3FileBrowser
    {
        // Creates the folder, then shows it or selects a file in the platform file browser.
        public static void Open(string folder, string? selectedFile = null) =>
            C3Background.Run("file browser", () => OpenAsync(folder, selectedFile), CancellationToken.None);

        private static async Task OpenAsync(string folder, string? selectedFile = null)
        {
            try
            {
                Directory.CreateDirectory(folder);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Debug.LogWarning($"C3 cannot create {folder}: {exception.Message}");
                return;
            }

            bool windows = Application.platform is RuntimePlatform.WindowsEditor or RuntimePlatform.WindowsPlayer;
            if (selectedFile != null && RevealCommand(selectedFile, Application.platform) is { } command)
            {
                if (windows)
                {
                    if (OpenShown(command.FileName, command.Arguments, $"reveal {selectedFile}")) return;
                }
                else
                {
                    try
                    {
                        using C3ChildProcess process = C3ChildProcess.Start(command.FileName, command.Arguments, null,
                            redirect: false);
                        if (Application.platform is not (RuntimePlatform.LinuxEditor or RuntimePlatform.LinuxPlayer)) return;
                        int exitCode = await process.Exited;
                        if (exitCode == 0) return;
                        Debug.LogWarning($"C3 cannot reveal {selectedFile}: {command.FileName} exited with code {exitCode}.");
                    }
                    catch (IOException exception)
                    {
                        Debug.LogWarning($"C3 cannot reveal {selectedFile}: {exception.Message}");
                    }
                }
            }

            // Unity's OpenURL with a file URI opens Explorer at its default location instead of the folder.
            if (windows && OpenShown("explorer.exe", "\"" + Path.GetFullPath(folder) + "\"", $"open {folder}")) return;

            Application.OpenURL(new Uri(Path.GetFullPath(folder)).AbsoluteUri);
        }

        internal static ProcessStartInfo? RevealCommand(string file, RuntimePlatform platform)
        {
            string path = Path.GetFullPath(file);
            (string program, string arguments) = platform switch
            {
                RuntimePlatform.WindowsEditor or RuntimePlatform.WindowsPlayer => ("explorer.exe", "/select,\"" + path + "\""),
                RuntimePlatform.OSXEditor or RuntimePlatform.OSXPlayer => ("open", "-R \"" + path.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""),
                RuntimePlatform.LinuxEditor or RuntimePlatform.LinuxPlayer => ("dbus-send",
                    "--session --print-reply --reply-timeout=1000 --dest=org.freedesktop.FileManager1 " +
                    "/org/freedesktop/FileManager1 org.freedesktop.FileManager1.ShowItems array:string:\"" +
                    new Uri(path).AbsoluteUri.Replace(",", "%2C") + "\" string:\"\""),
                _ => (string.Empty, string.Empty)
            };
            return program.Length == 0 ? null : new ProcessStartInfo(program, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
        }

        // Explorer shown and with its command line as written (C3ChildProcess.Open).
        private static bool OpenShown(string program, string arguments, string action)
        {
            try
            {
                C3ChildProcess.Open(program, arguments);
                return true;
            }
            catch (IOException exception)
            {
                Debug.LogWarning($"C3 cannot {action}: {exception.Message}");
                return false;
            }
        }
    }
}
