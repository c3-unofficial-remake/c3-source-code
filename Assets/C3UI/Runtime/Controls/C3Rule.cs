// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine.UIElements;

namespace C3UI.Controls
{
    public enum C3RuleOrientation { Horizontal, Vertical }

    /// <summary>The frame side a rule's strip is drawn for.</summary>
    public enum C3RuleSide { Top, Bottom, Left, Right }

    /// <summary>
    /// A metal separator line: the original's 3px horizontal or 4px vertical
    /// <c>metalframe</c> strip, tiled along its length. Each frame side has its
    /// own strip, with the highlight on the outside; a separator uses the top
    /// or the right one. Placement (position, margins, absolute offsets)
    /// belongs to the composition that uses it.
    /// </summary>
    [UxmlElement]
    public partial class C3Rule : C3Image
    {
        // The metal frame strip's thickness, as .c3-rule-horizontal.
        public const float Thickness = 3;
        private C3RuleSide side = C3RuleSide.Top;

        public C3Rule()
        {
            AddToClassList("c3-rule");
            pickingMode = PickingMode.Ignore;
            BackgroundSize = C3BackgroundSize.Native;
            Apply();
        }

        [UxmlAttribute("orientation")]
        public C3RuleOrientation Orientation
        {
            get => side is C3RuleSide.Top or C3RuleSide.Bottom ? C3RuleOrientation.Horizontal : C3RuleOrientation.Vertical;
            set => Side = value == C3RuleOrientation.Horizontal ? C3RuleSide.Top : C3RuleSide.Right;
        }

        [UxmlAttribute("side")]
        public C3RuleSide Side
        {
            get => side;
            set { side = value; Apply(); }
        }

        private void Apply()
        {
            bool horizontal = Orientation == C3RuleOrientation.Horizontal;
            Source = "hud-material://metalframe." + side.ToString().ToLowerInvariant();
            HorizontalMode = horizontal ? C3ImageMode.Tile : C3ImageMode.Stretch;
            VerticalMode = horizontal ? C3ImageMode.Stretch : C3ImageMode.Tile;
            EnableInClassList("c3-rule-horizontal", horizontal);
            EnableInClassList("c3-rule-vertical", !horizontal);
        }
    }
}
