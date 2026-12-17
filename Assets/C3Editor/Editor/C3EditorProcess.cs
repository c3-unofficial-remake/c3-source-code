// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Runtime;
using UnityEditor;

// The editor's own process root, for menu items, windows, generators and the
// Director, which Unity calls without context. In Play Mode the player entry
// builds the game's (C3ProcessEntry); a test builds its own.
[InitializeOnLoad]
internal static class C3EditorProcess
{
    private static C3Process? process;
    private static C3Session? session;

    static C3EditorProcess()
    {
        AssemblyReloadEvents.beforeAssemblyReload += End;
        EditorApplication.quitting += End;
        EditorApplication.playModeStateChanged += EndOnEditMode;
    }

    internal static C3Process Process => process ??= C3Process.Create(C3ProcessOptions.ForPlayer());

    // The Director's game on that root: the match it launches, and a menu
    // host it shows over that match (C3UIHost.Create(session)).
    internal static C3Session Session => session ??= C3Session.Create(Process);

    // A test run's sandbox changes what the root is built from.
    internal static void Restart() => End();

    // Leaving Play Mode quits the application, which disposes the session
    // (C3Session.Create): the next one is built anew.
    private static void EndOnEditMode(PlayModeStateChange change)
    {
        if (change == PlayModeStateChange.EnteredEditMode) End();
    }

    private static void End()
    {
        session?.Dispose();
        session = null;
        process?.Dispose();
        process = null;
    }
}
