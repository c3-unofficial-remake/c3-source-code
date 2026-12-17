// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine;
using UnityEngine.InputSystem;

namespace C3Runtime
{
    // The original's Ctrl is the Ctrl key, on macOS too: hotkeys, selection,
    // orders, the camera and chat read keyboard.ctrlKey. One exception: on
    // macOS Ctrl+click is a secondary click, so a mouse click on a unit
    // control panel cell (queueing more units, narrowing a selection) takes
    // Command as Ctrl, in player and editor alike.
    public static class C3ControlKey
    {
        // The platform's; a process reads its keys as C3HotkeyInput.MacOS
        // says, which tests set.
        public static readonly bool MacOS =
            Application.platform is RuntimePlatform.OSXPlayer or RuntimePlatform.OSXEditor;

        // Ctrl for a mouse click on a unit control panel cell only.
        public static bool CellControlPressed(Keyboard keyboard, bool macOS) =>
            keyboard.ctrlKey.isPressed || CommandHeld(keyboard, macOS);

        // Ctrl, Command on macOS, with a left drag on a map: a line.
        public static bool DrawPressed(Keyboard keyboard, bool macOS) =>
            keyboard.ctrlKey.isPressed || CommandHeld(keyboard, macOS);

        // macOS's Command is held: a hotkey modifier of its own there, so a
        // binding without it does not fire (Cmd+C is no plain C).
        public static bool CommandHeld(Keyboard keyboard, bool macOS) =>
            macOS && (keyboard.leftCommandKey.isPressed || keyboard.rightCommandKey.isPressed);

        // The map editor's chords (copy, paste, undo, duplicate) take
        // Command on macOS, as every Mac app's do.
        public static bool EditChordHeld(Keyboard keyboard, bool macOS) =>
            macOS ? CommandHeld(keyboard, macOS) : keyboard.ctrlKey.isPressed;

        // Command chords macOS keeps for itself (quit, hide, minimise, app and
        // window switching, Spotlight): no binding takes them.
        public static bool IsSystemChord(C3HotkeyChord chord) =>
            chord.Command && chord.Key is Key.Q or Key.H or Key.M or Key.Tab or Key.Space or Key.Backquote;
    }
}
