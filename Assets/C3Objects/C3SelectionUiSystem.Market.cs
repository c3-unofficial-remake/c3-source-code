// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3UI.Localization;
using C3UI.Screens.UnitControl;
using C3World;
using Unity.Entities;
using C3Replication;

namespace C3Objects
{
    // The original's market panel and its events: sell and buy resources, the
    // amount steps, accept and clear. The choices persist across selections,
    // as the original's gint_gui_market_* globals do.
    public partial class C3SelectionUiSystem
    {
        private const int MarketColumns = 9;
        // The original draws food, wood, stone, iron, coal, gold, column-major.
        private static readonly C3ResourceKind[] MarketOrder =
        {
            C3ResourceKind.Food, C3ResourceKind.Wood, C3ResourceKind.Stone,
            C3ResourceKind.Iron, C3ResourceKind.Coal, C3ResourceKind.Gold
        };

        private C3ResourceKind marketSell;
        private C3ResourceKind marketBuy;
        private int marketAmount;
        private bool marketChanged;
        private bool marketShown;
        private C3MarketRates shownRates;
        private C3PlayerMarketView? followedMarket;

        public C3PlayerMarketView MarketView
        {
            get
            {
                int sold = TryGetLocalResourceState(out C3LocalPlayerResourceState stock)
                    ? Math.Min(marketAmount, Held(stock, marketSell)) : marketAmount;
                int quote = marketSell != marketBuy && TryMarketRates(out C3MarketRates rates)
                    ? rates.Quote(marketSell, marketBuy, sold) : 0;
                return new C3PlayerMarketView(marketSell, marketBuy, marketAmount, quote);
            }
        }

        public void FollowMarket(C3PlayerMarketView? view)
        {
            if (Nullable.Equals(followedMarket, view)) return;
            followedMarket = view;
            marketChanged = true;
        }

        // A rejoin resumes the choices this player last reported.
        public void RestoreMarket(C3PlayerMarketView view)
        {
            marketSell = view.Sell;
            marketBuy = view.Buy;
            marketAmount = view.Amount;
            marketChanged = true;
        }

        public void Market(string action, bool shift)
        {
            string[] parts = action.Split(':');
            switch (parts[0])
            {
                case "sell":
                    marketSell = Enum.Parse<C3ResourceKind>(parts[1]);
                    break;
                case "buy":
                    marketBuy = Enum.Parse<C3ResourceKind>(parts[1]);
                    break;
                case "amount":
                    long step = int.Parse(parts[1]) * (shift ? 100L : 1L);
                    marketAmount = (int)Math.Clamp(marketAmount + step, 0, int.MaxValue);
                    break;
                case "clear":
                    marketAmount = 0;
                    break;
                case "set":
                    marketAmount = int.Parse(parts[1]);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(action), action, null);
            }

            marketChanged = true;
        }

        public bool TryMarketTrade(WorldEntityId market, out C3MarketTradeCommand trade)
        {
            trade = new C3MarketTradeCommand(market, marketSell, marketBuy, marketAmount);
            return trade.IsValid;
        }

        // A shown quote follows the replicated rates and this client's
        // unsettled trades.
        private bool TryMarketRates(out C3MarketRates rates)
        {
            if (Predictions is C3CommandPredictionSystem predictions) return predictions.TryMarketRates(out rates);
            return SystemAPI.TryGetSingleton(out rates);
        }

        private bool MarketRatesChanged()
        {
            if (!TryMarketRates(out C3MarketRates rates) ||
                rates.Buy.Equals(shownRates.Buy) && rates.Sell.Equals(shownRates.Sell)) return false;
            shownRates = rates;
            return true;
        }

        private UnitControlCommandState[] MarketCommands(bool readOnly = false)
        {
            marketShown = true;
            C3PlayerMarketView view = followedMarket ?? (readOnly
                ? new C3PlayerMarketView(marketSell, marketBuy, 0, 0) : MarketView);
            var commands = new UnitControlCommandState[MarketColumns * 3];
            Array.Fill(commands, UnitControlCommandState.Empty);
            string sellHeader = Text.Key("control.market.offer", "Sell");
            string buyHeader = Text.Key("control.market.demand", "Buy");
            for (int index = 0; index < MarketOrder.Length; index++)
            {
                C3ResourceKind kind = MarketOrder[index];
                int row = index % 3;
                int column = index / 3;
                commands[row * MarketColumns + column] = ResourceCell("sell", sellHeader, kind, kind == view.Sell);
                commands[row * MarketColumns + column + 7] = ResourceCell("buy", buyHeader, kind, kind == view.Buy);
            }

            // The amount steps: +-10 and +-100 left of accept, +-1000 and
            // +-10000 right of it, minus before plus.
            for (int step = 0; step < 8; step++)
            {
                int value = (int)Math.Round(Math.Pow(10, step / 2 + 1)) * (1 - 2 * (step % 2));
                int column = (step < 4 ? 2 : 5) + (step % 2 == 0 ? 1 : 0);
                int row = step / 2 % 2 == 0 ? 0 : 2;
                string hint = Text.Key(value > 0 ? "control.btn.market.plusres" : "control.btn.market.minusres",
                        value > 0 ? "Add %amount%" : "Remove %amount%")
                    .Replace("%amount%", value.ToString());
                commands[row * MarketColumns + column] = new UnitControlCommandState(Process.Hotkeys,
                    "market:amount:" + value, hint, "hud-material://icons.market.num." + value, hint, enabled: true, command: new(UnitControlCommandKind.Market, "amount:" + value));
            }

            bool distinct = view.Sell != view.Buy;
            string accept = Text.Key("control.btn.market.accept", "Accept");
            string clear = Text.Key("control.btn.market.clear", "Clear");
            commands[4] = new UnitControlCommandState(Process.Hotkeys, "market:accept", accept, "hud-material://icons.market.accept",
                accept, enabled: distinct, iconOpacity: distinct ? 1f : 0.3f, command: new(UnitControlCommandKind.MarketAccept));
            commands[2 * MarketColumns + 4] = new UnitControlCommandState(Process.Hotkeys, "market:clear", clear,
                "hud-material://icons.market.clear", clear, enabled: true, command: new(UnitControlCommandKind.Market, "clear"));
            commands[MarketColumns + 2] = MarketText("sell", view.Amount.ToString());
            if (distinct)
            {
                if (TryMarketRates(out C3MarketRates rates)) shownRates = rates;
                commands[MarketColumns + 5] = MarketText("buy", view.Quote.ToString());
            }

            return commands;
        }

        private static int Held(C3LocalPlayerResourceState stock, C3ResourceKind kind) => kind switch
        {
            C3ResourceKind.Food => stock.Food,
            C3ResourceKind.Wood => stock.Wood,
            C3ResourceKind.Stone => stock.Stone,
            C3ResourceKind.Gold => stock.Gold,
            C3ResourceKind.Iron => stock.Iron,
            C3ResourceKind.Coal => stock.Coal,
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        private UnitControlCommandState ResourceCell(string side, string header, C3ResourceKind kind,
            bool selected)
        {
            string name = Text.ResourceLabel(kind);
            return new UnitControlCommandState(Process.Hotkeys, $"market:{side}:{kind}", $"{header}: {name}",
                Text.Looks.Resource(kind).Icon, name, enabled: true, selected: selected, command: new(UnitControlCommandKind.Market, $"{side}:{kind}"));
        }

        private static UnitControlCommandState MarketText(string side, string text) =>
            new(null, "market-text:" + side, null, null, null, enabled: false, count: text, interactive: false);
    }
}
