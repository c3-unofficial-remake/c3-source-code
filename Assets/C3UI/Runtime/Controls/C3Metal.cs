// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    /// <summary>
    /// The thin metal frame: 3px rules above and below, 4px rails at the sides,
    /// and a slot inset by exactly that much.
    /// </summary>
    [UxmlElement]
    public partial class C3Metal : VisualElement
    {
        public C3Metal()
        {
            AddToClassList("c3-container");
            AddToClassList("c3-metal");
            styleSheets.Add(Resources.Load<StyleSheet>("C3Panels")
                ?? throw new InvalidOperationException("C3Panels.uss is missing."));
            Slot = new VisualElement { name = "slot" };
            Slot.AddToClassList("c3-slot");
            hierarchy.Add(Slot);
            // Metal paints over the content, so the edges come after the slot;
            // the rules run the full width over the rails' ends.
            AddEdge(C3RuleSide.Left);
            AddEdge(C3RuleSide.Right);
            AddEdge(C3RuleSide.Top);
            AddEdge(C3RuleSide.Bottom);
        }

        public VisualElement Slot { get; }
        public override VisualElement contentContainer => Slot ?? this;

        private void AddEdge(C3RuleSide side)
        {
            string edge = side.ToString().ToLowerInvariant();
            var image = new C3Rule { Side = side };
            image.name = "edge-" + edge;
            image.AddToClassList("c3-metal-edge");
            image.AddToClassList("c3-metal-edge-" + edge);
            hierarchy.Add(image);
        }
    }
}
