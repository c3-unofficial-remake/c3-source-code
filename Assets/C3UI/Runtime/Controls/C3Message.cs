// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    // The Message: one line of dark text on the original's large paper
    // scroll, at the art's own size (Figma: Message).
    public sealed class C3Message : VisualElement
    {
        private readonly Label text;

        public C3Message()
        {
            AddToClassList("c3-message");
            pickingMode = PickingMode.Ignore;
            var paper = new C3Image
            {
                Source = "hud-material://header.paper.large", BackgroundSize = C3BackgroundSize.Native, pickingMode = PickingMode.Ignore
            };
            // The art's own size (Figma: Message, 444 x 93).
            paper.style.width = 444;
            paper.style.height = 93;
            paper.style.alignItems = Align.Center;
            paper.style.justifyContent = Justify.Center;
            Add(paper);
            // Above the scroll's divider, which runs under the line.
            text = new Label
            {
                pickingMode = PickingMode.Ignore, enableRichText = false,
                style =
                {
                    fontSize = 17, color = new Color(0.17f, 0.11f, 0.07f), unityTextAlign = TextAnchor.MiddleCenter,
                    marginBottom = 14, whiteSpace = WhiteSpace.NoWrap
                }
            };
            paper.Add(text);
        }

        public string Text
        {
            get => text.text;
            set => text.text = value;
        }
    }
}
