// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3World;

namespace C3World
{
    public enum C3ResourceKind : byte
    {
        Food, Wood, Stone, Gold, Iron, Coal
    }
}

namespace C3Gameplay
{
    public readonly struct C3ResourceCost
    {
        public C3ResourceCost(C3ResourceKind kind, int amount)
        {
            if (kind > C3ResourceKind.Coal || amount < 0)
                throw new ArgumentOutOfRangeException(nameof(amount));
            Kind = kind;
            Amount = amount;
        }

        public C3ResourceKind Kind { get; }
        public int Amount { get; }
    }
}
