// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI
{
    public abstract class C3UiPointerTarget
    {
        private C3UiPointerTarget(Vector2 position) => Position = position;
        public Vector2 Position { get; }
        public sealed class Command : C3UiPointerTarget
        {
            public Command(string commandId, Vector2 position) : base(position) => CommandId = commandId;
            public string CommandId { get; }
        }
        public sealed class Minimap : C3UiPointerTarget
        {
            public Minimap(Vector2 position) : base(position) { }
        }
    }

    // Whether the pointer is on the game's interface, so world input
    // (selection, commands, the camera) leaves it alone. Every runtime UI
    // document registers its root: the HUD, the menus, the debug window. A
    // pointer captured by an element of one of them (a drag in progress)
    // counts as on the interface wherever it is. A session's
    // (C3SessionUi.Pointer).
    public sealed class C3UiPointer
    {
        private readonly List<VisualElement> roots = new();

        internal C3UiPointer()
        {
        }

        public void Register(VisualElement root)
        {
            if (!roots.Contains(root)) roots.Add(root);
        }

        public void Unregister(VisualElement root) => roots.Remove(root);

        // The cursor the interface asks for at a point: the name of the
        // nearest "c3-cursor-<name>" class on the element under it, or on the
        // element a drag captured; null for the game's own cursor. Only the
        // topmost root under the pointer decides, so a menu panel hides the
        // cursors of the HUD drawn under it.
        public string? CursorAt(Vector2 screenPosition)
        {
            (VisualElement? element, VisualElement? owner) = Picked(screenPosition);
            for (; element != null && (element == owner || owner!.Contains(element)); element = element.parent)
            {
                foreach (string className in element.GetClasses())
                {
                    if (className.StartsWith(CursorClass, System.StringComparison.Ordinal))
                        return className.Substring(CursorClass.Length);
                }
            }

            return null;
        }

        // The nearest named element under the pointer, or holding it, with
        // the pointer within its bounds from the top left; null off the
        // interface.
        public (string Name, Vector2 Position)? ElementAt(Vector2 screenPosition)
        {
            (VisualElement? element, VisualElement? owner) = Picked(screenPosition);
            for (; element != null && (element == owner || owner!.Contains(element)); element = element.parent)
            {
                if (string.IsNullOrEmpty(element.name) || element.panel == null) continue;
                Rect bounds = element.worldBound;
                Vector2 point = PanelPoint(element.panel, screenPosition, Camera.main);
                return (element.name, bounds.width <= 0 || bounds.height <= 0 ? Vector2.zero
                    : new Vector2((point.x - bounds.xMin) / bounds.width, (point.y - bounds.yMin) / bounds.height));
            }

            return null;
        }

        // The element under the pointer and its root: a captured one first,
        // else the pick of the topmost root.
        private (VisualElement? Element, VisualElement? Owner) Picked(Vector2 screenPosition)
        {
            VisualElement? element = null;
            VisualElement? owner = null;
            foreach (VisualElement root in roots)
            {
                IPanel? panel = root.panel;
                if (panel == null) continue;
                if (panel.GetCapturingElement(PointerId.mousePointerId) is VisualElement captured &&
                    root.Contains(captured))
                {
                    element = captured;
                    owner = root;
                    break;
                }

                Vector2 position = PanelPoint(panel, screenPosition, Camera.main);
                if (panel.Pick(position) is not { } picked || (picked != root && !root.Contains(picked))) continue;
                if (owner != null && SortingOrder(panel) <= SortingOrder(owner.panel!)) continue;
                element = picked;
                owner = root;
            }

            return (element, owner);
        }

        private const string CursorClass = "c3-cursor-";

        // An element of the interface holds the pointer: a drag that started
        // on it (the minimap, a window's header) owns the pointer until release.
        public bool IsDragging
        {
            get
            {
                foreach (VisualElement root in roots)
                {
                    if (root.panel?.GetCapturingElement(PointerId.mousePointerId) is VisualElement captured &&
                        root.Contains(captured)) return true;
                }

                return false;
            }
        }

        // Roots sharing a panel need no order: its Pick already returns the
        // topmost element.
        private static float SortingOrder(IPanel panel) =>
            panel is IRuntimePanel { panelSettings: { } settings } ? settings.sortingOrder : 0;

        // screenPosition is in Input System screen space (origin bottom left).
        // Through this frame every point is the interface's: the editor's
        // open menu takes the press that closes it.
        public int BlockedUntilFrame { get; set; } = -1;
        public bool IsBlocked => Time.frameCount <= BlockedUntilFrame;

        public bool IsOverInterface(Vector2 screenPosition)
        {
            if (IsDragging || IsBlocked) return true;
            foreach (VisualElement root in roots)
            {
                IPanel? panel = root.panel;
                if (panel == null) continue;
                Vector2 position = PanelPoint(panel, screenPosition, Camera.main);
                if (panel.Pick(position) is { } picked && (picked == root || root.Contains(picked))) return true;
            }

            return false;
        }

        public static Vector2 PanelPoint(IPanel panel, Vector2 screenPosition, Camera? inputViewport)
        {
            // Render-texture views use camera output pixels even when the
            // window has another size. URP scale affects only the world target.
            float height = inputViewport != null ? inputViewport.pixelHeight : Screen.height;
            return RuntimePanelUtils.ScreenToPanel(panel,
                new Vector2(screenPosition.x, height - screenPosition.y));
        }
    }
}
