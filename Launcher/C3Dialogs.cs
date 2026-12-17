// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using C3Runtime;

namespace C3Launcher
{
    // The launcher's only UI: message boxes and a folder dialog, from
    // Windows' shell, osascript on macOS, and zenity or kdialog on Linux.
    // Where none can show, the text goes to stderr.
    internal sealed class C3Dialogs
    {
        private const string Title = "Cossacks 3";
        private const string FolderPrompt = "Pick the Cossacks 3 folder, the one that holds its data folder.";

        private C3Dialogs()
        {
        }

        // Null without a display.
        public static C3Dialogs? Create()
        {
            if (OperatingSystem.IsLinux() && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) &&
                string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
                return null;
            return new C3Dialogs();
        }

        // The picked folder; null when the player cancels. Throws when the
        // platform has no folder dialog to show.
        public string? PickFolder()
        {
            if (OperatingSystem.IsWindows()) return PickWindowsFolder();
            if (OperatingSystem.IsMacOS())
            {
                (int code, string output, string error) = Run("osascript",
                    "-e", "on run argv", "-e", "activate",
                    "-e", "POSIX path of (choose folder with prompt (item 1 of argv))", "-e", "end run", FolderPrompt);
                if (code == 0) return TrimFolder(output);
                if (error.Contains("User canceled")) return null;
                throw new InvalidOperationException($"No folder dialog could open: {error.Trim()}");
            }

            foreach (string[] command in new[]
                     {
                         new[] { "zenity", "--file-selection", "--directory" },
                         new[] { "kdialog", "--getexistingdirectory" }
                     })
            {
                if (TryRun(command, out int code, out string output))
                {
                    if (code == 0) return TrimFolder(output);
                    if (code == 1) return null;
                }
            }
            throw new InvalidOperationException("No folder dialog could open: neither zenity nor kdialog runs");
        }

        public void Message(string text, bool error = true)
        {
            if (OperatingSystem.IsWindows())
            {
                C3Platform.Message(Title, text, error);
                return;
            }

            IEnumerable<string[]> commands = OperatingSystem.IsMacOS()
                ? new[]
                {
                    new[]
                    {
                        "osascript", "-e", "on run argv", "-e", "activate",
                        "-e", $"display alert \"{Title}\" message (item 1 of argv) as {(error ? "critical" : "informational")}",
                        "-e", "end run", text
                    }
                }
                : new[]
                {
                    new[] { "zenity", error ? "--error" : "--info", "--no-markup", $"--title={Title}", $"--text={text}" },
                    new[] { "kdialog", "--title", Title, error ? "--error" : "--msgbox", text }
                };
            foreach (string[] command in commands)
                if (TryRun(command, out int code, out _) && code is 0 or 1)
                    return;
            Console.Error.WriteLine(text);
        }

        // Folders keep no trailing separator, so messages name them as typed.
        private static string TrimFolder(string output)
        {
            string folder = output.TrimEnd('\n');
            return folder.Length > 1 ? folder.TrimEnd('/') : folder;
        }

        // False when the tool is not installed or cannot open its window.
        private static bool TryRun(string[] command, out int code, out string output)
        {
            try
            {
                (code, output, _) = Run(command[0], command.Skip(1).ToArray());
                return code is 0 or 1;
            }
            catch (Win32Exception)
            {
                (code, output) = (-1, "");
                return false;
            }
        }

        private static (int Code, string Output, string Error) Run(string file, params string[] arguments)
        {
            var start = new ProcessStartInfo(file)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (string argument in arguments) start.ArgumentList.Add(argument);
            using Process process = Process.Start(start)!;
            var error = process.StandardError.ReadToEndAsync();
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return (process.ExitCode, output, error.Result);
        }

        private static string? PickWindowsFolder()
        {
            string? folder = C3Platform.PickFolder(out int failure);
            if (failure != 0) throw new InvalidOperationException($"No folder dialog could open: {Marshal.GetExceptionForHR(failure)?.Message}");
            return folder;
        }
    }
}
