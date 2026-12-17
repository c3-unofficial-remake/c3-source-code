// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;

namespace C3Presentation
{
    // A virtual mouse and keyboard for measurements. Their state goes through
    // the Input System like hardware input, so selection, commands and the
    // interface see the same device reads a player's input produces. A state
    // set during a frame is read by the systems in the next frame.
    internal sealed class C3InputFlowDriver : IDisposable
    {
        private readonly Mouse mouse;
        private readonly Keyboard keyboard;
        private readonly InputSettings.BackgroundBehavior backgroundBehavior;
#if UNITY_EDITOR
        private readonly InputSettings.EditorInputBehaviorInPlayMode editorBehavior;
#endif
        private Vector2 position;
        private readonly C3Runtime.C3Process process;

        public C3InputFlowDriver(C3Runtime.C3Process process)
        {
            this.process = process;
            // A measurement runs unattended; the window may lose focus.
            backgroundBehavior = InputSystem.settings.backgroundBehavior;
            InputSystem.settings.backgroundBehavior = InputSettings.BackgroundBehavior.IgnoreFocus;
#if UNITY_EDITOR
            editorBehavior = InputSystem.settings.editorInputBehaviorInPlayMode;
            InputSystem.settings.editorInputBehaviorInPlayMode =
                InputSettings.EditorInputBehaviorInPlayMode.AllDeviceInputAlwaysGoesToGameView;
#endif
            mouse = InputSystem.AddDevice<Mouse>("C3 Flow Mouse");
            keyboard = InputSystem.AddDevice<Keyboard>("C3 Flow Keyboard");
            mouse.MakeCurrent();
            keyboard.MakeCurrent();
            process.InputFlow = this;
        }

        public Vector2 Position => position;

        public void Pointer(Vector2 screenPosition, bool left = false, bool right = false, float scroll = 0f, bool middle = false)
        {
            MouseState state = new()
            {
                position = screenPosition,
                delta = screenPosition - position,
                scroll = new Vector2(0f, scroll)
            };
            state = state.WithButton(MouseButton.Left, left).WithButton(MouseButton.Right, right).WithButton(MouseButton.Middle, middle);
            position = screenPosition;
            InputSystem.QueueStateEvent(mouse, state);
            mouse.MakeCurrent();
        }

        public void Keys(params Key[] held)
        {
            InputSystem.QueueStateEvent(keyboard, new KeyboardState(Array.FindAll(held, key => key != Key.None)));
            keyboard.MakeCurrent();
        }

        // A typed character, as a layout delivers it.
        public void Text(char character)
        {
            InputSystem.QueueTextEvent(keyboard, character);
            keyboard.MakeCurrent();
        }

        public void Dispose()
        {
            if (process.InputFlow == this) process.InputFlow = null;
            InputSystem.RemoveDevice(mouse);
            InputSystem.RemoveDevice(keyboard);
            InputSystem.settings.backgroundBehavior = backgroundBehavior;
#if UNITY_EDITOR
            InputSystem.settings.editorInputBehaviorInPlayMode = editorBehavior;
#endif
        }
    }
}
