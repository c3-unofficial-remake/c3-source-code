// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3UI.Controls;
using C3UI.Screens.Menu;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.UIElements;

namespace C3UI
{
    // A session's interface: the one layer stack across its
    // menu, HUD and tool-window panels, the pointer over them, and what its
    // menu and loading screens hold. Its session builds it and disposes it.
    public sealed class C3SessionUi : IDisposable
    {
        private C3SessionUi()
        {
        }

        // Its layers poll after each input update until Dispose.
        public static C3SessionUi Create()
        {
            var ui = new C3SessionUi();
            InputSystem.onAfterUpdate += ui.Layers.Poll;
            InputSystem.onEvent += ui.TypingEvent;
            InputSystem.onAfterUpdate += ui.TypingPoll;
            return ui;
        }

        // Keystroke-to-display latency in text fields.
        internal C3TypingLatency Typing { get; } = new();

        // Whether a text field on any of its panels has the keyboard focus.
        public bool IsTyping => Typing.Focused;

        private void TypingEvent(InputEventPtr eventPtr, InputDevice device)
        {
            if (device is Keyboard && eventPtr.IsA<TextEvent>()) Typing.Keystroke(eventPtr.time);
        }

        private void TypingPoll()
        {
            if (InputState.currentUpdateType is InputUpdateType.Editor or InputUpdateType.BeforeRender) return;
            if (Typing.Update(InputState.currentTime, FocusedText()) is { } line)
                Debug.Log($"{line} {C3Runtime.C3LogClock.Now}");
        }

        private string? FocusedText()
        {
            foreach (C3ControlsRoot root in Roots)
                if (root.panel?.focusController?.focusedElement is VisualElement focused &&
                    (focused as TextField ?? focused.GetFirstAncestorOfType<TextField>()) is { } field)
                    return field.value ?? "";
            return null;
        }

        // Escape, focus and Tab.
        public C3Layers Layers { get; } = new();

        // Whether the pointer is on the interface.
        public C3UiPointer Pointer { get; } = new();

        // The interface's click and chat sounds.
        public C3UiSounds Sounds { get; } = new();

        // Every controls root on a panel, in attach order; dialogs look across them for their window (C3Layers).
        internal List<C3ControlsRoot> Roots { get; } = new();

        // Every panel the session's interface draws on, the one drawn over
        // the others first: what a script's interface calls look across (C3UiQuery).
        public IEnumerable<VisualElement> Panels => Roots
            .Where(root => root.panel != null)
            .Select(root => root.panel)
            .Distinct()
            .OrderByDescending(panel => (panel as IRuntimePanel)?.panelSettings is { } settings ? settings.sortingOrder : float.MinValue)
            .Select(panel => panel.visualTree)
            .ToArray();

        private readonly Dictionary<VisualElement, bool> modals = new();
        internal IEnumerable<VisualElement> OpenModals => modals.Keys;
        internal void ShowModal(VisualElement element, bool allowsGameMenu = false) => modals[element] = allowsGameMenu;
        internal void HideModal(VisualElement element) => modals.Remove(element);
        public bool IsAnyModalOpen => modals.Count > 0;
        public bool IsGameMenuPassThrough => modals.Count > 0 && modals.Values.All(allowed => allowed);

        // Top menu bars on a panel (C3AppMenu).
        internal HashSet<C3AppMenu> TopBars { get; } = new();

        public bool IsTopBarVisible
        {
            get
            {
                foreach (C3AppMenu bar in TopBars)
                {
                    if (IsVisible(bar)) return true;
                }
                return false;
            }
        }

        private static bool IsVisible(VisualElement element)
        {
            if (element.panel == null || !C3Layers.Shown(element)) return false;
            if (element.style.visibility == Visibility.Visible) return true;
            if (element.style.visibility == Visibility.Hidden || element.resolvedStyle.visibility == Visibility.Hidden)
                return false;
            for (VisualElement? current = element.parent; current != null; current = current.parent)
            {
                if (current.style.visibility == Visibility.Visible) return true;
                if (current.style.visibility == Visibility.Hidden) return false;
            }
            return true;
        }

        // Loading screens on a panel (C3LoadingScreen).
        internal int LoadingScreens { get; set; }

        public bool IsLoadingScreenActive => LoadingScreens > 0;

        // The menu's view while it holds the input (C3MenuView).
        internal C3MenuView? Menu { get; set; }

        // Through this frame the menu still holds the input it let go.
        internal int MenuBlockedUntilFrame { get; set; } = -1;

        public bool IsMenuInputBlocked =>
            Menu?.HoldsInput == true ||
            (Application.isPlaying && Time.frameCount <= MenuBlockedUntilFrame);

        public void Dispose()
        {
            InputSystem.onAfterUpdate -= Layers.Poll;
            InputSystem.onEvent -= TypingEvent;
            InputSystem.onAfterUpdate -= TypingPoll;
        }
    }
}
