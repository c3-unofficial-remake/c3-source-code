// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Collections;
using Unity.Entities;

namespace C3World
{
    // The original's economy: one exchange table shared by every player,
    // indexed by C3ResourceKind. A trade sells one resource for another at
    // the sell resource's sell cost over the buy resource's buy cost; the
    // spread is the only fee. The authority's C3MarketSystem owns the
    // singleton; a replica holds the last replicated copy.
    public struct C3MarketRates : IComponentData
    {
        public const int ResourceCount = 6;
        // Below this gap a cost snaps to its default: the relaxation alone
        // never reaches it, and the table would change every tick forever.
        private const double RecoveredGap = 1e-3;
        public FixedList64Bytes<double> Buy;
        public FixedList64Bytes<double> Sell;

        public static C3MarketRates Create(C3MarketDefinition definition)
        {
            C3MarketRates rates = default;
            for (int kind = 0; kind < ResourceCount; kind++)
            {
                rates.Buy.Add(definition.BuyDefault[kind]);
                rates.Sell.Add(definition.SellDefault[kind]);
            }
            return rates;
        }

        // The original's buy amount.
        public readonly int Quote(C3ResourceKind sell, C3ResourceKind buy, int amount) =>
            (int)Math.Min(int.MaxValue, Math.Floor(amount * Sell[(int)sell] / Buy[(int)buy]));

        // As in the original, the bought resource drifts toward its maximum
        // costs and the sold one toward its minimum, weighted by the amounts.
        public void Trade(C3ResourceKind sell, C3ResourceKind buy, int sold, int bought, C3MarketDefinition definition)
        {
            int b = (int)buy;
            double weight = bought * definition.TradeWeight;
            Buy[b] = (Buy[b] + definition.BuyMaximum[b] * weight) / (1 + weight);
            Sell[b] = (Sell[b] + definition.SellMaximum[b] * weight) / (1 + weight);
            int s = (int)sell;
            weight = sold * definition.TradeWeight;
            Sell[s] = (Sell[s] + definition.SellMinimum[s] * weight) / (1 + weight);
            Buy[s] = (Buy[s] + definition.BuyMinimum[s] * weight) / (1 + weight);
        }

        // The original's recovery, without its world-income speed-up (see
        // C3MarketSystem).
        public void Recover(double seconds, C3MarketDefinition definition)
        {
            double step = seconds * definition.RecoveryPerSecond;
            for (int kind = 0; kind < ResourceCount; kind++)
            {
                Buy[kind] = Relax(Buy[kind], definition.BuyDefault[kind], definition.BuyMinimum[kind], definition.BuyMaximum[kind], step);
                Sell[kind] = Relax(Sell[kind], definition.SellDefault[kind], definition.SellMinimum[kind], definition.SellMaximum[kind], step);
            }
        }

        private static double Relax(double cost, double target, double minimum, double maximum, double step)
        {
            if (cost == target) return cost;
            double relaxed = Math.Clamp(cost + (target - cost) * step, minimum, maximum);
            return Math.Abs(target - relaxed) < RecoveredGap ? target : relaxed;
        }
    }

    // The owner marks a changed table; the replicator sends it at most once
    // per second, at once after a trade, and clears both.
    public struct C3MarketReplication : IComponentData, IEnableableComponent
    {
        public bool Traded;
    }

    // A replica's copy of the table is the authority's as of this tick.
    public struct C3MarketReplicaState : IComponentData
    {
        public ulong ServerTick;
    }

    public readonly struct C3MarketTradeCommand
    {
        public C3MarketTradeCommand(WorldEntityId market, C3ResourceKind sell, C3ResourceKind buy, int amount)
        {
            Market = market;
            Sell = sell;
            Buy = buy;
            Amount = amount;
        }

        public WorldEntityId Market { get; }
        public C3ResourceKind Sell { get; }
        public C3ResourceKind Buy { get; }
        public int Amount { get; }

        public bool IsValid => Market.IsValid && Sell <= C3ResourceKind.Coal && Buy <= C3ResourceKind.Coal &&
            Sell != Buy && Amount > 0;
    }

    internal static class C3MarketCodec
    {
        public static void Marshal(C3MarketTradeCommand command, ref C3WireWriter writer)
        {
            writer.WriteVarUInt64(command.Market.Value);
            writer.WriteByte((byte)command.Sell);
            writer.WriteByte((byte)command.Buy);
            writer.WriteVarUInt32(checked((uint)command.Amount));
        }

        public static C3MarketTradeCommand UnmarshalTrade(ref C3WireReader reader)
        {
            ulong market = reader.ReadVarUInt64();
            byte sell = reader.ReadByte();
            byte buy = reader.ReadByte();
            uint amount = reader.ReadVarUInt32();
            reader.EnsureComplete();
            C3MarketTradeCommand command = new(new WorldEntityId(market), (C3ResourceKind)sell,
                (C3ResourceKind)buy, amount > int.MaxValue ? 0 : (int)amount);
            if (!command.IsValid) throw new C3WireFormatException("Invalid market trade command.");
            return command;
        }
    }
}
