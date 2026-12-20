// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Runtime
{
    public static class C3GraphicsBackends
    {
        // ProjectSettings lists exactly these APIs per standalone target, in
        // this order, with Automatic off: the player ships every one a player
        // may pick.
        public static C3GraphicsBackend[] Supported(RuntimePlatform platform) => platform switch
        {
            RuntimePlatform.WindowsPlayer or RuntimePlatform.WindowsEditor => new[]
                { C3GraphicsBackend.Automatic, C3GraphicsBackend.Direct3D11, C3GraphicsBackend.Direct3D12 },
            RuntimePlatform.LinuxPlayer or RuntimePlatform.LinuxEditor => new[]
                { C3GraphicsBackend.Automatic, C3GraphicsBackend.Vulkan },
            RuntimePlatform.OSXPlayer or RuntimePlatform.OSXEditor => new[]
                { C3GraphicsBackend.Automatic, C3GraphicsBackend.Metal },
            _ => new[] { C3GraphicsBackend.Automatic }
        };

        // Automatic and one API are no choice: Settings offer none.
        public static bool HasChoice(RuntimePlatform platform) => Supported(platform).Length > 2;

        // Automatic is the first API listed, Unity's default.
        public static bool RequiresRestart(C3GraphicsBackend selection, RuntimePlatform platform, GraphicsDeviceType running)
        {
            if (!HasChoice(platform) || running == GraphicsDeviceType.Null) return false;
            C3GraphicsBackend backend = selection == C3GraphicsBackend.Automatic ? Supported(platform)[1] : selection;
            return Device(backend) != running;
        }

        public static GraphicsDeviceType Device(C3GraphicsBackend backend) => backend switch
        {
            C3GraphicsBackend.Direct3D11 => GraphicsDeviceType.Direct3D11,
            C3GraphicsBackend.Direct3D12 => GraphicsDeviceType.Direct3D12,
            C3GraphicsBackend.Vulkan => GraphicsDeviceType.Vulkan,
            C3GraphicsBackend.Metal => GraphicsDeviceType.Metal,
            _ => throw new ArgumentOutOfRangeException(nameof(backend))
        };

        // The launcher that started this player, or null
        // where none ships beside it, as in the editor.
        public static string? Launcher(C3Config config)
        {
            if (Application.isEditor) return null;
            string executableDirectory = Path.GetDirectoryName(config.CommandLine.Executable) ?? string.Empty;
            string? launcher = Application.platform switch
            {
                RuntimePlatform.WindowsPlayer => Path.Combine(config.ApplicationDirectory, "C3.exe"),
                RuntimePlatform.LinuxPlayer => config.AppImage ?? Path.Combine(executableDirectory, "C3"),
                RuntimePlatform.OSXPlayer => Path.Combine(Application.dataPath, "MacOS", "C3Launcher"),
                _ => null
            };
            return launcher != null && File.Exists(launcher) ? launcher : null;
        }

        // The player's own arguments for the launcher, which adds the saved
        // backend's flag only when none is given: the running one's goes.
        // A scenario the game was started with plays once: the restart drops it.
        public static string RestartArguments(IReadOnlyList<string> arguments)
        {
            var kept = new List<string>();
            for (int index = 1; index < arguments.Count; index++)
            {
                string argument = arguments[index];
                string key = argument.TrimStart('-').Split('=')[0];
                if (argument.StartsWith("-", StringComparison.Ordinal) && key.Equals("c3-scenario", StringComparison.OrdinalIgnoreCase))
                {
                    if (!argument.Contains('=')) index++;
                    continue;
                }
                if (IsEngineFlag(argument) || index == 1 && C3CommandLine.DroppedScript(arguments) != null) continue;
                kept.Add(argument);
            }
            return string.Join(" ", kept.Select(C3CommandLine.Quote));
        }

        private static bool IsEngineFlag(string argument) => argument.ToLowerInvariant() switch
        {
            "-force-d3d11" or "-force-d3d12" or "-force-vulkan" or "-force-metal" or "-force-glcore" => true,
            _ => false
        };
    }
}
