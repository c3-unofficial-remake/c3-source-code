// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3UI.Localization;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    /// <summary>
    /// The mainframe dialog: a title band, a content slot inset by the frame
    /// art, and a close button slot. It owns overlay, focus, and dismissal, and
    /// fits its shell to the viewport when a design size is authored.
    /// </summary>
    [UxmlElement]
    public partial class C3Modal : VisualElement
    {
        private readonly VisualElement shell;
        private readonly Label title;
        private readonly VisualElement content;
        private readonly C3CloseButton close;
        private Vector2 designSize;
        private bool open;
        // The session whose open modals list this one while it is shown.
        private C3SessionUi? shownIn;
        private bool showClose = true;

        public C3Modal() : this(string.Empty) { }

        public C3Modal(string title)
        {
            AddToClassList("c3-modal");
            focusable = true;
            styleSheets.Add(Resources.Load<StyleSheet>("C3Panels")
                ?? throw new InvalidOperationException("C3Panels.uss is missing."));
            VisualTreeAsset template = Resources.Load<VisualTreeAsset>("C3Modal")
                ?? throw new InvalidOperationException("C3Modal.uxml is missing.");
            template.CloneTree(this);
            Viewport = this.Q<C3ScrollView>("viewport");
            Viewport.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            shell = this.Q<VisualElement>("shell");
            shell.AddToClassList(C3UiScale.WindowClass);
            this.title = this.Q<Label>("title");
            content = this.Q<VisualElement>("content");
            close = this.Q<C3CloseButton>("close");
            close.clicked += RequestDismissal;
            Title = title;
            ShowClose = true;
            C3UiScale.KeepFitted(this, Fit, Viewport.contentViewport);
            // A fitted shell never scrolls the overlay; the wheel belongs to lists inside it.
            Viewport.contentViewport.RegisterCallback<WheelEvent>(evt =>
            {
                if (designSize.x > 0 && designSize.y > 0) evt.StopPropagation();
            });
            RegisterCallback<AttachToPanelEvent>(_ =>
            {
                if (open && shownIn == null)
                {
                    shownIn = C3ControlsRoot.SessionOf(this)?.Ui;
                    shownIn?.ShowModal(this);
                }
                Fit();
                C3OpeningFocus.Schedule(this, () =>
                {
                    if (!string.IsNullOrEmpty(PrimaryControl)) return PrimaryControl;
                    for (VisualElement ancestor = parent; ancestor != null; ancestor = ancestor.parent)
                        if (ancestor is C3Screen screen && !string.IsNullOrEmpty(screen.PrimaryControl))
                            return screen.PrimaryControl;
                    return string.Empty;
                });
            });
            RegisterCallback<DetachFromPanelEvent>(_ =>
            {
                // A controls root can leave its panel and return with the same window.
                if (parent == null) open = false;
                Untrack();
            });
            C3Layers.Register(this, () =>
            {
                RequestDismissal();
                return true;
            });
        }

        public C3ScrollView Viewport { get; }
        /// <summary>The sized mainframe box: frame art, title, content, and close button.</summary>
        public VisualElement Shell => shell;
        public C3CloseButton CloseButton => close;
        public override VisualElement contentContainer => content ?? this;
        public event Action? Closed;
        public event Action? DismissRequested;
        public Func<bool>? CanDismiss { get; set; }
        [UxmlAttribute]
        public string PrimaryControl { get; set; } = string.Empty;

        [UxmlAttribute]
        public string Title
        {
            get => title.text;
            set => C3UiText.Apply(title, value ?? string.Empty);
        }

        public void SetTitleKey(string key, string fallback) => C3UiText.ApplyKey(title, key, fallback);

        [UxmlAttribute]
        public bool ShowClose
        {
            get => showClose;
            set
            {
                showClose = value;
                close.style.display = value ? DisplayStyle.Flex : DisplayStyle.None;
            }
        }

        /// <summary>
        /// The authored shell size. When set, the shell is scaled so its useful
        /// bounds (frame art without the baked shadow) fill the viewport.
        /// </summary>
        [UxmlAttribute("design-size")]
        public Vector2 DesignSize
        {
            get => designSize;
            set
            {
                designSize = value;
                bool fitted = value.x > 0 && value.y > 0;
                EnableInClassList("c3-modal-fitted", fitted);
                Viewport.verticalScrollerVisibility = fitted ? ScrollerVisibility.Hidden : ScrollerVisibility.Auto;
                Fit();
            }
        }

        /// <summary>Visible frame and controls, excluding the mainframe's baked shadow.</summary>
        public static Rect GetUsefulBounds(Vector2 size) =>
            // The original's mainframe edges become opaque at 104px; the title rises to 80px.
            new(104, 80, size.x - 208, size.y - 184);

        public void Fit()
        {
            if (designSize.x <= 0 || designSize.y <= 0) return;
            // Also before the first layout: the shell waits at its design size.
            Vector2 viewport = Viewport.contentViewport.contentRect.size;
            C3UiScale.Of(this)?.FitDesign(shell, viewport, designSize, GetUsefulBounds(designSize));
            Viewport.scrollOffset = Vector2.zero;
        }

        public void Show(C3ControlsRoot host)
        {
            if (open && parent != null) return;
            // A screen's own window is a modal that was never shown; only a
            // shown one blocks another.
            C3SessionUi? ui = C3ControlsRoot.SessionOf(host)?.Ui;
            if (ui?.OpenModals.Any(modal => modal.parent == host) == true)
                throw new InvalidOperationException("Close the current modal before opening another.");

            // The screen behind stays enabled and opaque, only dimmed by the
            // scrim: the full-screen overlay takes every pointer event and focus
            // stays inside the modal. Disabling it would cascade the
            // .unity-disabled opacity through its whole tree.
            open = true;
            shownIn = ui;
            ui?.ShowModal(this);
            host.Add(this);
        }

        public void Close()
        {
            if (!open) return;

            Release();
            RemoveFromHierarchy();
            Closed?.Invoke();
        }

        private void Release()
        {
            open = false;
            Untrack();
        }

        private void Untrack()
        {
            shownIn?.HideModal(this);
            shownIn = null;
        }

        public void RequestDismissal()
        {
            if (CanDismiss?.Invoke() == false) return;
            if (open)
            {
                Close();
                return;
            }

            DismissRequested?.Invoke();
        }
    }
}
