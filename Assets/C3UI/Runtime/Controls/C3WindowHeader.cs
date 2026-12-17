// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    // A moveable window's header: its grip, title and close button on the
    // skin header. Dragging it moves the window off its place by Dragged.
    public sealed class C3WindowHeader : C3SkinHeader
    {
        // window: what the drag moves; owner: the element the drag is held for.
        public C3WindowHeader(string titleKey, string titleFallback, VisualElement window, VisualElement owner,
            VisualElement? action = null)
        {
            AddToClassList("c3-window-header");
            SetTitleKey(titleKey, titleFallback);
            TitleLabel.style.flexGrow = 1;
            var grip = new VisualElement { pickingMode = PickingMode.Ignore };
            grip.AddToClassList("c3-window-grip");
            Insert(0, grip);
            Close = new C3CloseButton();
            if (action != null)
            {
                action.AddToClassList("c3-cursor-default");
                Add(action);
            }
            Add(Close);
            AddToClassList("c3-cursor-move");
            Close.AddToClassList("c3-cursor-default");
            C3PointerDrag.Register(this, owner, () => Dragged,
                (start, delta) =>
                {
                    Dragged = start + delta;
                    window.style.translate = new Translate(Dragged.x, Dragged.y);
                },
                evt => evt.target is not VisualElement target || !(target == Close || Close.Contains(target) ||
                    action != null && (target == action || action.Contains(target))));
        }

        public C3CloseButton Close { get; }

        // How far the window is moved; back at zero when it is placed again.
        public Vector2 Dragged { get; private set; }

        public void Unmove(VisualElement window)
        {
            Dragged = Vector2.zero;
            window.style.translate = new Translate(0, 0);
        }
    }
}
