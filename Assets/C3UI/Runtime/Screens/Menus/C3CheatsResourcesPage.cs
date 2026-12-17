// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using C3UI.Controls;
using C3UI.Localization;
using C3World;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    // The cheats' resources: a row per player, as Send Resources lists them,
    // with its own balloon and its stock of each resource. A typed amount
    // applies on Enter or when its box loses focus. The editor splits it:
    // Players settings (bots, balloons, research) and Resources (stocks).
    public sealed class C3CheatsResourcesPage : C3Table
    {
        private readonly Dictionary<PlayerSlotId, C3Checkbox> balloons = new();
        private readonly Dictionary<(PlayerSlotId Side, C3ResourceKind Kind), C3Input> stocks = new();
        private (PlayerSlotId, C3ResourceKind)? editing;

        // balloonIcon: the balloon research's, over the own-balloon column;
        // null leaves the column out. With bots, the editor's Players
        // settings: each side's bot type in its Play, as Custom Room offers
        // them (chosen: a side's pick), and no stocks; with startingSets,
        // each side's Starting set too.
        internal C3CheatsResourcesPage(C3Runtime.C3Process process, IReadOnlyList<WorldParticipant> participants, string? balloonIcon,
            IReadOnlyList<C3BotType>? bots = null, Func<PlayerSlotId, string>? chosen = null,
            Func<PlayerSlotId, C3StartingSetMode>? startingSets = null)
        {
            name = "cheats-players";
            Selectable = false;
            ControlRows = true;
            Scroll.verticalScrollerVisibility = ScrollerVisibility.Auto;
            // One skin under every column, no rules between them; each control
            // column is its control and the cell's insets.
            var columns = new List<C3TableColumn> { new(() => new C3LocalizedLabel("ui.cheats.player", "Player"), 0) };
            void Column(Func<VisualElement> heading, float width) =>
                columns.Add(new C3TableColumn(heading, width + 2 * (float)C3Space.Inset) { Stretch = false, Divider = false, JoinsSkin = true });
            if (bots != null) Column(() => new C3LocalizedLabel("ui.cheats.bot", "Bot"), BotWidth);
            if (startingSets != null) Column(() => new C3LocalizedLabel("ui.editor.starting_set", "Starting set"), BotWidth);
            if (balloonIcon != null) Column(() => Icon(balloonIcon, "c3-cheats-balloon"), IconWidth);
            if (bots == null)
                foreach (C3ResourceKind kind in C3ResourceTransferDialog.ResourceOrder)
                    Column(() => Icon("hud-material://icons.res." + ((int)kind + 1), "c3-cheats-stock"), StockWidth);
            if (bots != null) Column(() => new VisualElement(), ResearchWidth);
            SetColumns(columns.ToArray());
            foreach (WorldParticipant participant in participants)
            {
                var row = new List<VisualElement> { Player(process, participant) };
                if (bots != null) row.Add(Bot(participant.SlotId, bots, chosen!(participant.SlotId)));
                if (startingSets != null) row.Add(StartingSet(participant.SlotId, startingSets(participant.SlotId)));
                if (balloonIcon != null)
                {
                    var balloon = new C3Checkbox { name = "balloon-" + participant.SlotId.Value };
                    balloon.AddToClassList("c3-cheats-balloon");
                    balloon.SetEnabled(false);
                    balloon.RegisterValueChangedCallback(evt => Changed?.Invoke(new C3WorldEdit
                        { BalloonPlayer = participant.SlotId, Balloon = evt.newValue }));
                    balloons.Add(participant.SlotId, balloon);
                    row.Add(balloon);
                }
                if (bots == null)
                    foreach (C3ResourceKind kind in C3ResourceTransferDialog.ResourceOrder)
                        row.Add(Stock(participant.SlotId, kind));
                // The editor's: the side's research at the start (C3ResearchPage).
                if (bots != null)
                {
                    var research = new C3Button { name = "research-" + participant.SlotId.Value, Size = C3ButtonSize.Mini,
                        style = { flexShrink = 0 } };
                    research.SetCaptionKey("ui.editor.research", "Research");
                    PlayerSlotId side = participant.SlotId;
                    research.clicked += () => ResearchRequested?.Invoke(side);
                    row.Add(research);
                }
                VisualElement cells = Row(row.ToArray());
                cells.style.height = RowHeight;
                Rows.Add(cells);
            }
            style.height = HeightFor(Math.Min(participants.Count, 10));
        }

        // btn.mini's native width (C3ControlSkins.uss); the others C3Cheats.uss's.
        private const float ResearchWidth = 151;
        private const float BotWidth = 150;
        private const float IconWidth = 28;
        private const float StockWidth = 84;

        public IReadOnlyDictionary<PlayerSlotId, C3Checkbox> Balloons => balloons;
        public IReadOnlyDictionary<(PlayerSlotId Side, C3ResourceKind Kind), C3Input> Stocks => stocks;
        public event Action<C3WorldEdit>? Changed;
        public event Action<PlayerSlotId, string>? BotChosen;
        public event Action<PlayerSlotId, C3StartingSetMode>? StartingSetChosen;
        public event Action<PlayerSlotId>? ResearchRequested;

        // The server's answer: each player's balloon and stock. The box
        // being typed in keeps what is typed.
        public void ShowState(C3FogState fog, IReadOnlyList<C3PlayerResourceLedger> ledgers)
        {
            foreach ((PlayerSlotId side, C3Checkbox balloon) in balloons)
            {
                balloon.SetEnabled(true);
                balloon.SetValueWithoutNotify(fog.Balloons.Contains(side));
            }
            foreach (C3PlayerResourceLedger ledger in ledgers)
                foreach (C3ResourceKind kind in C3ResourceTransferDialog.ResourceOrder)
                    if (stocks.TryGetValue((new PlayerSlotId(ledger.PlayerSlot), kind), out C3Input amount) &&
                        editing != (new PlayerSlotId(ledger.PlayerSlot), kind))
                        amount.SetValueWithoutNotify(ledger.Available(kind).ToString(CultureInfo.InvariantCulture));
        }

        // An icon centred over its column.
        private static VisualElement Icon(string source, string column)
        {
            var cell = new VisualElement();
            cell.AddToClassList(column);
            var icon = new C3Image { Source = source };
            icon.AddToClassList("c3-cheats-icon");
            cell.Add(icon);
            return cell;
        }

        // The flag and name, as Send Resources lists a recipient.
        private static VisualElement Player(C3Runtime.C3Process process, WorldParticipant participant)
        {
            var row = new C3Flex { Direction = C3FlexDirection.Row, Align = C3FlexAlign.Center, Gap = C3Space.Inset };
            row.AddToClassList("c3-cheats-name");
            var flag = new C3Image { Source = "hud-material://customgame.flag.2", Tint = C3Objects.C3PlayerColors.FlagOf(process, participant.Color) };
            flag.AddToClassList("transfer-recipient-flag");
            row.Add(flag);
            var name = new Label(participant.DisplayName);
            name.AddToClassList("c3-field-label");
            row.Add(name);
            return row;
        }

        private C3Select Bot(PlayerSlotId side, IReadOnlyList<C3BotType> bots, string chosen)
        {
            List<string> choices = new();
            foreach (C3BotType bot in bots) choices.Add(bot.Id);
            var select = new C3Select(string.Empty, choices, Math.Max(0, choices.IndexOf(chosen)))
                { name = "bot-" + side.Value, ChoiceLabels = C3UiText.BotLabels(bots) };
            select.AddToClassList("c3-cheats-bot");
            select.RegisterValueChangedCallback(evt => BotChosen?.Invoke(side, evt.newValue));
            return select;
        }

        // A side's Starting set as the map holds it, after a pick the map
        // may have refused.
        public void ShowStartingSet(PlayerSlotId side, C3StartingSetMode mode) =>
            this.Q<C3Select>("starting-set-" + side.Value)?.SetValueWithoutNotify(mode.ToString());

        private C3Select StartingSet(PlayerSlotId side, C3StartingSetMode chosen)
        {
            var labels = new Dictionary<string, (string? Key, string Text)>
            {
                [nameof(C3StartingSetMode.Auto)] = ("ui.editor.starting_set.auto", "Auto"),
                [nameof(C3StartingSetMode.Always)] = ("ui.editor.starting_set.always", "Always add"),
                [nameof(C3StartingSetMode.Never)] = ("ui.editor.starting_set.never", "Never add")
            };
            var choices = new List<string>(labels.Keys);
            var select = new C3Select(string.Empty, choices, choices.IndexOf(chosen.ToString()))
                { name = "starting-set-" + side.Value, ChoiceLabels = labels };
            select.AddToClassList("c3-cheats-bot");
            select.RegisterValueChangedCallback(evt =>
                StartingSetChosen?.Invoke(side, Enum.Parse<C3StartingSetMode>(evt.newValue)));
            return select;
        }

        private C3Input Stock(PlayerSlotId side, C3ResourceKind kind)
        {
            var amount = new C3Input { name = "stock-" + side.Value + "-" + kind };
            amount.AddToClassList("c3-cheats-stock");
            // A delayed field changes on Enter or when it loses focus.
            amount.Q<TextField>().isDelayed = true;
            amount.RegisterCallback<FocusInEvent>(_ => editing = (side, kind));
            amount.RegisterCallback<FocusOutEvent>(_ => editing = null);
            amount.RegisterValueChangedCallback(evt =>
            {
                string digits = new(evt.newValue.Where(c => c is >= '0' and <= '9').ToArray());
                if (digits.Length == 0) return;
                int value = digits.Length > 10
                    ? C3WorldEdit.MaximumResourceAmount
                    : (int)Math.Min(long.Parse(digits, CultureInfo.InvariantCulture), C3WorldEdit.MaximumResourceAmount);
                Changed?.Invoke(new C3WorldEdit { ResourcePlayer = side, ResourceKind = kind, ResourceAmount = value });
            });
            stocks.Add((side, kind), amount);
            return amount;
        }
    }
}
