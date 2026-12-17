// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3UI.Localization;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls.Hud
{
    // Shared live/replay player views. The window drags by its header,
    // resizes by its grip, collapses to its header at its narrowest width
    // and closes; the first row restores the all-seeing view.
    public sealed class C3HudSpectatorPlayers : VisualElement
    {
        private readonly C3Table table = new() { name = "replay-players-list", ShowHeader = false, Selectable = false };
        private readonly List<VisualElement> rows = new();
        private readonly List<Label> scores = new();
        // The bot and country cells of every row, by column: each column is
        // as wide as its widest text, and the names take the rest.
        private readonly List<List<VisualElement>> fitted = new();
        private readonly C3SkinHeader header = new() { name = "replay-players-header" };
        private readonly C3ArtButton collapse = new() { name = "spectator-players-collapse", Art = "unexpand" };
        private readonly C3CloseButton close = new() { name = "spectator-players-close" };
        private readonly C3Rule divider = new();
        private readonly VisualElement body = new() { name = "replay-players-body" };
        private readonly C3Skin cameraRow = new() { name = "spectator-camera-row" };
        private readonly C3Rule cameraDivider = new() { name = "spectator-camera-divider" };
        public C3Select CameraMode { get; } = new() { name = "spectator-camera" };
        private VisualElement? canvas;
        private bool placed;
        private Vector2 pressStart;
        private Vector2 pressOrigin;
        private float expandedHeight = 170;
        private StyleLength expandedWidth;
        private const float BotsWidth = 520;
        // Flag, name, country and score columns remain distinct at the
        // minimum width.
        public const float CollapsedWidth = 280;

        public C3HudSpectatorPlayers()
        {
            name = "replay-players";
            focusable = true;
            C3Layers.Register(this, () => { Closed?.Invoke(); return true; });
            // A tool window: it keeps the keyboard only while typed in, so
            // Tab stays the players overlay's key.
            C3Layers.RegisterWindow(this);
            AddToClassList("c3-hud-replay-players");
            C3Metal frame = new();
            header.SetTitleKey("internet.players", "Players");
            header.TitleLabel.style.flexGrow = 1;
            header.Add(collapse);
            header.Add(close);
            header.AddToClassList("c3-cursor-move");
            collapse.AddToClassList("c3-cursor-default");
            close.AddToClassList("c3-cursor-default");
            collapse.clicked += () =>
            {
                Collapsed = !Collapsed;
                CollapseToggled?.Invoke(Collapsed);
            };
            close.clicked += () => Closed?.Invoke();
            frame.Add(header);
            frame.Add(divider);
            CameraMode.choices = new List<string> { "@ui.replay.follow", "@ui.replay.free_camera" };
            CameraMode.SetValueWithoutNotify(CameraMode.choices[1]);
            CameraMode.RegisterValueChangedCallback(_ => FollowChosen?.Invoke(CameraMode.index == 0));
            // On its own skin above a stock metal rule, matching other HUD tool windows.
            var cameraContent = new C3Flex { Padding = new C3Insets(C3Space.Tight, C3Space.Inset) };
            cameraContent.Add(CameraMode);
            cameraRow.Add(cameraContent);
            cameraRow.style.flexShrink = 0;
            cameraRow.style.display = DisplayStyle.None;
            cameraDivider.style.flexShrink = 0;
            cameraDivider.style.display = DisplayStyle.None;
            body.Add(cameraRow);
            body.Add(cameraDivider);
            table.Scroll.ClearsGrip = true;
            body.Add(table);
            // At the minimum height the scrollbar's arrows, thumb and the
            // grip's room fit.
            body.Add(C3WindowResize.Grip(this, new Vector2(CollapsedWidth, 126), new Vector2(640, 400)));
            frame.Add(body);
            Add(frame);
            header.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.button != 0 || evt.target is VisualElement target &&
                    (target == collapse || collapse.Contains(target) || target == close || close.Contains(target))) return;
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

        // 0 sees everything; n watches through the n-th player.
        public event Action<int>? EyesChosen;
        // A double click on a player (the editor goes to that side's start).
        public event Action<int>? PlayerDoubleClicked;
        // Its host hides it; the HUD's badge (or the cheats' panel) shows it again.
        public event Action? Closed;
        // True for following the chosen player's camera (shown when no replay window hosts it).
        public event Action<bool>? FollowChosen;
        public int Chosen { get; private set; }

        public bool ShowCameraMode
        {
            get => cameraRow.style.display != DisplayStyle.None;
            set
            {
                DisplayStyle display = value ? DisplayStyle.Flex : DisplayStyle.None;
                cameraRow.style.display = display;
                cameraDivider.style.display = display;
            }
        }

        public void ShowFollow(bool following, bool canFollow)
        {
            int index = following ? 0 : 1;
            if (CameraMode.index != index) CameraMode.SetValueWithoutNotify(CameraMode.choices[index]);
            if (CameraMode.enabledSelf != canFollow) CameraMode.SetEnabled(canFollow);
        }
        // The player collapsed or expanded the window.
        public event Action<bool>? CollapseToggled;

        public bool Collapsed
        {
            get => body.style.display == DisplayStyle.None;
            set
            {
                if (Collapsed == value) return;
                if (value && float.IsFinite(resolvedStyle.height)) expandedHeight = resolvedStyle.height;
                if (value) expandedWidth = style.width;
                body.style.display = divider.style.display = value ? DisplayStyle.None : DisplayStyle.Flex;
                style.height = value ? StyleKeyword.Auto : expandedHeight;
                style.width = value ? CollapsedWidth : expandedWidth;
                collapse.Art = value ? "expand" : "unexpand";
            }
        }

        // bot: the bot that plays a side (C3UiText.BotLabel); tooltip: a named
        // bot's name and type (C3UiText.PlayerTooltip), which a long name would
        // cut off in the row. Without everyone, the cheats' players window:
        // only sides to pick.
        public void SetPlayers(IReadOnlyList<(string Name, string? Bot, string Country, Color Flag, string? Tooltip)> players,
            bool everyone = true)
        {
            rows.Clear();
            scores.Clear();
            fitted.Clear();
            bool bots = players.Any(player => player.Bot != null);
            // One skin under every column, no rules between them.
            var columns = new List<C3TableColumn> { new(() => new VisualElement(), 0) };
            if (bots) columns.Add(new C3TableColumn(() => new VisualElement(), 0) { Divider = false, JoinsSkin = true });
            columns.Add(new C3TableColumn(() => new VisualElement(), 0) { Divider = false, JoinsSkin = true });
            columns.Add(new C3TableColumn(() => new VisualElement(), 66) { Stretch = false, Divider = false, JoinsSkin = true });
            table.SetColumns(columns.ToArray());
            Label label = Text(string.Empty, "replay-player-name");
            C3UiText.ApplyKey(label, "ui.spectator.everyone", "Everyone");
            Row(0, label, null, string.Empty, bots);
            table.SetRowVisible(0, everyone);
            // A bot column: the window opens wider, unless already resized.
            if (style.width.keyword == StyleKeyword.Null && bots) style.width = BotsWidth;
            for (int index = 0; index < players.Count; index++)
            {
                (string playerName, string? bot, string country, Color flag, string? tooltip) = players[index];
                var name = new VisualElement { pickingMode = PickingMode.Ignore };
                name.AddToClassList("replay-player-identity");
                C3Image flagImage = new() { Source = "hud-material://customgame.flag.2", Tint = flag, pickingMode = PickingMode.Ignore };
                flagImage.AddToClassList("replay-player-flag");
                name.Add(flagImage);
                name.Add(Text(playerName, "replay-player-name"));
                Row(index + 1, name, bot, country, bots).tooltip = tooltip ?? string.Empty;
            }
            Choose(Chosen);
        }

        public void SetScore(int playerIndex, int? score)
        {
            scores[playerIndex].text = score is { } value ? C3HudScore.Format(value) : string.Empty;
        }

        private VisualElement Row(int player, VisualElement name, string? bot, string country, bool bots)
        {
            // Everyone has only its name.
            VisualElement Cell(string text, string className) =>
                player > 0 ? Text(text, className) : new VisualElement { pickingMode = PickingMode.Ignore };
            var cells = new List<VisualElement> { name };
            if (bots) cells.Add(Cell(bot ?? string.Empty, "replay-player-bot"));
            cells.Add(Cell(country, "replay-player-country"));
            VisualElement score = Cell(string.Empty, "replay-player-score");
            if (score is Label label) scores.Add(label);
            cells.Add(score);
            VisualElement row = table.Row(cells.ToArray());
            for (int column = 1; column < cells.Count - 1; column++)
            {
                if (fitted.Count < column) fitted.Add(new List<VisualElement>());
                fitted[column - 1].Add(cells[column].parent);
                // Measured once its font is resolved.
                cells[column].RegisterCallback<GeometryChangedEvent>(_ => FitColumns());
            }
            row.name = "spectator-player-" + player;
            row.AddToClassList("replay-player");
            row.style.height = table.RowHeight;
            row.RegisterCallback<PointerDownEvent>(evt =>
            {
                if (evt.clickCount == 2) PlayerDoubleClicked?.Invoke(player);
            });
            row.RegisterCallback<ClickEvent>(evt =>
            {
                if (evt.clickCount < 2) EyesChosen?.Invoke(player);
            });
            rows.Add(row);
            table.Rows.AddRow(row);
            return row;
        }

        private void FitColumns()
        {
            foreach (List<VisualElement> cells in fitted)
            {
                float text = 0;
                foreach (VisualElement cell in cells)
                    if (cell.childCount > 0 && cell[0] is Label label && label.text.Length > 0)
                        text = Mathf.Max(text, Mathf.Ceil(label.MeasureTextSize(label.text, 0, MeasureMode.Undefined, 0, MeasureMode.Undefined).x));
                float width = text + cells[0].resolvedStyle.paddingLeft + cells[0].resolvedStyle.paddingRight;
                if (!float.IsFinite(width)) continue;
                foreach (VisualElement cell in cells)
                {
                    if (cell.style.width == width) continue;
                    cell.style.width = width;
                    cell.style.flexBasis = width;
                    cell.style.flexGrow = 0;
                }
            }
        }

        public void Choose(int chosen)
        {
            Chosen = chosen;
            for (int index = 0; index < rows.Count; index++)
                rows[index].EnableInClassList("replay-player-chosen", index == chosen);
            if (chosen < rows.Count) table.Select(chosen);
        }

        // The menu bar's strip (C3CheatsBar) (C3HudLayout.TopInset): the window
        // first opens under the resources below it.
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

        public void MoveTo(Vector2 position)
        {
            Rect area = parent?.contentRect ?? Rect.zero;
            style.right = StyleKeyword.Auto;
            style.left = Mathf.Clamp(position.x, 0, Mathf.Max(0, area.width - resolvedStyle.width));
            style.top = Mathf.Clamp(position.y, 0, Mathf.Max(0, area.height - resolvedStyle.height));
        }

        private void OnParentResized(GeometryChangedEvent evt) => KeepInside();

        private void KeepInside()
        {
            Rect area = parent?.contentRect ?? Rect.zero;
            if (area.width <= 0 || float.IsNaN(resolvedStyle.width)) return;
            if (!placed)
            {
                placed = true;
                MoveTo(new Vector2(area.width - resolvedStyle.width, 52 + topInset));
            }
            else MoveTo(new Vector2(style.left.value.value, style.top.value.value));
        }

        private static Label Text(string text, string className)
        {
            Label label = new(text) { pickingMode = PickingMode.Ignore, enableRichText = false };
            label.AddToClassList(className);
            return label;
        }
    }
}
