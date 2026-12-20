// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using C3UI.Controls;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.UIElements;

namespace C3UI
{
    /// <summary>
    /// A session's one UI layer stack (C3SessionUi.Layers),
    /// across its menu, HUD and tool-window panels. Open layers (dialogs,
    /// screens, popups, a key capture) stack as they open; floating tool
    /// windows reorder on focus. The topmost takes
    /// Escape, owns focus and keeps Tab inside itself; the match's cancel
    /// chain lies under all of them. Dialogs open here at the scale of the
    /// window under them. Nothing else reads Escape or Tab: a second reader
    /// acts on a layer that is not on top. An element joins the stack of
    /// its controls root's session (C3ControlsRoot.Session).
    /// </summary>
    public sealed class C3Layers
    {
        private readonly List<Layer> Stack = new();
        [C3Runtime.C3ProcessShared("an attached property of each element")]
        private static readonly ConditionalWeakTable<VisualElement, Func<bool>> TabTakers = new();
        private readonly ConditionalWeakTable<VisualElement, object> WatchedRoots = new();
        [C3Runtime.C3ProcessShared("an attached property of each layer's element")]
        private static readonly ConditionalWeakTable<VisualElement, Layer> Registered = new();

        public VisualElement? FocusedWindow { get; private set; }
        public event Action<VisualElement?>? WindowFocusChanged;

        internal C3Layers()
        {
        }

        /// <summary>Under every layer: the match's cancel chain. True when it takes the press.</summary>
        public Func<bool>? EscapeBase { get; set; }

        /// <summary>Over the HUD's shown tool windows, given the topmost: the match's armed command or gesture, then the player's pause. True when it takes the press.</summary>
        public Func<VisualElement, bool>? EscapeOverTools { get; set; }

        /// <summary>The stack of the element's session, if its controls root has one.</summary>
        public static C3Layers? Of(VisualElement element) => C3ControlsRoot.SessionOf(element)?.Ui.Layers;

        /// <summary>A layer with no element of its own, such as a key capture, until disposed; true when it takes Escape.</summary>
        public IDisposable Push(Func<bool> escape)
        {
            Layer layer = new(null, escape) { Owner = this };
            Stack.Add(layer);
            return layer;
        }

        /// <summary>
        /// An element that is a layer while its owner keeps it open, such as
        /// the match chat while it takes text: on top until disposed, then
        /// focus goes back as when a registered layer leaves. None outside a
        /// session.
        /// </summary>
        public static IDisposable? Push(VisualElement element, Func<bool> escape)
        {
            if (Of(element) is not { } layers) return null;
            IPanel? panel = element.panel;
            Layer layer = new(element, () => Shown(element) && escape())
            {
                Owner = layers,
                Previous = panel?.focusController?.focusedElement as VisualElement,
                TakesText = true
            };
            layer.Closed = () => layers.Restore(panel, layer.Previous);
            layers.Stack.Add(layer);
            if (panel != null) layers.Watch(panel.visualTree);
            return layer;
        }

        /// <summary>
        /// The element is a layer for as long as it is on a panel: it takes
        /// Escape (true when it did), keeps Tab and focus while on top, and
        /// hands focus back to the layer below when it goes.
        /// A floating window supplies focused to promote it when selected.
        /// </summary>
        public static void Register(VisualElement element, Func<bool> escape, bool window = true)
        {
            Layer layer = new(element, () => Shown(element) && escape()) { Window = window };
            Registered.Add(element, layer);
            element.RegisterCallback<AttachToPanelEvent>(evt =>
            {
                if (layer.Owner?.Stack.Contains(layer) == true) return;
                // The stack of the session it opened in.
                if (Of(element) is not { } layers) return;
                layer.Owner = layers;
                List<Layer> stack = layers.Stack;
                layer.Previous = evt.destinationPanel.focusController?.focusedElement as VisualElement;
                // Inside a layer that others cover, such as a room rebuilt
                // under Settings: it goes right over that layer, not over them.
                int outer = stack.FindLastIndex(candidate => candidate.Element is { } other && other.Contains(element));
                int at = stack.Count;
                if (outer >= 0)
                {
                    at = outer + 1;
                    while (at < stack.Count && stack[at].Element is { } inner && stack[outer].Element!.Contains(inner)) at++;
                }
                stack.Insert(at, layer);
                if (window && Shown(element) && at == stack.Count - 1) layers.SetFocusedWindow(element);
                layers.Watch(evt.destinationPanel.visualTree);
                // After the layer's own opening focus, if it set none.
                element.schedule.Execute(() =>
                {
                    if (layers.Topmost(element.panel)?.Element == element && !HoldsFocus(element)) FocusLayer(element);
                }).ExecuteLater(50);
            });
            element.RegisterCallback<DetachFromPanelEvent>(evt =>
            {
                if (layer.Owner is not { } layers) return;
                layers.Stack.Remove(layer);
                VisualElement? previous = layer.Previous;
                if (layers.FocusedWindow == element) layers.FocusPreviousWindow();
                layers.Restore(evt.originPanel, previous);
            });
            // A click into a layer that does not hold focus gives it focus.
            element.RegisterCallback<PointerDownEvent>(_ =>
            {
                FocusWindow(element);
                if (!HoldsFocus(element)) FocusLayer(element);
            }, TrickleDown.TrickleDown);
            if (window)
                element.RegisterCallback<FocusInEvent>(_ => FocusWindow(element), TrickleDown.TrickleDown);
        }

        private static void FocusWindow(VisualElement element)
        {
            if (!Registered.TryGetValue(element, out Layer? layer) || !layer.Window ||
                layer.Owner is not { } layers || !layers.Stack.Contains(layer)) return;
            List<Layer> stack = layers.Stack;
            // Hidden windows retain their place for reopening, so a raised
            // window must pass them in the input stack as well as when drawn.
            // Refocusing the current window must leave its popup above it.
            if (stack.LastOrDefault(candidate => candidate.Window) != layer)
            {
                // Under the open popups and dialogs, in the stack and as
                // drawn: focusing a popup hosted in an outer window must
                // not lift that window over it. A pushed text
                // layer (Push) is no popup: the window goes over it.
                stack.Remove(layer);
                int at = stack.Count;
                while (at > 0 && stack[at - 1] is { Window: false, TakesText: false }) at--;
                stack.Insert(at, layer);
                VisualElement? over = stack.Skip(at + 1).Select(above => above.Element)
                    .FirstOrDefault(above => above != null && above.hierarchy.parent == element.hierarchy.parent);
                if (over != null) element.PlaceBehind(over);
                else element.BringToFront();
            }
            layers.SetFocusedWindow(element);
        }

        public static void SetWindowVisible(VisualElement element, bool visible, bool focus = true)
        {
            element.style.display = visible ? DisplayStyle.Flex : DisplayStyle.None;
            if (!Registered.TryGetValue(element, out Layer? layer) || layer.Owner is not { } layers) return;
            if (visible && focus)
            {
                FocusWindow(element);
                C3OpeningFocus.Schedule(element, () => null);
            }
            else if (!visible)
            {
                bool anotherToolFocused = layers.FocusedWindow is { } current && current != element &&
                    Registered.TryGetValue(current, out Layer? focusedLayer) && focusedLayer.Tool;
                if (!anotherToolFocused)
                {
                    layers.FocusPreviousWindow(layer.Tool);
                    if (!layer.Tool) layers.Restore(element.panel, layer.Previous);
                }
                if (element.panel?.focusController?.focusedElement is VisualElement focused && element.Contains(focused))
                    focused.Blur();
            }
        }

        // Every HUD window participates, including ones with no tool or
        // Escape handler. Popups retain their owning window's focus.
        public static void RegisterWindow(VisualElement element)
        {
            if (!Registered.TryGetValue(element, out _)) Register(element, () => false);
            if (Registered.TryGetValue(element, out Layer? layer)) layer.Tool = true;
        }

        private void FocusPreviousWindow(bool toolsOnly = false) => SetFocusedWindow(Stack.LastOrDefault(layer =>
            layer.Window && (!toolsOnly || layer.Tool) && layer.Element is { panel: not null } element && Shown(element))?.Element);

        private void SetFocusedWindow(VisualElement? element)
        {
            if (FocusedWindow == element) return;
            foreach (Layer layer in Stack)
                if (layer.Window && layer.Element is { } window)
                {
                    window.EnableInClassList("c3-window-focused", window == element);
                    window.EnableInClassList("c3-window-unfocused", window != element);
                }
            FocusedWindow = element;
            WindowFocusChanged?.Invoke(element);
        }

        // Whether a shown layer apart from the element's own is above it.
        internal static bool Covered(VisualElement element) =>
            Of(element)?.Topmost(element.panel)?.Element is { } top && top != element && !top.Contains(element) &&
            !element.Contains(top);

        /// <summary>Whether a shown layer holds the panel's keyboard focus: it takes Tab before anything under it.
        /// A tool window holds it only while typing in it, so the match's keys go on past the window the
        /// keyboard was last in.</summary>
        public bool HoldsFocus(IPanel? panel) => panel?.focusController?.focusedElement is VisualElement focused &&
            Stack.Exists(layer => layer.Element is { } element && element.panel == panel && Shown(element) &&
                element.Contains(focused) && (!layer.Tool || TakesText(focused)));

        private static bool TakesText(VisualElement focused) =>
            focused is TextField || focused.GetFirstAncestorOfType<TextField>() != null || C3Select.ListHasFocus(focused);

        /// <summary>Whether the element is the topmost shown layer of its panel.</summary>
        public static bool IsTopmost(VisualElement element) => Of(element)?.Topmost(element.panel)?.Element == element;

        private static bool HoldsFocus(VisualElement element) =>
            element.focusController?.focusedElement is VisualElement focused && element.Contains(focused);

        private static void FocusLayer(VisualElement element) =>
            C3OpeningFocus.Focus(element, element switch
            {
                C3Screen screen => screen.PrimaryControl,
                C3Modal modal => modal.PrimaryControl,
                _ => null
            });

        /// <summary>
        /// A paper that sits in a screen rather than over it, drawn at the
        /// scale of <paramref name="window"/>, as a dialog over it would be.
        /// </summary>
        public static void Follow(VisualElement paper, VisualElement window)
        {
            void Fit()
            {
                if (paper.parent is not { } parent) return;
                float scale = Absolute(window) / Absolute(parent);
                if (scale > 0 && float.IsFinite(scale)) paper.style.scale = new Scale(new Vector2(scale, scale));
            }
            void FitSoon()
            {
                Fit();
                paper.schedule.Execute(Fit);
            }
            C3UiScale.KeepFitted(paper, FitSoon, window, paper);
        }

        /// <summary>A control that uses Tab itself, such as a popup that closes on it; true when it took the press.</summary>
        public static void TakeTab(VisualElement field, Func<bool> take)
        {
            TabTakers.Remove(field);
            TabTakers.Add(field, take);
        }

        /// <summary>One Escape press, as the key delivers it. True when a layer or the base took it.</summary>
        public bool Escape()
        {
            // A handler closes its own layer, and may open another.
            Layer[] open = Stack.ToArray();
            bool toolsAsked = false;
            for (int index = open.Length - 1; index >= 0; index--)
            {
                // A hidden window keeps its place for reopening but takes no
                // press: with none shown the match's cancel chain goes first.
                if (open[index] is { Tool: true, Element: { } tool } && Shown(tool) && !toolsAsked)
                {
                    toolsAsked = true;
                    if (EscapeOverTools?.Invoke(tool) == true) return true;
                }
                if (Stack.Contains(open[index]) && open[index].Escape()) return true;
            }
            return EscapeBase?.Invoke() == true;
        }

        /// <summary>
        /// Opens a dialog on the top layer of the owner's controls root, its
        /// paper at the scale of the topmost window under it. The dialog goes,
        /// through <paramref name="cancel"/>, when the owner leaves the panel.
        /// A paper that would rather cap its height than shrink to fit the
        /// viewport takes, through <paramref name="fitHeight"/>, the tallest
        /// it may be at its scale.
        /// </summary>
        public static void Open(VisualElement dialog, VisualElement paper, VisualElement owner, Action cancel,
            Action<float>? fitHeight = null, Vector2? anchor = null)
        {
            VisualElement root = owner as C3ControlsRoot ?? owner.GetFirstAncestorOfType<C3ControlsRoot>() ??
                owner.panel?.visualTree ?? owner;
            paper.AddToClassList(C3UiScale.WindowClass);
            paper.style.position = Position.Absolute;
            IVisualElementScheduledItem? polling = null;
            void Fit()
            {
                if (dialog.parent is not { } layer) return;
                float width = dialog.contentRect.width, height = dialog.contentRect.height;
                float paperWidth = paper.layout.width, paperHeight = paper.layout.height;
                float? windowScale = WindowScale(layer, dialog);
                if (fitHeight != null && width > 32 && height > 32 && paperWidth > 0)
                {
                    float wanted = Mathf.Min(windowScale ?? C3UiScale.Of(dialog)?.Multiplier ?? 1, (width - 32) / paperWidth);
                    if (wanted > 0 && float.IsFinite(wanted)) fitHeight((height - 32) / wanted);
                }
                // The window's scale, unless the paper would then overflow the viewport.
                float viewport = width > 32 && height > 32 && paperWidth > 0 && paperHeight > 0
                    ? Mathf.Min((width - 32) / paperWidth, (height - 32) / paperHeight)
                    : float.PositiveInfinity;
                float scale = windowScale is { } window
                    ? Mathf.Min(window, viewport)
                    : C3UiScale.Of(dialog)?.Fit(width, height, paperWidth, paperHeight, 32) ?? 0;
                if (scale > 0 && float.IsFinite(scale)) paper.style.scale = new Scale(new Vector2(scale, scale));
                // Centred on whole units: layout rounds the paper's subtree by
                // its absolute position and keeps that rounding until a part is
                // laid out again, so a half-unit centre after a viewport resize
                // would move a button on its first hover.
                if (!(width > 0) || !(height > 0) || !(paperWidth > 0) || !(paperHeight > 0)) return;
                if (anchor is { } point && scale > 0 && float.IsFinite(scale))
                {
                    Vector2 at = dialog.WorldToLocal(point);
                    float w = paperWidth * scale, h = paperHeight * scale;
                    paper.style.left = Mathf.Round(Mathf.Clamp(at.x, 0, width - w) + (w - paperWidth) / 2);
                    paper.style.top = Mathf.Round(Mathf.Clamp(at.y, 0, height - h) + (h - paperHeight) / 2);
                    return;
                }
                paper.style.left = Mathf.Round(dialog.contentRect.x + (width - paperWidth) / 2);
                paper.style.top = Mathf.Round(dialog.contentRect.y + (height - paperHeight) / 2);
            }
            // A window refits in the same layout pass, possibly after the dialog.
            void FitSoon()
            {
                Fit();
                dialog.schedule.Execute(Fit);
            }
            void OwnerDetached(DetachFromPanelEvent _)
            {
                // The panel can detach the whole root one element at a time.
                if (root.Contains(owner) || !root.Contains(dialog)) return;
                cancel();
                dialog.RemoveFromHierarchy();
            }
            IDisposable fitting = C3UiScale.KeepFitted(dialog, FitSoon, dialog, paper);
            EventCallback<AttachToPanelEvent> attached = _ =>
            {
                polling = dialog.schedule.Execute(Fit).Every(250);
                if (root != owner) owner.RegisterCallback<DetachFromPanelEvent>(OwnerDetached);
            };
            dialog.RegisterCallback(attached);
            EventCallback<DetachFromPanelEvent>? detached = null;
            detached = _ =>
            {
                polling?.Pause();
                owner.UnregisterCallback<DetachFromPanelEvent>(OwnerDetached);
                if (root.Contains(dialog)) return;
                fitting.Dispose();
                dialog.UnregisterCallback(attached);
                dialog.UnregisterCallback(detached);
            };
            dialog.RegisterCallback(detached);
            root.Add(dialog);
        }

        /// <summary>
        /// The scale, within <paramref name="layer"/>, of the window
        /// <paramref name="element"/> belongs to: a tooltip over it is drawn at it.
        /// An element in no window keeps its own scale.
        /// </summary>
        internal static float ScaleIn(VisualElement element, VisualElement layer)
        {
            VisualElement window = element;
            for (VisualElement? current = element; current != null && current != layer; current = current.hierarchy.parent)
            {
                if (!current.ClassListContains(C3UiScale.WindowClass)) continue;
                window = current;
                break;
            }
            return Absolute(window) / Absolute(layer);
        }

        internal static bool Shown(VisualElement element)
        {
            for (VisualElement? current = element; current != null; current = current.parent)
                if (current.style.display == DisplayStyle.None || current.resolvedStyle.display == DisplayStyle.None)
                    return false;
            return true;
        }

        // After each input update while its session lasts (C3SessionUi).
        internal void Poll()
        {
            // Editor updates repeat the player's keys while the editor has focus.
            if (InputState.currentUpdateType is InputUpdateType.Editor or InputUpdateType.BeforeRender) return;
            if (FocusedWindow is { } window && !Shown(window)) FocusPreviousWindow();
            if (Keyboard.current?.escapeKey.wasPressedThisFrame == true) Escape();
        }

        private Layer? Topmost(IPanel? panel)
        {
            for (int index = Stack.Count - 1; index >= 0; index--)
                if (Stack[index].Element is { } element && element.panel == panel && panel != null && Shown(element))
                    return Stack[index];
            return null;
        }

        private void Watch(VisualElement root)
        {
            if (WatchedRoots.TryGetValue(root, out _)) return;
            WatchedRoots.Add(root, root);
            root.RegisterCallback<KeyDownEvent>(OnKeyDown, TrickleDown.TrickleDown);
            root.RegisterCallback<NavigationMoveEvent>(OnNavigationMove, TrickleDown.TrickleDown);
            root.RegisterCallback<NavigationSubmitEvent>(OnNavigationSubmit, TrickleDown.TrickleDown);
        }

        // Enter is a text layer's (the chat) while it is on top, and the Enter
        // that sent or opened a line stays its own. The UI module submits that
        // key to the panel it last talked to, perhaps a clicked button's
        // (Edit/Play), before or after the chat reads it: no window takes it then.
        public void ConsumeSubmit() => consumedSubmitFrame = Time.frameCount;
        private int consumedSubmitFrame = -2;

        private void OnNavigationSubmit(NavigationSubmitEvent evt)
        {
            bool textOnTop = Stack.Count > 0 && Stack[^1] is { TakesText: true, Element: { } owner } &&
                owner.panel != null && Shown(owner) && !(evt.target is VisualElement target && owner.Contains(target));
            // The frame count starts over with each play session.
            if (textOnTop || Time.frameCount - consumedSubmitFrame is >= 0 and <= 1) evt.StopImmediatePropagation();
        }

        // Tab cycles the topmost layer's controls; a field that uses Tab takes it first.
        private void OnKeyDown(KeyDownEvent evt)
        {
            if (evt.keyCode != KeyCode.Tab || evt.target is not VisualElement target) return;
            for (VisualElement? current = target; current != null; current = current.parent)
            {
                if (!TabTakers.TryGetValue(current, out Func<bool>? take) || !take()) continue;
                evt.StopPropagation();
                target.focusController?.IgnoreEvent(evt);
                return;
            }
            if (Topmost(target.panel) is not { Element: { } layer } top) return;
            // A tool window leaves Tab to the HUD (the players overlay's key)
            // unless it is being typed in (HoldsFocus).
            if (top.Tool && !HoldsFocus(target.panel)) return;
            List<VisualElement> targets = FocusTargets(layer);
            if (targets.Count > 0)
            {
                int current = layer.focusController?.focusedElement is VisualElement focused ? targets.IndexOf(focused) : -1;
                int next = current < 0
                    ? evt.shiftKey ? targets.Count - 1 : 0
                    : (current + (evt.shiftKey ? -1 : 1) + targets.Count) % targets.Count;
                targets[next].Focus();
            }
            else if (layer.focusable) layer.Focus();
            evt.StopPropagation();
            layer.focusController?.IgnoreEvent(evt);
        }

        // The panel's own Tab navigation would walk out of the topmost layer.
        private void OnNavigationMove(NavigationMoveEvent evt)
        {
            if (evt.direction is not (NavigationMoveEvent.Direction.Next or NavigationMoveEvent.Direction.Previous)) return;
            if (evt.target is not VisualElement target || Topmost(target.panel) == null) return;
            evt.StopPropagation();
            target.focusController?.IgnoreEvent(evt);
        }

        private static List<VisualElement> FocusTargets(VisualElement layer)
        {
            List<VisualElement> targets = layer.Query<VisualElement>().ToList()
                .Where(element => element != layer && element.canGrabFocus && element.tabIndex >= 0 && Shown(element))
                .ToList();
            // A text field delegates focus to its editor: one tab stop.
            return targets.Where(element => !targets.Any(ancestor => ancestor != element && ancestor.Contains(element)))
                .ToList();
        }

        // Focus returns to where it was before the layer opened, unless a
        // host already placed it in the layer now on top.
        private void Restore(IPanel? panel, VisualElement? previous)
        {
            if (panel == null) return;
            panel.visualTree.schedule.Execute(() =>
            {
                VisualElement? top = Topmost(panel)?.Element;
                bool Inside(VisualElement? element) =>
                    element != null && element.panel == panel && (top == null || top.Contains(element));
                if (Inside(panel.focusController.focusedElement as VisualElement)) return;
                if (Inside(previous)) previous!.Focus();
                else if (top != null) C3OpeningFocus.Focus(top);
            });
        }

        // The topmost shown window opened before the dialog in its own root;
        // else one in another root drawn under it, as the HUD is under the
        // menu's match papers.
        private static float? WindowScale(VisualElement layer, VisualElement dialog)
        {
            VisualElement? window = null;
            void Consider(VisualElement scope) => scope.Query(className: C3UiScale.WindowClass).ForEach(candidate =>
            {
                if (Shown(candidate) && !dialog.Contains(candidate)) window = candidate;
            });
            foreach (VisualElement below in layer.Children())
            {
                if (below == dialog) break;
                Consider(below);
            }
            if (window == null && C3ControlsRoot.SessionOf(layer) is { } session)
                foreach (C3ControlsRoot other in session.Ui.Roots)
                    if (other != layer && !other.Contains(dialog) && !layer.Contains(other) && Shown(other))
                        Consider(other);
            return window == null ? null : Absolute(window) / Absolute(layer);
        }

        // On-screen size of one of the element's points: its own and every
        // ancestor's scale, then its panel's. A window's own fit is inline and
        // applies before the next style pass. The hierarchy parent, since a
        // modal's scaled shell is no logical parent of its content.
        private static float Absolute(VisualElement element)
        {
            float scale = element.panel?.scaledPixelsPerPoint ?? 1;
            for (VisualElement? current = element; current != null; current = current.hierarchy.parent)
            {
                StyleScale inline = current.style.scale;
                scale *= inline.keyword == StyleKeyword.Undefined ? inline.value.value.x : current.resolvedStyle.scale.value.x;
            }
            return scale;
        }

        private sealed class Layer : IDisposable
        {
            public Layer(VisualElement? element, Func<bool> escape)
            {
                Element = element;
                Escape = escape;
            }

            public VisualElement? Element { get; }
            public Func<bool> Escape { get; }
            // The stack it is on, once it is.
            public C3Layers? Owner { get; set; }
            public VisualElement? Previous { get; set; }
            public bool Window { get; set; }
            // A pushed element takes text (a chat): Enter is its while on top.
            public bool TakesText { get; set; }
            // A HUD tool window (RegisterWindow): an armed command goes before it.
            public bool Tool { get; set; }
            public Action? Closed { get; set; }

            public void Dispose()
            {
                if (Owner?.Stack.Remove(this) == true) Closed?.Invoke();
            }
        }
    }
}
