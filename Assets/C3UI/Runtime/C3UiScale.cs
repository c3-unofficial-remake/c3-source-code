// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Runtime;
using UnityEngine;
using UnityEngine.UIElements;
using C3UI.Controls;

namespace C3UI
{
    // One scale for every runtime screen: the display's scale times the
    // interface scale preference. Screens that must fit the viewport cap it.
    public sealed class C3UiScale : IDisposable
    {
        /// <summary>Marks an element drawn at a window's scale; a confirmation opened over it takes that scale.</summary>
        public const string WindowClass = "c3-window";

        private const float DisplayRefreshSeconds = 1f;
        private readonly C3DisplayScale display;
        private readonly C3Settings settings;
        private float nextDisplayRefresh;
        private event Action? DisplayChanged;

        public C3UiScale(C3DisplayScale display, C3Settings settings)
        {
            this.display = display;
            this.settings = settings;
        }

        public event Action? Changed
        {
            add
            {
                settings.Changed += value;
                DisplayChanged += value;
            }
            remove
            {
                settings.Changed -= value;
                DisplayChanged -= value;
            }
        }

        public float Multiplier => display.Current * settings.Current.InterfaceScale;

        /// <summary>
        /// The scale of a full-screen menu on a viewport this high: the
        /// interface scale times the display's scale or the viewport's height
        /// over the 1080-line design, whichever is larger.
        /// </summary>
        // A menu is composed against the screen rather than read beside a
        // match, so a tall screen draws it larger even where the system keeps
        // its scale at 1, as the original's menu doubles on tall screens.
        public float MenuMultiplier(float viewportHeight) =>
            Mathf.Max(display.Current, viewportHeight / MenuDesignHeight) * settings.Current.InterfaceScale;

        public const float MenuDesignHeight = 1080;

        /// <summary>
        /// Draws the interface as on a display of this scale until disposed,
        /// whatever the window's display is: a recording's video is a screen
        /// of its own size.
        /// </summary>
        public IDisposable PinDisplay(float scale)
        {
            float? previous = display.Override;
            display.Override = scale;
            DisplayChanged?.Invoke();
            return new Subscription(() =>
            {
                display.Override = previous;
                DisplayChanged?.Invoke();
            });
        }

        public void Initialize()
        {
            Application.onBeforeRender -= RefreshDisplay;
            Application.onBeforeRender += RefreshDisplay;
        }

        public void Dispose() => Application.onBeforeRender -= RefreshDisplay;

        // Moving the window to another display, or changing its scaling,
        // changes the display scale without any settings change.
        private void RefreshDisplay()
        {
            if (Time.unscaledTime < nextDisplayRefresh) return;
            nextDisplayRefresh = Time.unscaledTime + DisplayRefreshSeconds;
            if (display.Refresh()) DisplayChanged?.Invoke();
        }

        /// <summary>The scale of the process behind the element's controls root; null off one.</summary>
        public static C3UiScale? Of(VisualElement element) => C3ControlsRoot.ProcessOf(element)?.UiScale;

        public float Fit(
            float viewportWidth,
            float viewportHeight,
            float designWidth,
            float designHeight,
            float viewportMargin = 0)
        {
            // Before layout the viewport is NaN, which Mathf.Min would skip.
            if (!(viewportWidth > viewportMargin) || !(viewportHeight > viewportMargin) ||
                designWidth <= 0 || designHeight <= 0)
                return 0;

            return Mathf.Min(
                Multiplier,
                (viewportWidth - viewportMargin) / designWidth,
                (viewportHeight - viewportMargin) / designHeight);
        }

        /// <summary>
        /// Runs <paramref name="fit"/> whenever one of <paramref name="resized"/>
        /// (else <paramref name="owner"/>) changes geometry, and on every scale
        /// change while the owner is on a panel; disposing stops both. An
        /// authored frame fits by its design size (<see cref="FitDesign(VisualElement, Vector2, Vector2, Rect)"/>);
        /// a dialog's paper fits by its measured layout (C3Layers). The scale
        /// is the one of the owner's controls root (<see cref="Of"/>), read
        /// when it attaches: a control built from UXML has none before.
        /// </summary>
        public static IDisposable KeepFitted(VisualElement owner, Action fit, params VisualElement[] resized)
        {
            C3UiScale? followed = null;
            void Follow()
            {
                Unfollow();
                followed = Of(owner);
                if (followed != null) followed.Changed += fit;
            }
            void Unfollow()
            {
                if (followed != null) followed.Changed -= fit;
                followed = null;
            }
            EventCallback<GeometryChangedEvent> geometry = _ => fit();
            EventCallback<AttachToPanelEvent> attached = _ => Follow();
            EventCallback<DetachFromPanelEvent> detached = _ => Unfollow();
            VisualElement[] measured = resized.Length > 0 ? resized : new[] { owner };
            foreach (VisualElement element in measured) element.RegisterCallback(geometry);
            owner.RegisterCallback(attached);
            owner.RegisterCallback(detached);
            if (owner.panel != null) Follow();
            return new Subscription(() =>
            {
                Unfollow();
                foreach (VisualElement element in measured) element.UnregisterCallback(geometry);
                owner.UnregisterCallback(attached);
                owner.UnregisterCallback(detached);
            });
        }

        private sealed class Subscription : IDisposable
        {
            private Action? release;
            public Subscription(Action release) => this.release = release;

            public void Dispose()
            {
                release?.Invoke();
                release = null;
            }
        }

        /// <summary>
        /// Scales a container authored with a design size so that it fills the
        /// viewport, centered, capped by the UI scale.
        /// </summary>
        public void FitDesign(C3MaterialContainer container, Vector2 viewport)
        {
            Vector2 design = container.DesignSize;
            if (design.x <= 0 || design.y <= 0) return;
            FitDesign(container, viewport, design, new Rect(Vector2.zero, design));
        }

        /// <summary>
        /// Scales an element of <paramref name="designSize"/> so that its useful
        /// bounds fill the viewport, centered. The element becomes absolutely
        /// positioned inside its parent; until the viewport is known it waits
        /// unscaled at the parent's origin.
        /// </summary>
        public void FitDesign(VisualElement element, Vector2 viewport, Vector2 designSize, Rect useful)
        {
            // Layout rounds an element by its absolute position and keeps that
            // rounding while its subtree does not change. The first layout
            // already has the final size, and every later move is by whole
            // pixels, so no half-pixel child shifts on its first hover.
            float scale = Fit(viewport.x, viewport.y, useful.width, useful.height);
            if (scale <= 0 || !float.IsFinite(scale))
            {
                element.style.position = Position.Absolute;
                element.style.width = designSize.x;
                element.style.height = designSize.y;
                element.style.transformOrigin = new TransformOrigin(0, 0);
                element.style.translate = new Translate(0, 0);
                element.style.left = 0;
                element.style.top = 0;
                return;
            }
            Place(element, designSize, scale, (viewport - useful.size * scale) / 2 - useful.position * scale);
        }

        /// <summary>
        /// Draws an element of <paramref name="designSize"/> at
        /// <paramref name="scale"/> with its top left at
        /// <paramref name="position"/> in its parent, rounded to whole pixels
        /// (FitDesign).
        /// </summary>
        public static void Place(VisualElement element, Vector2 designSize, float scale, Vector2 position)
        {
            element.style.position = Position.Absolute;
            element.style.width = designSize.x;
            element.style.height = designSize.y;
            element.style.transformOrigin = new TransformOrigin(0, 0);
            element.style.translate = new Translate(0, 0);
            element.style.scale = new Scale(new Vector2(scale, scale));
            element.style.left = Mathf.Round(position.x);
            element.style.top = Mathf.Round(position.y);
        }
    }
}
