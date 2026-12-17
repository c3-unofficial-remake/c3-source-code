// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    // Authored frame and content remain separate, as on btn.cancelalliance.
    internal sealed class C3IconButton : Button
    {
        public C3IconButton(string icon) : this(state => Resources.Load<Texture2D>("IconButton/icon." + icon + "." + state)) { }

        public C3IconButton(Texture2D icon) : this(_ => icon) { }

        private C3IconButton(System.Func<string, Texture2D> icon)
        {
            AddToClassList("c3-icon-button");
            foreach (string state in new[] { "normal", "hover", "pressed", "disabled" })
            {
                var frame = new Image { image = Resources.Load<Texture2D>("IconButton/btn.icon.frame." + state), pickingMode = PickingMode.Ignore };
                frame.AddToClassList("c3-icon-" + state);
                frame.AddToClassList("c3-icon-frame");
                Add(frame);
                var content = new Image { image = icon(state), pickingMode = PickingMode.Ignore };
                content.AddToClassList("c3-icon-" + state);
                content.AddToClassList("c3-icon-content");
                Add(content);
            }
        }
    }
}
