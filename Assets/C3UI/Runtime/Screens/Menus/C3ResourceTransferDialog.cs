// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.UnitControl;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    public sealed class C3ResourceTransferDialog : C3Screen
    {
        private static readonly Vector2 DesignSize = new(776, 390);
        // The original dialog lists food, wood, stone, then iron, coal, gold.
        internal static readonly IReadOnlyList<C3ResourceKind> ResourceOrder = new[]
        {
            C3ResourceKind.Food, C3ResourceKind.Wood, C3ResourceKind.Stone,
            C3ResourceKind.Iron, C3ResourceKind.Coal, C3ResourceKind.Gold
        };
        private static readonly NumberFormatInfo Grouped = new() { NumberGroupSeparator = " ", NumberGroupSizes = new[] { 3 } };
        private readonly Func<C3ResourceKind, int> stock;
        private readonly Func<C3ResourceTransferCommand, bool> submit;
        private readonly Label sent;
        private IVisualElementScheduledItem? fade;
        private readonly List<WorldParticipant> recipients = new();
        private readonly List<string> recipientNames = new();
        // List indices count the group headings; this maps them to recipients.
        private readonly List<int> recipientAt = new();
        private readonly Dictionary<C3ResourceKind, VisualElement> tiles = new();
        private readonly Dictionary<C3ResourceKind, int> shownStock = new();
        private readonly C3Input amountInput;
        private readonly C3Slider slider;
        private readonly Label max;
        private readonly Label summary;
        private int recipient = -1;
        private readonly C3Runtime.C3Process process;
        private readonly C3UiText text;

        public C3ResourceTransferDialog(C3Runtime.C3Process process, C3UiText text, IReadOnlyList<WorldParticipant> allies,
            IReadOnlyList<WorldParticipant> others, C3RosterView roster, Func<C3ResourceKind, int> stock,
            Func<C3ResourceTransferCommand, bool> submit)
        {
            this.process = process;
            this.text = text;
            this.stock = stock;
            this.submit = submit;
            name = "resource-transfer-dialog";
            AddToClassList("c3-resource-transfer-dialog");
            (Resources.Load<VisualTreeAsset>("C3ResourceTransferDialog")
                ?? throw new InvalidOperationException("C3ResourceTransferDialog.uxml is missing.")).CloneTree(this);
            Window = this.Q<C3Metal>("window");
            this.Q<C3SkinHeader>("header").SetTitleKey("menu.btn.traderesources", "Send resources");
            C3UiText.ApplyKey(this.Q<Label>("resource-label"), "ui.transfer.resource", "Resource", text);
            C3UiText.ApplyKey(this.Q<Label>("stock-label"), "ui.transfer.stock", "You have", text);
            C3UiText.ApplyKey(this.Q<Label>("amount-label"), "ui.transfer.amount", "Amount", text);
            max = this.Q<Label>("max");
            summary = this.Q<Label>("summary");

            C3ScrollView scroll = this.Q<C3ScrollView>("recipients-scroll");
            scroll.horizontalScrollerVisibility = ScrollerVisibility.Hidden;
            scroll.verticalScrollerVisibility = ScrollerVisibility.AlwaysVisible;
            void UpdateScroller() => scroll.verticalScroller.SetEnabled(
                scroll.contentContainer.layout.height > scroll.contentViewport.layout.height + 0.5f);
            scroll.contentContainer.RegisterCallback<GeometryChangedEvent>(_ => scroll.schedule.Execute(UpdateScroller));
            scroll.contentViewport.RegisterCallback<GeometryChangedEvent>(_ => scroll.schedule.Execute(UpdateScroller));
            scroll.VerticalRail.Add(new C3Rule { Orientation = C3RuleOrientation.Vertical });
            var sidebar = new C3Flex { Padding = new C3Insets(C3Space.Block, C3Space.Inset, C3Space.Inset), Gap = C3Space.Tight };
            var caption = new Label { name = "recipient-label" };
            caption.AddToClassList("transfer-caption");
            caption.style.marginLeft = (float)C3Space.Inset;
            C3UiText.ApplyKey(caption, "ui.transfer.recipient", "Recipient", text);
            sidebar.Add(caption);
            List = new C3SelectableList { name = "recipients", Gap = C3Space.Tight };
            AddGroup(allies, "ui.transfer.allies", "Allies", roster);
            AddGroup(others, "ui.transfer.others", "Other players", roster);
            List.SelectionChanged += index =>
            {
                recipient = index >= 0 ? recipientAt[index] : -1;
                Refresh();
            };
            sidebar.Add(List);
            scroll.Add(sidebar);

            VisualElement row = this.Q("resource-tiles");
            foreach (C3ResourceKind kind in ResourceOrder)
            {
                var tile = new VisualElement { name = "resource-" + kind };
                tile.AddToClassList("transfer-resource");
                var icon = new C3Image { Source = "hud-material://icons.res." + ((int)kind + 1) };
                icon.AddToClassList("transfer-resource-icon");
                tile.Add(icon);
                var resourceName = new Label(UnitControlTooltips.ResourceLabel(text, kind));
                resourceName.AddToClassList("transfer-resource-name");
                tile.Add(resourceName);
                var count = new Label { name = "stock" };
                count.AddToClassList("transfer-resource-stock");
                tile.Add(count);
                tile.RegisterCallback<ClickEvent>(_ => Select(kind));
                tiles.Add(kind, tile);
                row.Add(tile);
            }

            amountInput = this.Q<C3Input>("amount");
            amountInput.RegisterValueChangedCallback(evt =>
            {
                string digits = new(evt.newValue.Where(c => c is >= '0' and <= '9').ToArray());
                int typed = digits.Length == 0 ? 0 :
                    digits.Length > 9 ? int.MaxValue : int.Parse(digits, CultureInfo.InvariantCulture);
                SetAmount(typed, formatInput: false);
            });
            amountInput.RegisterCallback<FocusOutEvent>(_ => amountInput.SetValueWithoutNotify(Format(Amount)));
            slider = this.Q<C3Slider>("amount-slider");
            slider.RegisterValueChangedCallback(evt => SetAmount(Mathf.RoundToInt(evt.newValue), formatInput: true));

            Send = this.Q<C3Button>("send");
            Send.SetCaptionKey("ui.transfer.send", "Send");
            sent = this.Q<Label>("sent");
            C3UiText.ApplyKey(sent, "ui.transfer.sent", "Sent", text);
            Send.clicked += () =>
            {
                if (Amount <= 0 || recipient < 0 ||
                    !submit(new C3ResourceTransferCommand(recipients[recipient].SlotId, Resource, Amount))) return;
                ShowSent();
            };
            C3Button cancel = this.Q<C3Button>("cancel");
            cancel.SetCaptionKey("btn.cancel", "Cancel");
            cancel.clicked += () => Closed?.Invoke();
            this.Q<C3CloseButton>("close").clicked += () => Closed?.Invoke();
            RegisterCallback<PointerDownEvent>(evt =>
            {
                if (Window.worldBound.Contains(evt.position)) return;
                Closed?.Invoke();
                evt.StopPropagation();
            }, TrickleDown.TrickleDown);
            C3Layers.Register(this, () =>
            {
                Closed?.Invoke();
                return true;
            });

            C3UiScale.KeepFitted(this, FitWindow);
            // Balances replicate while the dialog is open.
            schedule.Execute(Refresh).Every(100);

            if (recipientAt.Count > 0) List.Select(recipientAt.IndexOf(0));
            Select(ResourceOrder.FirstOrDefault(kind => stock(kind) > 0));
        }

        public C3Metal Window { get; }
        public C3SelectableList List { get; }
        public C3Button Send { get; }
        public C3ResourceKind Resource { get; private set; }
        public int Amount { get; private set; }
        public event Action? Closed;
        public bool SentShown => sent.ClassListContains("transfer-sent-shown");

        public void SetAmount(int amount) => SetAmount(amount, formatInput: true);

        // The confirmation shows at once, then fades; another send restarts it.
        private void ShowSent()
        {
            fade?.Pause();
            sent.AddToClassList("transfer-sent-shown");
            fade = schedule.Execute(() => sent.RemoveFromClassList("transfer-sent-shown")).StartingIn(1500);
        }

        private void AddGroup(IReadOnlyList<WorldParticipant> players, string key, string fallback, C3RosterView roster)
        {
            if (players.Count == 0) return;
            var heading = new Label();
            C3UiText.ApplyKey(heading, key, fallback, text);
            heading.AddToClassList("c3-section-title");
            if (List.childCount > 0) heading.AddToClassList("transfer-group-later");
            List.AddHeading(heading);
            recipientAt.Add(-1);
            foreach (WorldParticipant player in players)
            {
                string playerName = text.PlayerName(roster, player.SlotId, player.DisplayName, process.Settings.Current);
                var row = new C3Flex
                {
                    name = "recipient-" + player.SlotId.Value, Direction = C3FlexDirection.Row,
                    Align = C3FlexAlign.Center, Gap = C3Space.Inset
                };
                row.AddToClassList("transfer-recipient");
                var flag = new C3Image
                {
                    Source = "hud-material://customgame.flag.2", Tint = C3Objects.C3PlayerColors.FlagOf(process, player.Color)
                };
                flag.AddToClassList("transfer-recipient-flag");
                row.Add(flag);
                row.Add(new Label(playerName));
                recipientAt.Add(recipients.Count);
                recipients.Add(player);
                recipientNames.Add(playerName);
                List.AddRow(row);
            }
        }

        private void Select(C3ResourceKind resource)
        {
            if (stock(resource) <= 0 && stock(Resource) > 0) return;
            Resource = resource;
            Refresh();
        }

        private void SetAmount(int amount, bool formatInput)
        {
            Amount = Math.Clamp(amount, 0, Math.Max(0, stock(Resource)));
            if (formatInput || Amount != amount) amountInput.SetValueWithoutNotify(Format(Amount));
            slider.SetValueWithoutNotify(Amount);
            UpdateSummary();
        }

        // Re-reads the balances; the dialog also does this on its own while shown.
        public void Refresh()
        {
            foreach ((C3ResourceKind kind, VisualElement tile) in tiles)
            {
                int held = stock(kind);
                tile.EnableInClassList("transfer-resource-selected", kind == Resource);
                tile.EnableInClassList("transfer-resource-empty", held <= 0 && kind != Resource);
                if (shownStock.TryGetValue(kind, out int shown) && shown == held) continue;
                shownStock[kind] = held;
                tile.Q<Label>("stock").text = Format(held);
            }
            int available = Math.Max(0, stock(Resource));
            max.text = text.Key("ui.transfer.max", "max %amount%").Replace("%amount%", Format(available));
            slider.highValue = available;
            slider.SetEnabled(available > 0);
            if (Amount > available) SetAmount(available, formatInput: true);
            else slider.SetValueWithoutNotify(Amount);
            UpdateSummary();
        }

        private void UpdateSummary()
        {
            Send.SetEnabled(Amount > 0 && recipient >= 0);
            if (recipient < 0)
            {
                summary.text = string.Empty;
                return;
            }
            const string Highlight = "<color=" + C3TextColors.Value + ">{0}</color>";
            summary.text = text.Key("ui.transfer.summary", "%name% receives %amount% %resource%  ·  you keep %rest%")
                .Replace("%name%", "<noparse>" + recipientNames[recipient] + "</noparse>")
                .Replace("%amount%", string.Format(Highlight, Format(Amount)))
                .Replace("%resource%", UnitControlTooltips.ResourceLabel(text, Resource).ToLowerInvariant())
                .Replace("%rest%", string.Format(Highlight, Format(Math.Max(0, stock(Resource)) - Amount)));
        }

        private void FitWindow()
        {
            if (contentRect.width > 0 && contentRect.height > 0)
                process.UiScale.FitDesign(Window, contentRect.size, DesignSize, new Rect(Vector2.zero, DesignSize));
        }

        private static string Format(int value) => value.ToString("#,0", Grouped);
    }
}
