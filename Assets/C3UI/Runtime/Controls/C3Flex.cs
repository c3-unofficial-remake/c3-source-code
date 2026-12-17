// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine.UIElements;

namespace C3UI.Controls
{
    public enum C3FlexDirection { Column, Row }
    public enum C3FlexAlign { Auto, Start, Center, End, Stretch }
    public enum C3FlexJustify { Start, Center, End, SpaceBetween, SpaceAround }

    /// <summary>
    /// A layout container that owns the placement of its children: direction,
    /// gap, alignment, padding and flex sizing are attributes instead of
    /// per-child stylesheet rules. UI Toolkit has no <c>gap</c> property, so the
    /// container sets the trailing margin of every visible child but the last.
    /// </summary>
    [UxmlElement]
    public partial class C3Flex : VisualElement
    {
        private C3FlexDirection direction = C3FlexDirection.Column;
        private C3FlexAlign align = C3FlexAlign.Auto;
        private C3FlexJustify justify = C3FlexJustify.Start;
        private C3Space gap;
        private bool wrap;
        private C3Insets padding;
        private float grow;
        private float shrink;

        public C3Flex()
        {
            AddToClassList("c3-flex");
            // A placement container keeps its content size; opt in with shrink="1"
            // where it must yield to a scroll view or a fixed-size parent.
            style.flexShrink = 0;
            RegisterCallback<AttachToPanelEvent>(_ => ApplyGap());
            // Children can be added, removed or hidden after attach; each of
            // those changes this element's layout.
            RegisterCallback<GeometryChangedEvent>(_ => ApplyGap());
        }

        [UxmlAttribute("direction")]
        public C3FlexDirection Direction
        {
            get => direction;
            set
            {
                direction = value;
                style.flexDirection = value == C3FlexDirection.Row ? FlexDirection.Row : FlexDirection.Column;
                ApplyGap();
            }
        }

        /// <summary>Distance between adjacent visible children.</summary>
        [UxmlAttribute("gap")]
        public C3Space Gap
        {
            get => gap;
            set { gap = value; ApplyGap(); }
        }

        [UxmlAttribute("align")]
        public C3FlexAlign Align
        {
            get => align;
            set
            {
                align = value;
                style.alignItems = value switch
                {
                    C3FlexAlign.Start => UnityEngine.UIElements.Align.FlexStart,
                    C3FlexAlign.Center => UnityEngine.UIElements.Align.Center,
                    C3FlexAlign.End => UnityEngine.UIElements.Align.FlexEnd,
                    C3FlexAlign.Stretch => UnityEngine.UIElements.Align.Stretch,
                    _ => StyleKeyword.Null
                };
            }
        }

        [UxmlAttribute("justify")]
        public C3FlexJustify Justify
        {
            get => justify;
            set
            {
                justify = value;
                style.justifyContent = value switch
                {
                    C3FlexJustify.Center => UnityEngine.UIElements.Justify.Center,
                    C3FlexJustify.End => UnityEngine.UIElements.Justify.FlexEnd,
                    C3FlexJustify.SpaceBetween => UnityEngine.UIElements.Justify.SpaceBetween,
                    C3FlexJustify.SpaceAround => UnityEngine.UIElements.Justify.SpaceAround,
                    _ => UnityEngine.UIElements.Justify.FlexStart
                };
            }
        }

        [UxmlAttribute("wrap")]
        public bool Wrap
        {
            get => wrap;
            set { wrap = value; style.flexWrap = value ? UnityEngine.UIElements.Wrap.Wrap : UnityEngine.UIElements.Wrap.NoWrap; }
        }

        [UxmlAttribute("padding")]
        public C3Insets Padding
        {
            get => padding;
            set
            {
                padding = value;
                value.ApplyTo(style);
            }
        }

        [UxmlAttribute("grow")]
        public float Grow
        {
            get => grow;
            set { grow = value; style.flexGrow = value; }
        }

        [UxmlAttribute("shrink")]
        public float Shrink
        {
            get => shrink;
            set { shrink = value; style.flexShrink = value; }
        }

        public void ApplyGap()
        {
            // A child placed absolutely is out of the flow: the last in it takes no gap.
            static bool InFlow(VisualElement child) => child.resolvedStyle.display != DisplayStyle.None &&
                child.style.position.value != Position.Absolute;
            VisualElement? last = null;
            foreach (VisualElement child in Children())
            {
                if (InFlow(child)) last = child;
            }
            bool column = direction == C3FlexDirection.Column;
            foreach (VisualElement child in Children())
            {
                float trailing = child == last ? 0 : (float)gap;
                SetMargin(child, column ? trailing : 0, column ? 0 : trailing);
            }
        }

        private static void SetMargin(VisualElement child, float bottom, float right)
        {
            // Only touch the style when it changes, so the layout pass settles.
            if (child.style.marginBottom != bottom) child.style.marginBottom = bottom;
            if (child.style.marginRight != right) child.style.marginRight = right;
        }
    }
}
