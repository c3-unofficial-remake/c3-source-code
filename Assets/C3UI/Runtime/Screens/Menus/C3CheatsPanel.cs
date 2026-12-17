// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using C3Objects;
using C3UI.Assets;
using C3UI.Controls;
using C3UI.Localization;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    // The palette window: a floating window over the HUD, like the replay's;
    // its header drags it. The nation stays above the scrolling tiles, beside
    // the full-height scrollbar. The placing side is the players window's.
    public sealed class C3CheatsPanel : VisualElement
    {
        private readonly IReadOnlyList<WorldParticipant> participants;
        // The palette's, for its sides' colours; the other windows list no sides.
        private readonly C3Runtime.C3Process? process;
        private readonly C3ScrollView scroll = new() { name = "cheats-scroll" };
        private readonly C3SkinHeader header = new() { name = "cheats-header" };
        private readonly C3CloseButton close = new();
        private Vector2 pressStart;
        private Vector2 pressOrigin;
        private VisualElement? canvas;
        private bool placed;
        private readonly bool leftOfPalette;

        internal C3CheatsPanel(C3Runtime.C3Process process, Localization.C3UiText uiText, IReadOnlyList<WorldParticipant> participants,
            IEnumerable<C3EditorPaletteEntry> entries, C3UiAssetCatalog icons, C3UnitControlLocalization text,
            IReadOnlyDictionary<C3NationUnitId, C3ResourceKind> mines, PlayerSlotId controlledSide,
            (C3NationUnitId, string)? balloon)
            : this("cheats-panel", "ui.cheats.palette", "Palette", new C3ObjectPaletteView(uiText, entries, icons, text, mines, balloon))
        {
            this.participants = participants;
            this.process = process;
            SetContentEnabled(controlledSide.IsValid);
            Palette.Nation.RegisterValueChangedCallback(_ => scroll.scrollOffset = Vector2.zero);
            Choose(controlledSide);
        }

        // The same window over other content: the editor's scenery palette,
        // left of the palette window.
        internal C3CheatsPanel(string name, string titleKey, string title, VisualElement content)
        {
            participants = Array.Empty<WorldParticipant>();
            // The windows share the palette window's look (C3Cheats.uss).
            this.name = "cheats-panel";
            if (name != this.name) AddToClassList(name);
            leftOfPalette = name != this.name;
            WindowName = name;
            Content = content;
            focusable = true;
            C3Layers.Register(this, HandleEscape);
            styleSheets.Add(Resources.Load<StyleSheet>("C3Cheats"));
            // Its section headings are the Custom Game rules' (C3SettingsModal does the same).
            styleSheets.Add(Resources.LoadAll<StyleSheet>("C3CustomGameV2").Single(sheet => sheet.name == "C3CustomGameV2"));
            var frame = new C3Metal();
            Add(frame);
            var grip = new VisualElement { name = "cheats-grip", pickingMode = PickingMode.Ignore };
            grip.AddToClassList("c3-window-grip");
            header.Insert(0, grip);
            header.SetTitleKey(titleKey, title);
            header.TitleLabel.style.flexGrow = 1;
            // The match rules' fold button (C3MatchRulesWindow), before the close button.
            header.Add(fold);
            header.Add(close);
            header.AddToClassList("c3-cursor-move");
            fold.AddToClassList("c3-cursor-default");
            close.AddToClassList("c3-cursor-default");
            fold.clicked += () =>
            {
                Folded = !Folded;
                FoldToggled?.Invoke(Folded);
            };
            close.clicked += () => Closed?.Invoke();
            frame.Add(header);
            frame.Add(divider);
            // The scroll view draws the skin under the list; a header over
            // it has its own.
            frame.Add(body);
            scroll.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            // The scroller and its divider show only while the body overflows.
            scroll.verticalScrollerVisibility = ScrollerVisibility.Auto;
            scroll.ClearsGrip = true;
            scroll.VerticalRail.Add(new C3Rule { Orientation = C3RuleOrientation.Vertical });
            scroll.contentContainer.RegisterCallback<GeometryChangedEvent>(_ => FitRail());
            scroll.contentViewport.RegisterCallback<GeometryChangedEvent>(_ => FitRail());
            if (content is C3ObjectPaletteView palette)
            {
                body.Add(palette);
                scroll.Add(palette.Grid);
                palette.Add(scroll);
                AddHeader(palette.Nation);
            }
            else if (content is C3SceneryPaletteView scenery)
            {
                body.Add(scenery);
                scroll.Add(scenery.Grid);
                scenery.Add(scroll);
                AddHeader(scenery.Brush);
            }
            else if (content is C3PatternPaletteView patterns)
            {
                // The list on the body's skin under the switch's metal, its scrollbar at the window's edge.
                body.Add(patterns);
                scroll.Add(patterns.List);
                patterns.Add(scroll);
            }
            else
            {
                body.Add(scroll);
                scroll.Add(content);
            }
            // Over the content, under the resize grip: the content's own
            // tooltips and bound tiles stay quiet while it is unavailable.
            unavailable.style.position = Position.Absolute;
            unavailable.style.left = unavailable.style.top = unavailable.style.right = unavailable.style.bottom = 0;
            unavailable.style.display = DisplayStyle.None;
            body.Add(unavailable);
            // Four to twelve command tiles across, with the frame and rail.
            body.Add(content is C3TerrainPage or C3ObjectInspectorPage
                // As tall as its rows, but no taller than the palette window: the tiles scroll.
                ? C3WindowResize.HorizontalGrip(this, 280, 520, scroll, 480)
                : C3WindowResize.Grip(this, new Vector2(234, 180), new Vector2(604, 800)));
            header.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button != 0 || evt.target is VisualElement target &&
                    (target == close || close.Contains(target) || target == fold || fold.Contains(target))) return;
                pressStart = (Vector2)evt.position;
                pressOrigin = new Vector2(resolvedStyle.left, resolvedStyle.top);
                header.CapturePointer(evt.pointerId);
                evt.StopPropagation();
            });
            header.RegisterCallback<PointerMoveEvent>(evt =>
            {
                if (!header.HasPointerCapture(evt.pointerId)) return;
                Vector2 delta = ((Vector2)evt.position - pressStart) / Mathf.Max(0.01f, worldTransform.lossyScale.x);
                MoveTo(pressOrigin + delta);
            });
            header.RegisterCallback<PointerUpEvent>(evt =>
            {
                if (header.HasPointerCapture(evt.pointerId)) header.ReleasePointer(evt.pointerId);
            });
            RegisterCallback<GeometryChangedEvent>(_ => KeepInside());
            RegisterCallback<AttachToPanelEvent>(_ =>
            {
                canvas = parent;
                canvas?.RegisterCallback<GeometryChangedEvent>(OnParentResized);
            });
            RegisterCallback<DetachFromPanelEvent>(_ =>
            {
                canvas?.UnregisterCallback<GeometryChangedEvent>(OnParentResized);
                canvas = null;
            });
        }

        public C3Select Nation => Palette.Nation;
        public VisualElement Content { get; }
        // Which tool window it is, as its host remembers its fold.
        public string WindowName { get; }

        // Folded, the window is its header alone, as wide as it was;
        // unfolded, it takes back its height.
        public bool Folded
        {
            get => body.style.display == DisplayStyle.None;
            set
            {
                if (Folded == value) return;
                if (value) expandedHeight = style.height;
                body.style.display = divider.style.display = value ? DisplayStyle.None : DisplayStyle.Flex;
                style.height = value ? StyleKeyword.Auto : expandedHeight;
                // A window as tall as its rows has them pinned by its grip
                // (C3WindowResize), which pins them again once unfolded.
                if (value) style.minHeight = style.maxHeight = StyleKeyword.Null;
                fold.Art = value ? "expand" : "unexpand";
            }
        }

        // The player folded or unfolded the window.
        public event Action<bool>? FoldToggled;

        private readonly C3ArtButton fold = new() { name = "cheats-fold", Art = "unexpand" };
        private readonly C3Rule divider = new();
        private readonly VisualElement body = new() { name = "cheats-body" };
        private StyleLength expandedHeight;

        // The editor's Play: the window stays, its controls darken, and a
        // tooltip over them says why, until Edit comes back.
        public bool Unavailable
        {
            get => unavailable.style.display == DisplayStyle.Flex;
            set
            {
                unavailable.style.display = value ? DisplayStyle.Flex : DisplayStyle.None;
                unavailable.tooltip = value
                    ? C3UiText.KeyOf(this, "ui.editor.tool_unavailable_in_play", "Not available in Play mode. Pause or Stop to edit.")
                    : string.Empty;
                Content.SetEnabled(contentEnabled && !value);
            }
        }

        // The content's own state (the palette's without a side), apart from Play's.
        public void SetContentEnabled(bool enabled)
        {
            contentEnabled = enabled;
            Content.SetEnabled(enabled && !Unavailable);
        }

        private readonly VisualElement unavailable = new() { name = "cheats-unavailable" };
        private bool contentEnabled = true;
        public C3ObjectPaletteView Palette => (C3ObjectPaletteView)Content;
        public event Action? Closed;
        public event Action? SelectionCancelled;

        private bool HandleEscape()
        {
            if (Content is C3ObjectPaletteView { Selected: not null } palette)
                palette.SetSelected(null);
            else if (Content is C3SceneryPaletteView { SelectedVariants: not null } scenery)
                scenery.SetSelected(null);
            else if (Content is C3PatternPaletteView { Selection: { Count: > 0 } } patterns)
                patterns.SetSelected(null);
            else
            {
                Closed?.Invoke();
                return true;
            }
            SelectionCancelled?.Invoke();
            return true;
        }

        // The palette's tiles take the controlled side's colour, as the
        // original's do, and it shows that side's country.
        public void Choose(PlayerSlotId side)
        {
            WorldParticipant? owner = participants.FirstOrDefault(participant => participant.SlotId == side);
            Palette.TeamColor = owner != null ? C3PlayerColors.Of(process!, owner.Color) : Color.clear;
            // Only a new side changes the country: a nation picked by hand
            // stays while the side does.
            if (side == countrySide) return;
            countrySide = side;
            int country = owner == null ? -1 : Palette.Nations.ToList().IndexOf(owner.CountrySid);
            if (country < 0 || country == Nation.index) return;
            // Before the window is shown a change sends no event, so the
            // tiles follow here.
            Nation.SetValueWithoutNotify(Nation.choices[country]);
            Palette.ShowNation(Palette.Nations[country]);
        }

        private PlayerSlotId? countrySide;

        public void MoveTo(Vector2 position)
        {
            Rect area = parent?.contentRect ?? Rect.zero;
            style.right = StyleKeyword.Auto;
            style.left = Mathf.Clamp(position.x, 0, Mathf.Max(0, area.width - resolvedStyle.width));
            style.top = Mathf.Clamp(position.y, 0, Mathf.Max(0, area.height - resolvedStyle.height));
        }

        private void AddHeader(VisualElement control)
        {
            var header = new C3Skin();
            var row = new C3Flex { Padding = new C3Insets(C3Space.Inset) };
            header.Add(row);
            scroll.AddHeader(header);
            row.Add(control);
        }

        private void FitRail()
        {
            DisplayStyle display = scroll.contentContainer.layout.height > scroll.contentViewport.layout.height + 0.5f
                ? DisplayStyle.Flex : DisplayStyle.None;
            scroll.VerticalRail.style.display = display;
        }

        private void OnParentResized(GeometryChangedEvent evt) => KeepInside();

        // The menu bar's strip (C3CheatsBar) (C3HudLayout.TopInset), which the
        // window first opens under.
        public float TopInset
        {
            get => topInset;
            set
            {
                if (Mathf.Approximately(topInset, value)) return;
                topInset = value;
                placed = false;
                KeepInside();
            }
        }

        private float topInset;

        private void KeepInside()
        {
            Rect area = parent?.contentRect ?? Rect.zero;
            if (area.width <= 0 || float.IsNaN(resolvedStyle.width)) return;
            if (!placed)
            {
                placed = true;
                // Under the players window (C3HudSpectatorPlayers); the
                // scenery palette left of the palette.
                MoveTo(new Vector2(area.width - resolvedStyle.width * (leftOfPalette ? 2 : 1), 230 + topInset));
            }
            else MoveTo(new Vector2(style.left.value.value, style.top.value.value));
        }
    }
}
