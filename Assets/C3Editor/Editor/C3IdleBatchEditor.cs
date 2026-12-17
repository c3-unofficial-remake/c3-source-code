// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

// A batch-mode editor kept open for the Unity CLI under the No Throttling
// interaction mode runs its loop without pausing and burns a whole core while
// idle; a throttled one sleeps, but then a CLI command waits seconds for its
// next tick. An idle tick here sleeps instead, in short slices that end as
// soon as a CLI request waits for the main thread.
// Anything under way keeps full speed: Play Mode (every Director run and
// proof plays), compiling, importing, a test run and a CLI command.
// C3_EDITOR_IDLE_SLEEP=0 turns it off.
// The CLI server raises no event when a request arrives and exposes neither
// its main-thread queue nor its command count, so both are read by
// reflection; when they cannot be found the editor stays awake and says why.
[InitializeOnLoad]
internal static class C3IdleBatchEditor
{
    private const int SleepMilliseconds = 20;

    private static readonly PropertyInfo? server;
    private static readonly PropertyInfo? dispatcher;
    private static readonly FieldInfo? workQueue;
    private static readonly PropertyInfo? commandQueue;
    private static readonly FieldInfo? commandCount;

    private static object? watchedServer;
    private static ICollection? requests;
    private static object? commands;

    static C3IdleBatchEditor()
    {
        if (!Application.isBatchMode || Environment.GetEnvironmentVariable("C3_EDITOR_IDLE_SLEEP") == "0") return;
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        server = Type.GetType("Unity.Pipeline.Editor.PipelineServerStartup, Unity.Pipeline.Editor")
            ?.GetProperty("Server", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        Type? serverType = Type.GetType("Unity.Pipeline.BasePipelineServer, Unity.Pipeline");
        dispatcher = serverType?.GetProperty("Dispatcher", instance);
        workQueue = dispatcher?.PropertyType.GetField("m_WorkQueue", instance);
        commandQueue = serverType?.GetProperty("Queue", instance);
        commandCount = commandQueue?.PropertyType.GetField("m_Count", instance);
        if (server == null || dispatcher == null || workQueue == null || commandQueue == null || commandCount == null)
        {
            Debug.LogWarning("C3IdleBatchEditor: the Unity CLI server's request queue or command count was not found; the idle editor stays awake.");
            return;
        }

        EditorApplication.update += Tick;
    }

    private static void Tick()
    {
        if (Busy()) return;
        Stopwatch clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < SleepMilliseconds && (requests == null || requests.Count == 0))
            Thread.Sleep(1);
    }

    private static bool Busy()
    {
        if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling ||
            EditorApplication.isUpdating || C3TestSettingsSandbox.RunActive ||
            C3Director.Status.StartsWith("running", StringComparison.Ordinal))
            return true;

        object? current = server!.GetValue(null);
        if (!ReferenceEquals(current, watchedServer))
        {
            watchedServer = current;
            requests = current == null ? null : (ICollection?)workQueue!.GetValue(dispatcher!.GetValue(current));
            commands = current == null ? null : commandQueue!.GetValue(current);
        }

        return requests is { Count: > 0 } || (commands != null && (int)commandCount!.GetValue(commands) > 0);
    }
}
