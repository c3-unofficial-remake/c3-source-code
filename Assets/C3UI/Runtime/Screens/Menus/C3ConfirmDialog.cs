// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3UI.Controls;
using C3UI.Localization;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    /// <summary>
    /// A small paper asking to confirm an action, centred over a scrim on top
    /// of everything in its controls root (<see cref="Open"/>), at the scale
    /// of the topmost window under it. Escape cancels. Texts are localizable
    /// sources (<c>@key</c> or plain text).
    /// </summary>
    public sealed class C3ConfirmDialog : C3Screen
    {
        public C3ConfirmDialog(string title, string message, string confirm, string cancel)
        {
            AddToClassList("c3-confirm-dialog");
            PrimaryControl = "cancel";
            styleSheets.Add(Resources.Load<StyleSheet>("C3Menu")
                ?? throw new InvalidOperationException("C3Menu.uss is missing."));
            focusable = true;
            (Resources.Load<VisualTreeAsset>("C3ConfirmDialog")
                ?? throw new InvalidOperationException("C3ConfirmDialog.uxml is missing.")).CloneTree(this);
            Paper = this.Q<C3Paper>("paper");
            C3UiText.Apply(this.Q<Label>("title"), title);
            C3UiText.Apply(this.Q<Label>("message"), message);
            ConfirmButton = this.Q<C3Button>("confirm");
            ConfirmButton.Caption = confirm;
            ConfirmButton.clicked += () => Confirmed?.Invoke();
            CancelButton = this.Q<C3Button>("cancel");
            CancelButton.Caption = cancel;
            CancelButton.clicked += () => Cancelled?.Invoke();
            C3Layers.Register(this, () =>
            {
                Cancelled?.Invoke();
                return true;
            });
            // A wrapping label would size the paper by its unwrapped text.
            VisualElement buttons = this.Q("buttons");
            buttons.RegisterCallback<GeometryChangedEvent>(_ =>
            {
                float width = Mathf.Max(buttons.layout.width, TextWidth);
                foreach (string label in new[] { "title", "message" }) this.Q<Label>(label).style.width = width;
            });
        }

        // The text of the original's narrowest paper: 354px less its 30px
        // sides. The paper's own sides are on the spacing scale.
        private const float NarrowestTextWidth = 294;

        /// <summary>The texts' least width; the button row widens them further.</summary>
        public float TextWidth { get; set; } = NarrowestTextWidth;

        /// <summary>
        /// Opens the paper on the top layer of the owner's controls root
        /// (C3Layers.Open); it goes, cancelled, when the owner leaves the
        /// panel. Hosts never place or scale it themselves.
        /// </summary>
        public void Open(VisualElement owner) => C3Layers.Open(this, Paper, owner, () => Cancelled?.Invoke());

        // Additional actions precede Cancel; the primary action stays last.
        public C3Button AddAction(string caption, Action action)
        {
            C3Button button = new() { Caption = caption };
            button.clicked += action;
            CancelButton.parent.Insert(CancelButton.parent.IndexOf(CancelButton), button);
            return button;
        }

        public C3Paper Paper { get; }
        public C3Button ConfirmButton { get; }
        public C3Button CancelButton { get; }
        public event Action? Confirmed;
        public event Action? Cancelled;
    }
}
