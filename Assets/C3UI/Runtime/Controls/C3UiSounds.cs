// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3UI.Controls.UnitControl;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    // The original's interface click: a mouse-down on an enabled button,
    // checkbox or select. Keys, hotkeys, list rows, sliders and the minimap
    // stay silent. A session's (C3SessionUi.Sounds); a control's is its
    // controls root's.
    public sealed class C3UiSounds
    {
        // The original's blank-material buttons, which its hook skips.
        public const string SilentClickClass = "c3-silent-click";

        internal C3UiSounds()
        {
        }

        public event Action? Clicked;
        // A chat line from someone else the player may not have seen.
        public event Action? ChatMessage;

        public void ChatReceived() => ChatMessage?.Invoke();

        // A teammate's ping on a room's or loading screen's map, heard as the
        // match's.
        public event Action? Ping;

        public void PingReceived() => Ping?.Invoke();

        // A followed replay player's click on the interface.
        public void Click() => Clicked?.Invoke();

        internal static void Register(C3ControlsRoot root) =>
            root.RegisterCallback<PointerDownEvent>(OnPointerDown, TrickleDown.TrickleDown);

        private static void OnPointerDown(PointerDownEvent evt)
        {
            VisualElement? control = null;
            for (var element = evt.target as VisualElement; element != null; element = element.parent)
            {
                if (element is C3ControlsRoot root)
                {
                    // Nested roots all see the event on its way down; the innermost one speaks.
                    if (root != evt.currentTarget || control == null) return;
                    break;
                }

                if (control == null && element is Button or Toggle) control = element;
            }

            if (control == null || !control.enabledInHierarchy || control.ClassListContains(SilentClickClass)) return;
            // The unit panel clicks on either button, as its right-click cancels production.
            if (evt.button == 0 || evt.button == 1 && control is C3CommandSlot)
                C3ControlsRoot.SessionOf((VisualElement)evt.currentTarget)?.Ui.Sounds.Click();
        }
    }
}
