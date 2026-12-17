// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using C3Runtime;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    /// <summary>
    /// The tex02.tooltip 9-slice around an 8px slot that holds
    /// the header, description, requirement and error sections 15px apart.
    /// One tooltip is shared by every anchor in a controls root; <see cref="Bind"/>
    /// fills it when hover or focus has rested on an anchor for 100 ms, or at
    /// once while it shows another's or the pointer comes back from an anchor
    /// inside onto the one around it.
    /// </summary>
    /// <summary>Where a container's tooltips go first.</summary>
    public enum C3TooltipPlacement
    {
        // Above the anchor, else below: lists, grids, command slots.
        Around,
        // Under an edge-anchored bar, from its side nearest the screen edge.
        Below,
        // Beside a vertical stack or form row, centred on it, right then left.
        Beside,
        // Left of a column on the right edge, centred on its cell.
        Left,
        // Left of a column's head on the right edge, its top at the head's,
        // so it never rises over what lies above the column.
        LeftTop
    }

    [UxmlElement]
    public partial class C3Tooltip : C3MaterialContainer
    {
        // The original puts three spaces between cost pairs; kept from collapsing.
        public const string CostSeparator = "\u00a0\u00a0\u00a0";
        // Every tooltip line box is serif13's 22px pitch, whatever the font size.
        private const string LineHeight = "<line-height=22px>";
        // Stay this far inside the controls root and away from the anchor.
        private const float EdgeGap = 8;
        // Text wraps at the detailed tooltip's width, never one screen-wide line.
        private const float MaxWidth = 449;
        private readonly StringBuilder builder = new();
        // Anchors whose owner fills the tooltip; their tooltip string, if any, stays unshown.
        [C3ProcessShared("an attached property of each anchor element")]
        private static readonly ConditionalWeakTable<VisualElement, Binding> Bound = new();

        private readonly Label title;
        private readonly Label costs;
        private readonly Label description;
        private readonly VisualElement notes;
        private readonly VisualElement requirements;
        private readonly Label error;
        private VisualElement? anchor;
        private C3TooltipPlacement placement;
        private C3TooltipContent? renderedContent;
        private C3ControlsRoot? host;
        private IVisualElementScheduledItem? positioning;
        private IDisposable? escape;
        private IVisualElementScheduledItem? fading;
        private int fadeVersion;

        public C3Tooltip() : base("c3-tooltip", "tooltip")
        {
            pickingMode = PickingMode.Ignore;
            styleSheets.Add(Resources.Load<StyleSheet>("C3Tooltip")
                ?? throw new InvalidOperationException("C3Tooltip.uss is missing."));
            (Resources.Load<VisualTreeAsset>("C3Tooltip")
                ?? throw new InvalidOperationException("C3Tooltip.uxml is missing.")).CloneTree(Slot);
            title = this.Q<Label>("title");
            costs = this.Q<Label>("costs");
            description = this.Q<Label>("description");
            notes = this.Q("notes");
            requirements = this.Q("requirements");
            error = this.Q<Label>("error");
            foreach (Label label in this.Query<Label>().ToList()) label.enableRichText = true;
            // A pointer passing over the tooltip must still reach what it
            // describes: a chart under it would read that as the pointer leaving.
            foreach (VisualElement part in this.Query<VisualElement>().ToList()) part.pickingMode = PickingMode.Ignore;
            style.display = DisplayStyle.None;
            style.opacity = 0;
            // Placed right after layout, before the frame draws: the poll
            // alone would draw it a frame at the anchor's or its own old size.
            RegisterCallback<GeometryChangedEvent>(OnGeometryChanged);
            RegisterCallback<DetachFromPanelEvent>(_ => Hide());
        }

        public Label TitleLabel => title;
        public Label CostsLabel => costs;
        public Label DescriptionLabel => description;
        public VisualElement Requirements => requirements;
        public Label ErrorLabel => error;
        public bool Detailed => ClassListContains("c3-tooltip-detailed");
        // The element it is shown for; it follows that element as it moves.
        public VisualElement? Anchor => anchor;

        public void SetContent(C3TooltipContent content)
        {
            if (renderedContent != null && renderedContent.SameContent(content)) return;
            renderedContent = content;
            EnableInClassList("c3-tooltip-detailed", content.Detailed && content.Notes.Count == 0);
            builder.Clear().Append(LineHeight);
            AppendName(content.Title);
            if (content.Hotkey.Length > 0) builder.Append(" (").Append(Plain(content.Hotkey)).Append(')');
            title.text = builder.ToString();

            builder.Clear().Append(LineHeight);
            foreach (C3TooltipCost cost in content.Costs)
            {
                if (builder.Length > LineHeight.Length) builder.Append(CostSeparator);
                builder.Append(Plain(cost.Label)).Append(": <color=").Append(cost.Shortfall ? C3TextColors.Negative : C3TextColors.Value).Append('>')
                    .Append(Plain(cost.Value)).Append("</color>");
            }
            SetSection(costs, content.Costs.Count > 0);

            builder.Clear().Append(LineHeight);
            foreach (string line in content.Description.Split('\n'))
            {
                if (line.Trim().Length == 0) continue;
                if (builder.Length > LineHeight.Length) builder.Append('\n');
                builder.Append("— ").Append(Plain(line.Trim()));
            }
            SetSection(description, builder.Length > LineHeight.Length);

            while (notes.childCount < content.Notes.Count)
                notes.Add(new Label { name = "note", enableRichText = true, pickingMode = PickingMode.Ignore });
            for (int index = 0; index < notes.childCount; index++)
            {
                var note = (Label)notes[index];
                bool used = index < content.Notes.Count;
                note.style.display = used ? DisplayStyle.Flex : DisplayStyle.None;
                if (used) note.text = LineHeight + content.Notes[index];
            }
            notes.style.display = content.Notes.Count > 0 ? DisplayStyle.Flex : DisplayStyle.None;

            while (requirements.childCount < content.Requirements.Count)
                requirements.Add(new Label { name = "requirement", enableRichText = true, pickingMode = PickingMode.Ignore });
            for (int index = 0; index < requirements.childCount; index++)
            {
                var group = (Label)requirements[index];
                bool used = index < content.Requirements.Count;
                group.style.display = used ? DisplayStyle.Flex : DisplayStyle.None;
                if (!used) continue;
                C3TooltipRequirement requirement = content.Requirements[index];
                builder.Clear().Append(LineHeight).Append("<color=").Append(C3TextColors.Negative).Append('>')
                    .Append(Plain(requirement.Title)).Append("</color>");
                foreach (C3TooltipName item in requirement.Items)
                {
                    builder.Append('\n');
                    AppendName(item);
                }
                group.text = builder.ToString();
            }
            requirements.style.display = content.Requirements.Count > 0 ? DisplayStyle.Flex : DisplayStyle.None;

            error.text = LineHeight + Plain(content.Error);
            error.style.display = content.Error.Length > 0 ? DisplayStyle.Flex : DisplayStyle.None;
        }

        private void SetSection(Label label, bool visible)
        {
            label.text = builder.ToString();
            label.style.display = visible ? DisplayStyle.Flex : DisplayStyle.None;
        }

        private void AppendName(C3TooltipName name)
        {
            builder.Append(Plain(name.Text));
            if (name.Qualifier.Length > 0)
                builder.Append("<color=").Append(C3TextColors.Value).Append('>').Append(Plain(name.Qualifier)).Append("</color>");
        }

        // Game text is shown as written, never parsed as markup.
        public static string Escape(string text) => Plain(text);

        private static string Plain(string text) =>
            text.IndexOf('<') < 0 ? text : "<noparse>" + text + "</noparse>";

        // The owner disposes bindings when it replaces its view.
        public IDisposable Bind(VisualElement target, Func<C3TooltipContent?> content) =>
            new Binding(this, target, content);

        /// <summary>
        /// Shows the tooltip strings in a controls root, including the full
        /// text Unity puts there for an elided label, in one tooltip of its
        /// own. The engine's own tooltip box never shows.
        /// </summary>
        internal static void ServeTooltipStrings(C3ControlsRoot root) => _ = new StringTooltips(root);

        public void Show(VisualElement target)
        {
            C3ControlsRoot root = target.GetFirstAncestorOfType<C3ControlsRoot>()
                ?? throw new InvalidOperationException("Tooltips require a C3ControlsRoot ancestor.");
            Hide();
            if (parent != root) root.hierarchy.Add(this);
            host = root;
            anchor = target;
            placement = PlacementOf(target, root);
            // Escape hides it and still reaches whatever it covers.
            escape = C3Layers.Of(root)?.Push(() =>
            {
                Hide();
                return false;
            });
            anchor.RegisterCallback<DetachFromPanelEvent>(OnAnchorDetached);
            anchor.RegisterCallback<GeometryChangedEvent>(OnGeometryChanged);
            style.display = DisplayStyle.Flex;
            style.visibility = Visibility.Hidden;
            BeginFade(visible: true);
            BringToFront();
            positioning = schedule.Execute(Position).Every(33);
        }

        public void Hide()
        {
            positioning?.Pause();
            positioning = null;
            escape?.Dispose();
            escape = null;
            anchor?.UnregisterCallback<DetachFromPanelEvent>(OnAnchorDetached);
            anchor?.UnregisterCallback<GeometryChangedEvent>(OnGeometryChanged);
            anchor = null;
            host = null;
            if (style.display == DisplayStyle.None) return;
            BeginFade(visible: false);
        }

        private void BeginFade(bool visible)
        {
            fading?.Pause();
            int version = ++fadeVersion;
            float start = visible ? 0 : Mathf.Clamp01(resolvedStyle.opacity);
            float end = visible ? 1 : 0;
            float started = Time.realtimeSinceStartup;
            style.opacity = start;
            fading = schedule.Execute(() =>
            {
                if (version != fadeVersion) return;
                float progress = Mathf.Clamp01((Time.realtimeSinceStartup - started) / 0.12f);
                style.opacity = Mathf.Lerp(start, end, progress);
                if (progress >= 1)
                {
                    fading?.Pause();
                    fading = null;
                    if (visible) return;
                    style.display = DisplayStyle.None;
                    // A hidden tooltip leaves the root: the menu's root
                    // blocks match input while it holds anything.
                    RemoveFromHierarchy();
                }
            }).Every(16);
        }

        private void HideFor(VisualElement target)
        {
            if (anchor == target) Hide();
        }

        public void RefreshFor(VisualElement target, Func<C3TooltipContent?> content)
        {
            if (anchor != target) return;
            C3TooltipContent? updated = content();
            if (updated == null) Hide();
            else SetContent(updated);
        }

        private void OnAnchorDetached(DetachFromPanelEvent evt) => Hide();

        private void OnGeometryChanged(GeometryChangedEvent evt)
        {
            if (positioning != null) Position();
        }

        private void Position()
        {
            if (host == null || anchor == null || float.IsNaN(layout.width)) return;
            Rect bounds = host.WorldToLocal(anchor.worldBound);
            Rect available = host.contentRect;
            float scale = C3Layers.ScaleIn(anchor, host);
            if (!(scale > 0) || !float.IsFinite(scale)) return;
            // A scrolled-out command must not leave a floating tooltip behind.
            for (VisualElement ancestor = anchor.parent; ancestor != null && ancestor != host; ancestor = ancestor.parent)
            {
                if (ancestor is ScrollView scroll && !scroll.contentViewport.worldBound.Overlaps(anchor.worldBound))
                {
                    style.visibility = Visibility.Hidden;
                    return;
                }
            }
            if (!available.Overlaps(bounds))
            {
                // A scaled anchor can be outside its host until layout catches up.
                style.visibility = Visibility.Hidden;
                return;
            }
            if (style.scale.value.value.x != scale)
            {
                style.transformOrigin = new TransformOrigin(0, 0);
                style.scale = new Scale(new Vector2(scale, scale));
            }
            float maxWidth = Mathf.Clamp(available.width / scale - 2 * EdgeGap, 0, MaxWidth);
            if (style.maxWidth.value.value != maxWidth) style.maxWidth = maxWidth;
            Vector2 place = Place(bounds, new Vector2(layout.width, layout.height) * scale, available, EdgeGap * scale, placement);
            if (style.left.value.value != place.x) style.left = place.x;
            if (style.top.value.value != place.y) style.top = place.y;
            style.visibility = Visibility.Visible;
        }

        /// <summary>
        /// Sets where tooltips of the container's elements go; the nearest
        /// container that sets one wins.
        /// </summary>
        public static void Prefer(VisualElement container, C3TooltipPlacement preferred)
        {
            foreach (C3TooltipPlacement each in Enum.GetValues(typeof(C3TooltipPlacement)))
                container.EnableInClassList(PlacementClass(each), each == preferred);
        }

        private static string PlacementClass(C3TooltipPlacement placement) =>
            "c3-tooltip-" + placement.ToString().ToLowerInvariant();

        private static C3TooltipPlacement PlacementOf(VisualElement target, VisualElement root)
        {
            for (VisualElement? current = target; current != null && current != root; current = current.hierarchy.parent)
                foreach (C3TooltipPlacement each in Enum.GetValues(typeof(C3TooltipPlacement)))
                    if (current.ClassListContains(PlacementClass(each))) return each;
            return C3TooltipPlacement.Around;
        }

        /// <summary>
        /// Where a tooltip of this size goes for this anchor, all in the
        /// controls root's space, shifted to stay gap inside the area. The
        /// placement is tried first; otherwise left-aligned above
        /// the anchor, else below it, else beside it, right then left. It
        /// covers the anchor only when it fits nowhere.
        /// </summary>
        public static Vector2 Place(Rect anchor, Vector2 size, Rect area, float gap,
            C3TooltipPlacement placement = C3TooltipPlacement.Around)
        {
            float minX = area.xMin + gap;
            float maxX = Mathf.Max(minX, area.xMax - size.x - gap);
            float minY = area.yMin + gap;
            float maxY = Mathf.Max(minY, area.yMax - size.y - gap);
            float above = anchor.yMin - gap - size.y;
            float below = anchor.yMax + gap;
            float right = anchor.xMax + gap;
            float left = anchor.xMin - gap - size.x;
            // Under a bar, from the anchor's side nearest the screen edge.
            bool fromRight = placement == C3TooltipPlacement.Below && anchor.center.x > area.center.x;
            float x = Mathf.Clamp(fromRight ? anchor.xMax - size.x : anchor.xMin, minX, maxX);
            float y = Mathf.Clamp(placement is C3TooltipPlacement.Beside or C3TooltipPlacement.Left
                ? anchor.center.y - size.y / 2 : anchor.yMin, minY, maxY);
            if (placement is C3TooltipPlacement.Left or C3TooltipPlacement.LeftTop && left >= minX) return new Vector2(left, y);
            if (placement == C3TooltipPlacement.Beside)
            {
                if (right <= maxX) return new Vector2(right, y);
                if (left >= minX) return new Vector2(left, y);
            }
            if (placement == C3TooltipPlacement.Below && below <= maxY) return new Vector2(x, below);
            if (above >= minY) return new Vector2(x, above);
            if (below <= maxY) return new Vector2(x, below);
            if (right <= maxX) return new Vector2(right, y);
            if (left >= minX) return new Vector2(left, y);
            // Nowhere clear: the roomier of above and below, kept on screen.
            return new Vector2(x, Mathf.Clamp(anchor.yMin - area.yMin > area.yMax - anchor.yMax ? above : below, minY, maxY));
        }

        private sealed class Binding : IDisposable
        {
            private readonly C3Tooltip tooltip;
            private readonly VisualElement target;
            private readonly Func<C3TooltipContent?> content;
            private IVisualElementScheduledItem? pending;
            private bool hovered;
            private bool focused;

            public Binding(C3Tooltip tooltip, VisualElement target, Func<C3TooltipContent?> content)
            {
                this.tooltip = tooltip;
                this.target = target;
                this.content = content;
                target.RegisterCallback<PointerEnterEvent>(OnEnter);
                target.RegisterCallback<PointerLeaveEvent>(OnLeave);
                target.RegisterCallback<FocusInEvent>(OnFocus);
                target.RegisterCallback<FocusOutEvent>(OnBlur);
                target.RegisterCallback<DetachFromPanelEvent>(OnDetach);
                Bound.AddOrUpdate(target, this);
            }

            private void OnEnter(PointerEnterEvent evt) { hovered = true; Update(); }
            // A click focuses a button and the focus stays: leaving it must
            // still hide the tooltip. Focus shows it again on the next focus-in.
            private void OnLeave(PointerLeaveEvent evt)
            {
                hovered = false;
                focused = false;
                Update();
                // Back on an owner it lies in, such as a row under its icons:
                // that owner's tooltip shows again at once.
                for (VisualElement? outer = target.parent; outer != null; outer = outer.parent)
                    if (Bound.TryGetValue(outer, out Binding? owner) && owner.hovered)
                    {
                        owner.Update(now: true);
                        break;
                    }
            }
            private void OnFocus(FocusInEvent evt) { focused = true; Update(); }
            private void OnBlur(FocusOutEvent evt) { focused = false; Update(); }
            private void OnDetach(DetachFromPanelEvent evt)
            {
                hovered = false;
                focused = false;
                Update();
            }

            // now: without the hover delay, as when the pointer moves from one
            // owner straight onto another while a tooltip shows.
            private void Update(bool now = false)
            {
                pending?.Pause();
                pending = null;
                if (!hovered && !focused)
                {
                    tooltip.HideFor(target);
                    return;
                }
                if (tooltip.anchor == target)
                {
                    tooltip.RefreshFor(target, content);
                    return;
                }
                pending = target.schedule.Execute(() =>
                {
                    C3TooltipContent? shown = content();
                    if (shown == null) return;
                    tooltip.SetContent(shown);
                    tooltip.Show(target);
                    // The pointer leaves one anchor before it enters the next,
                    // so a tooltip fading out from the last still counts as shown.
                }).StartingIn(now || tooltip.style.display == DisplayStyle.Flex ? 0 : 100);
            }

            public void Dispose()
            {
                pending?.Pause();
                tooltip.HideFor(target);
                target.UnregisterCallback<PointerEnterEvent>(OnEnter);
                target.UnregisterCallback<PointerLeaveEvent>(OnLeave);
                target.UnregisterCallback<FocusInEvent>(OnFocus);
                target.UnregisterCallback<FocusOutEvent>(OnBlur);
                target.UnregisterCallback<DetachFromPanelEvent>(OnDetach);
                if (Bound.TryGetValue(target, out Binding? bound) && bound == this) Bound.Remove(target);
            }
        }

        private sealed class StringTooltips
        {
            private readonly C3ControlsRoot root;
            private C3Tooltip? tooltip;
            private VisualElement? owner;
            private IVisualElementScheduledItem? pending;
            private IVisualElementScheduledItem? watching;

            public StringTooltips(C3ControlsRoot root)
            {
                this.root = root;
                // The editor asks for a tooltip under the pointer and draws it
                // in its own box, at its own scale.
                root.RegisterCallback<TooltipEvent>(evt => evt.StopImmediatePropagation(), TrickleDown.TrickleDown);
                root.RegisterCallback<PointerOverEvent>(evt => Hover(evt.target as VisualElement), TrickleDown.TrickleDown);
                // A press acts on what it hovers (a select opens its list): the
                // tooltip goes and stays gone until the pointer leaves its owner.
                root.RegisterCallback<PointerDownEvent>(_ => Dismiss(), TrickleDown.TrickleDown);
                root.RegisterCallback<PointerLeaveEvent>(_ => Hover(null));
                root.RegisterCallback<DetachFromPanelEvent>(_ => Hover(null));
            }

            private void Hover(VisualElement? target)
            {
                VisualElement? found = Owner(target);
                if (found == owner) return;
                owner = found;
                pending?.Pause();
                pending = null;
                watching?.Pause();
                watching = null;
                tooltip?.Hide();
                if (owner != null) pending = root.schedule.Execute(Show).StartingIn(100);
            }

            private void Dismiss()
            {
                pending?.Pause();
                pending = null;
                watching?.Pause();
                watching = null;
                tooltip?.Hide();
            }

            // The nearest element with a tooltip string, unless a bound
            // tooltip or a nested root owns that part of the tree.
            private VisualElement? Owner(VisualElement? target)
            {
                for (VisualElement? current = target; current != null && current != root; current = current.hierarchy.parent)
                {
                    if (current is C3ControlsRoot || Bound.TryGetValue(current, out _)) return null;
                    if (!string.IsNullOrEmpty(current.tooltip)) return current;
                }
                return null;
            }

            private void Show()
            {
                pending = null;
                // An open list hides the tooltips of what it covers, never its own.
                if (owner?.panel == null || string.IsNullOrEmpty(owner.tooltip) ||
                    C3Select.ListHasFocus(owner.panel.focusController?.focusedElement) && !C3Select.ListHasFocus(owner)) return;
                tooltip ??= new C3Tooltip();
                tooltip.SetContent(C3TooltipContent.Text(owner.tooltip));
                tooltip.Show(owner);
                // Status lines change their text, and elided text its length, under the pointer.
                watching = root.schedule.Execute(Refresh).Every(100);
            }

            private void Refresh()
            {
                if (tooltip == null || owner == null || tooltip.Anchor != owner)
                {
                    watching?.Pause();
                    watching = null;
                    return;
                }
                if (string.IsNullOrEmpty(owner.tooltip)) tooltip.Hide();
                else tooltip.SetContent(C3TooltipContent.Text(owner.tooltip));
            }
        }
    }
}
