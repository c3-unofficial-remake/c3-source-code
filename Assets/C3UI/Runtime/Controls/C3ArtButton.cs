// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine.UIElements;

namespace C3UI.Controls
{
    // A 48x22 header button drawn by the original's art alone, as the close button
    // is: btn.<art>.normal, .hover and .pressed.
    [UxmlElement]
    public partial class C3ArtButton : Button
    {
        private readonly C3Image normal = State("c3-art-normal");
        private readonly C3Image hover = State("c3-art-hover");
        private readonly C3Image pressed = State("c3-art-pressed");
        private string art = string.Empty;

        public C3ArtButton()
        {
            AddToClassList("c3-close-button");
            AddToClassList("c3-art-button");
            Add(normal);
            Add(hover);
            Add(pressed);
        }

        [UxmlAttribute("art")]
        public string Art
        {
            get => art;
            set
            {
                art = value ?? string.Empty;
                normal.Source = $"hud-material://btn.{art}.normal";
                hover.Source = $"hud-material://btn.{art}.hover";
                pressed.Source = $"hud-material://btn.{art}.pressed";
            }
        }

        private static C3Image State(string className)
        {
            C3Image image = new() { pickingMode = PickingMode.Ignore };
            image.AddToClassList("c3-fill");
            image.AddToClassList(className);
            return image;
        }
    }
}
