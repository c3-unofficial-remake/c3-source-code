// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    [UxmlElement]
    public partial class C3MaterialFrame : VisualElement
    {
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly string[] FrameParts =
        {
            "background", "corner_lt", "top", "corner_rt", "left", "right", "corner_lb", "bottom", "corner_rb"
        };

        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly string[] FrameMaterials = { "skin", "paper", "frame", "mainframe", "tooltip", "bambooframe" };
        private string material = string.Empty;

        public C3MaterialFrame()
        {
            AddToClassList("c3-material-frame");
            AddToClassList("c3-fill");
            StyleSheet sheet = Resources.Load<StyleSheet>("C3Panels");
            if (sheet == null) throw new InvalidOperationException("C3Panels.uss is missing.");
            styleSheets.Add(sheet);
            VisualTreeAsset template = Resources.Load<VisualTreeAsset>("C3MaterialFrame");
            if (template == null) throw new InvalidOperationException("C3MaterialFrame.uxml is missing.");
            template.CloneTree(this);
        }

        [UxmlAttribute("material")]
        public string Material
        {
            get => material;
            set => SetMaterial(value);
        }

        public void SetMaterial(string prefix)
        {
            if (string.IsNullOrWhiteSpace(prefix))
                throw new ArgumentException("A frame material is required.", nameof(prefix));

            foreach (string candidate in FrameMaterials)
                EnableInClassList("c3-material-frame-" + candidate, candidate == prefix);

            material = prefix;
            // The tooltip's 9-slice lives under the original's tex02 atlas names.
            string texture = prefix == "tooltip" ? "tex02.tooltip" : prefix;
            foreach (string part in FrameParts)
            {
                string imageName = prefix == "mainframe" ? "main-" + part : part;
                C3Image image = this.Q<C3Image>(imageName);
                // Bamboo frames use a solid backing behind the inner paper rather than a textured background tile.
                image.Source = prefix == "bambooframe" && part == "background"
                    ? string.Empty
                    : $"hud-material://{texture}.{part}";
                image.BackgroundPosition = new Vector2(
                    part is "right" or "corner_rt" or "corner_rb" ? 1 : 0,
                    part is "bottom" or "corner_lb" or "corner_rb" ? 1 : 0);
                image.HorizontalMode = part is "background" or "top" or "bottom"
                    ? C3ImageMode.Tile
                    : C3ImageMode.Stretch;
                // The tooltip's background strips and side edges stretch to its height.
                image.VerticalMode = prefix != "tooltip" && part is "background" or "left" or "right"
                    ? C3ImageMode.Tile
                    : C3ImageMode.Stretch;
                image.BackgroundSize = BackgroundSize(prefix, part);
            }

            foreach (string corner in new[] { "lt", "rt", "lb", "rb" })
                this.Q<C3Image>("decor_" + corner).Source = $"hud-material://frame.corner_{corner}.decor";

            if (prefix == "mainframe")
            {
                C3Image header = this.Q<C3Image>("main-header");
                header.Source = "hud-material://mainframe.header";
                header.BackgroundSize = C3BackgroundSize.Native;
            }
        }

        private static C3BackgroundSize BackgroundSize(string prefix, string part)
        {
            if (prefix == "mainframe")
            {
                return part is "top" or "bottom"
                    ? C3BackgroundSize.AutoWidth
                    : part is "left" or "right"
                        ? C3BackgroundSize.AutoHeight
                        : C3BackgroundSize.Native;
            }

            bool edge = part is "top" or "bottom" or "left" or "right";
            // Tooltip: the 128x1024 background strip fitted to the full height
            // and repeated across, the side edges stretched, the top and bottom
            // tiled at native size.
            if (prefix == "tooltip")
                return part == "background" ? C3BackgroundSize.AutoWidth
                    : part is "top" or "bottom" ? C3BackgroundSize.Native : C3BackgroundSize.Stretch;
            // A squeezed skin corner smears its leather: a narrow skin crops
            // its corners and edges from their outer side instead.
            return prefix is "skin" or "paper" or "bambooframe" || prefix == "frame" && edge
                ? C3BackgroundSize.Native
                : C3BackgroundSize.Stretch;
        }
    }
}
