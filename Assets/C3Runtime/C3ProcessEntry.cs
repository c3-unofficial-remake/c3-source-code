// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using C3Presentation;
using C3World;
using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace C3Runtime
{
    // Where Unity starts a player: it builds the process root and hands it to
    // every host it starts. Unity's load hooks take no context, so the root
    // waits here between them; nothing else reads it.
    internal static class C3ProcessEntry
    {
        [C3ProcessShared("the player's process root, between Unity's load hooks, which take no context")]
        private static C3Process? process;

        // The hosts it started, one per process by nature; their quit hooks
        // go with the process.
        [C3ProcessShared("the process entry's headless host")]
        private static C3HeadlessHost? headless;
        [C3ProcessShared("the process entry's player host")]
        private static C3PlayerHost? player;
        [C3ProcessShared("the process entry's player performance host")]
        private static C3PlayerPerformanceHost? performance;
        [C3ProcessShared("the process's hang watchdog, one main thread per process")]
        private static C3HangWatchdog? watchdog;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        [C3ProcessShared("the process entry")]
        private static void Create()
        {
            End();
            // A match file's report runs alone, without a process root.
            if (!Application.isEditor && C3MatchReports.Requested(System.Environment.GetCommandLineArgs())) return;
            C3GameInstallation.CaptureBuild();
            process = C3Process.Create(C3ProcessOptions.ForPlayer());
            if (process.Config.Dev.ChildServer)
            {
                try
                {
                    C3ChildProcess.BindToParent();
                    C3ServerControl.OpenChildOutput();
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or FormatException)
                {
                    Debug.LogError($"C3 child server: {exception.Message}");
                    process.Dispose();
                    process = null;
                    Application.Quit(C3ServerExitCode.InvalidCommandLine);
                    return;
                }
            }
            if (process.Config.Dev.HangWatchdogSeconds > 0)
                watchdog = new C3HangWatchdog(TimeSpan.FromSeconds(process.Config.Dev.HangWatchdogSeconds),
                    () => C3SystemTimings.Updates, C3SystemTimings.Executing);
            Application.quitting += End;
#if UNITY_EDITOR
            AssemblyReloadEvents.beforeAssemblyReload += End;
            EditorApplication.playModeStateChanged += EndOnEditMode;
#endif
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSplashScreen)]
        [C3ProcessShared("the process entry")]
        private static void BeforeSplashScreen()
        {
            if (process == null) return;
            process.Settings.RecordOpenedWindow();
            // The menus' Lua stages run beside the splash and the scene load.
            C3MenuData.Prepare(process);
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        [C3ProcessShared("the process entry")]
        private static void BeforeSceneLoad()
        {
            C3MatchDatabase.Initialize();
            if (process == null)
            {
                if (!Application.isEditor && C3MatchReports.Requested(System.Environment.GetCommandLineArgs()))
                    C3MatchReports.Start(System.Environment.GetCommandLineArgs());
                return;
            }
            process.Settings.Initialize();
            if (!process.Presents) return;
            process.Graphics.Initialize();
            process.UiScale.Initialize();
            C3StartupSplash.Show(process);
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        [C3ProcessShared("the process entry")]
        private static void AfterSceneLoad()
        {
            if (process == null) return;
            process.Settings.ApplyInitialDisplay();
            C3PerformanceEnvironment.Log(process);
            C3DebugOverlay.Create(process);
            headless = C3HeadlessHost.Start(process);
            process.Online?.Start(process);
            player = C3PlayerHost.Start(process);
            performance = C3PlayerPerformanceHost.Start(process);
#if UNITY_INCLUDE_INSTRUMENTATION
            C3MatchLoadBenchmark.StartPlayer(process);
#endif
            C3UIHost.Open(process, menu => performance?.MenuOpened(menu));
        }

#if UNITY_EDITOR
        private static void EndOnEditMode(PlayModeStateChange change)
        {
            // Leaving play mode tears the game down in one frame.
            if (change == PlayModeStateChange.ExitingPlayMode) EndWatchdog();
            if (change == PlayModeStateChange.EnteredEditMode) End();
        }
#endif

        private static void End()
        {
            Application.quitting -= End;
#if UNITY_EDITOR
            AssemblyReloadEvents.beforeAssemblyReload -= End;
            EditorApplication.playModeStateChanged -= EndOnEditMode;
#endif
            EndWatchdog();
            // The reverse of AfterSceneLoad's start order.
            performance?.End();
            performance = null;
            player?.End();
            player = null;
            headless?.End();
            headless = null;
            C3Process? ended = process;
            process = null;
            ended?.Dispose();
            C3ServerControl.CloseChildOutput();
        }

        private static void EndWatchdog()
        {
            watchdog?.Dispose();
            watchdog = null;
        }
    }
}
