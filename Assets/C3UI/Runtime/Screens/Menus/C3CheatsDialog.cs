// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Linq;
using C3UI.Controls;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    // A cheats dialog like Send Resources, around one page: the resources,
    // the environment or the rules. A HUD window, centred until dragged and
    // as tall as its page; every change applies at once. Only its close
    // button or Escape closes it.
    public sealed class C3CheatsDialog : VisualElement
    {
        private readonly float designWidth;
        private readonly float designHeight;

        // width: in HUD pixels, or 0 for the page's own; the height is the page's.
        // framed: the page sits on the dialog's skin; otherwise it brings its
        // own skins, side by side under the header, none inside another.
        internal C3CheatsDialog(string name, string titleKey, string titleFallback, VisualElement page, float width,
            bool framed = true, float height = 0)
        {
            designWidth = width;
            designHeight = height;
            this.name = name;
            Page = page;
            AddToClassList("c3-cheats-dialog");
            // It spans the screen to centre its window; only the window takes the pointer.
            pickingMode = PickingMode.Ignore;
            styleSheets.Add(Resources.Load<StyleSheet>("C3Cheats"));
            styleSheets.Add(Resources.LoadAll<StyleSheet>("C3CustomGameV2").Single(sheet => sheet.name == "C3CustomGameV2"));
            Window = new C3Metal { name = "cheats-dialog-window" };
            Add(Window);
            // A drag moves it off its centred place; centring again (the
            // screen resized) drops the drag.
            var header = new C3WindowHeader(titleKey, titleFallback, Window, this, fold) { name = "cheats-dialog-header" };
            header.Close.clicked += () => Closed?.Invoke();
            fold.clicked += () =>
            {
                Folded = !Folded;
                FoldToggled?.Invoke(Folded);
            };
            Window.Add(header);
            Window.Add(divider);
            if (framed)
            {
                var skin = new C3Skin { name = "cheats-dialog-body" };
                skin.Add(page);
                body = skin;
            }
            else body = page;
            Window.Add(body);
            Title = header.TitleLabel;
            this.header = header;

            C3Layers.Register(this, () =>
            {
                Closed?.Invoke();
                return true;
            });
            Window.style.position = Position.Absolute;
            if (width > 0) Window.style.width = width;
            if (height > 0) Window.style.height = height;
            // Its height is its page's, known once laid out.
            RegisterCallback<GeometryChangedEvent>(_ => Centre());
            Window.RegisterCallback<GeometryChangedEvent>(evt =>
            {
                if (evt.oldRect.height != evt.newRect.height && header.Dragged == Vector2.zero) Centre();
            });
        }

        public C3Metal Window { get; }
        public Label Title { get; }
        private readonly C3WindowHeader header;

        // An item on the header's right, before its close button.
        public void AddToHeader(VisualElement item) => header.Insert(header.IndexOf(header.Close), item);
        public VisualElement Page { get; }
        public event Action? Closed;

        // Folded, the window is its header alone, as wide as it was;
        // unfolded, it takes back its design height.
        public bool Folded
        {
            get => body.style.display == DisplayStyle.None;
            set
            {
                if (Folded == value) return;
                body.style.display = divider.style.display = value ? DisplayStyle.None : DisplayStyle.Flex;
                Window.style.height = value ? StyleKeyword.Auto : designHeight > 0 ? designHeight : StyleKeyword.Null;
                fold.Art = value ? "expand" : "unexpand";
            }
        }

        // The player folded or unfolded the window.
        public event Action<bool>? FoldToggled;

        private readonly C3ArtButton fold = new() { name = "cheats-dialog-fold", Art = "unexpand" };
        private readonly C3Rule divider = new();
        private readonly VisualElement body;

        private void Centre()
        {
            if (designHeight > 0 && contentRect.height > 0 && !Folded)
                Window.style.height = Mathf.Min(designHeight, contentRect.height);
            float height = Window.resolvedStyle.height;
            if (contentRect.width <= 0 || contentRect.height <= 0 || float.IsNaN(height) || height <= 0) return;
            float width = designWidth > 0 ? designWidth : Window.resolvedStyle.width;
            if (float.IsNaN(width) || width <= 0) return;
            Window.style.left = Mathf.Round((contentRect.width - width) / 2);
            Window.style.top = Mathf.Round((contentRect.height - height) / 2);
            header.Unmove(Window);
        }
    }
}
