// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3UI.Controls;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    /// <summary>
    /// A menu screen's navigation: a full-height column at the screen's left
    /// edge with the remake mark just above the logo, the screen's own buttons
    /// under them, and the build line in the bottom-right corner. Its
    /// children go under the logo. The workspace, if any, takes the room to
    /// the right.
    /// </summary>
    [UxmlElement]
    public partial class C3Sidebar : VisualElement
    {
        public const float DesignWidth = 350;
        private readonly C3Panel panel;
        private readonly VisualElement column;
        private readonly VisualElement? content;
        private VisualElement? workspace;
        private float? windowWidth;

        public C3Sidebar()
        {
            AddToClassList("c3-sidebar");
            pickingMode = PickingMode.Ignore;
            VisualTreeAsset template = Resources.Load<VisualTreeAsset>("C3Sidebar")
                ?? throw new InvalidOperationException("C3Sidebar.uxml is missing.");
            template.CloneTree(this);
            panel = this.Q<C3Panel>("sidebar-panel");
            column = this.Q("sidebar-column");
            column.AddToClassList(C3UiScale.WindowClass);
            content = this.Q("sidebar-content");
            // Centring swaps the logo and the mark for larger ones after Fit
            // has measured the old: the centred cap refits once they are laid out.
            C3UiScale.KeepFitted(this, Fit, this, this.Q("logo"), this.Q("remake-mark"));
        }

        public override VisualElement contentContainer => content ?? this;

        /// <summary>The scaled column, for papers that follow its scale.</summary>
        public VisualElement Column => column;

        /// <summary>
        /// Centres the column on the screen, with the main menu's larger logo,
        /// at the menu's scale (<see cref="C3UiScale.MenuMultiplier"/>).
        /// </summary>
        public bool Centered
        {
            get => ClassListContains("c3-sidebar-centered");
            set
            {
                EnableInClassList("c3-sidebar-centered", value);
                Fit();
            }
        }

        /// <summary>The element placed beside the column, where a screen's window stands.</summary>
        public VisualElement? Workspace
        {
            get => workspace;
            set
            {
                workspace?.RemoveFromClassList("c3-sidebar-workspace");
                workspace = value;
                workspace?.AddToClassList("c3-sidebar-workspace");
                Fit();
            }
        }

        /// <summary>A window narrower than the room beside the column: the workspace centres it.</summary>
        public float? WindowWidth
        {
            get => windowWidth;
            set
            {
                windowWidth = value;
                Fit();
            }
        }

        /// <summary>The 1920x1080 design's scale and the design size of the workspace's window.</summary>
        public event Action<float, Vector2>? Fitted;

        private void Fit()
        {
            C3UiScale? uiScale = C3UiScale.Of(this);
            if (uiScale == null) return;
            float scale = Centered
                ? CenteredScale(uiScale)
                : uiScale.Fit(contentRect.width, contentRect.height, 1920, 1080);
            if (!(scale > 0) || !float.IsFinite(scale)) return;
            Vector2 canvas = contentRect.size / scale;
            // The frame's padding does not scale: the column fills what is left.
            float padding = panel.resolvedStyle.paddingTop / scale;
            panel.style.width = DesignWidth * scale;
            column.style.width = DesignWidth - 2 * padding;
            column.style.height = canvas.y - 2 * padding;
            column.style.scale = new Scale(new Vector2(scale, scale));
            this.Q("build-line").style.scale = new Scale(new Vector2(scale, scale));

            // The window stands right of the column, centred in the room up to
            // the screen spacing, no wider than the design and as high as a
            // room's design height.
            Vector2 frame = -C3Modal.GetUsefulBounds(Vector2.zero).size;
            float left = DesignWidth + (float)C3Space.Panel;
            float room = canvas.x - left - (float)C3Space.Screen;
            float width = Mathf.Min(room, 1920 - left - (float)C3Space.Screen);
            if (windowWidth is { } fitted) width = Mathf.Min(width, fitted - frame.x);
            float height = 1040 - frame.y;
            if (workspace != null)
            {
                workspace.style.left = (left + (room - width) / 2) * scale;
                workspace.style.top = (canvas.y - height) / 2 * scale;
                workspace.style.width = width * scale;
                workspace.style.height = height * scale;
            }
            Fitted?.Invoke(scale, new Vector2(width, height) + frame);
        }

        // Alone on the screen the column takes the menu's scale, capped so its
        // logo and buttons fit the height and its frame the width with the
        // screen spacing: a fit to the whole 1920x1080 design would keep a
        // 16:10 screen's column narrow and the interface scale without effect.
        private float CenteredScale(C3UiScale uiScale)
        {
            Vector2 viewport = contentRect.size;
            if (!(viewport.x > 0) || !(viewport.y > 0)) return 0;
            float padding = panel.resolvedStyle.paddingTop;
            // Before the column's first layout the design height stands in. The
            // gap above the logo keeps the screen spacing: it shares the spare
            // height evenly with the buttons' room, so the cap leaves twice that.
            float content = NeededHeight(column);
            float height = content > 0
                ? (viewport.y - 2 * padding) / (content + 2 * (float)C3Space.Screen)
                : viewport.y / C3UiScale.MenuDesignHeight;
            return Mathf.Min(
                uiScale.MenuMultiplier(viewport.y),
                height,
                viewport.x / (DesignWidth + 2 * (float)C3Space.Screen));
        }

        // The design height an element's content takes: room that flex growth
        // adds is spare, so a growing element counts only what is in it.
        private static float NeededHeight(VisualElement element)
        {
            IResolvedStyle style = element.resolvedStyle;
            bool row = style.flexDirection is FlexDirection.Row or FlexDirection.RowReverse;
            float inner = 0;
            foreach (VisualElement child in element.Children())
            {
                IResolvedStyle childStyle = child.resolvedStyle;
                if (childStyle.display == DisplayStyle.None || childStyle.position == Position.Absolute) continue;
                float own = childStyle.flexGrow > 0 ? NeededHeight(child) : child.layout.height;
                if (float.IsNaN(own)) return 0;
                own += childStyle.marginTop + childStyle.marginBottom;
                inner = row ? Mathf.Max(inner, own) : inner + own;
            }
            return inner + style.paddingTop + style.paddingBottom + style.borderTopWidth + style.borderBottomWidth;
        }
    }
}
