// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace C3World
{
    // Immutable post-initializer gEconomy costs, separate from the live table.
    public sealed class C3MarketDefinition
    {
        public C3MarketDefinition(double[] buyMinimum, double[] buyDefault, double[] buyMaximum,
            double[] sellMinimum, double[] sellDefault, double[] sellMaximum, double tradeWeight,
            double recoveryPerSecond)
        {
            if (!double.IsFinite(tradeWeight) || tradeWeight <= 0) throw new ArgumentException("Invalid market weight.");
            if (!double.IsFinite(recoveryPerSecond) || recoveryPerSecond <= 0)
                throw new ArgumentException("Invalid market recovery.");
            TradeWeight = tradeWeight;
            RecoveryPerSecond = recoveryPerSecond;
            BuyMinimum = Copy(buyMinimum);
            BuyDefault = Copy(buyDefault);
            BuyMaximum = Copy(buyMaximum);
            SellMinimum = Copy(sellMinimum);
            SellDefault = Copy(sellDefault);
            SellMaximum = Copy(sellMaximum);
            for (int kind = 0; kind < C3MarketRates.ResourceCount; kind++)
            {
                if (BuyMinimum[kind] <= 0 || SellMinimum[kind] <= 0 ||
                    BuyDefault[kind] < BuyMinimum[kind] || BuyDefault[kind] > BuyMaximum[kind] ||
                    SellDefault[kind] < SellMinimum[kind] || SellDefault[kind] > SellMaximum[kind])
                    throw new ArgumentException("Invalid market cost bounds.");
            }
        }

        public IReadOnlyList<double> BuyMinimum { get; }
        public IReadOnlyList<double> BuyDefault { get; }
        public IReadOnlyList<double> BuyMaximum { get; }
        public IReadOnlyList<double> SellMinimum { get; }
        public IReadOnlyList<double> SellDefault { get; }
        public IReadOnlyList<double> SellMaximum { get; }
        public double TradeWeight { get; }
        // The share of their gap to the default costs relax by a second.
        public double RecoveryPerSecond { get; }

        private static ReadOnlyCollection<double> Copy(double[] values)
        {
            if (values.Length != C3MarketRates.ResourceCount || Array.Exists(values, value => !double.IsFinite(value)))
                throw new ArgumentException("Invalid market cost vector.");
            return Array.AsReadOnly((double[])values.Clone());
        }
    }
}
