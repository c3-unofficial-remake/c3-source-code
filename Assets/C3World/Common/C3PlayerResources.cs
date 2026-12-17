// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using Unity.Entities;

namespace C3World
{
    public struct C3PlayerResourceLedger : IComponentData
    {
        public uint PlayerSlot;
        public uint Revision;
        public int Food;
        public int Wood;
        public int Stone;
        public int Gold;
        public int Iron;
        public int Coal;

        public void Credit(C3ResourceKind kind, int amount)
        {
            if (amount < 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(amount),
                    "A resource credit cannot be negative.");
            }

            if (amount == 0)
            {
                return;
            }

            if (Revision == uint.MaxValue)
            {
                throw new InvalidOperationException(
                    "The player resource revision space is exhausted.");
            }

            switch (kind)
            {
                case C3ResourceKind.Food:
                    Food = checked(Food + amount);
                    break;
                case C3ResourceKind.Wood:
                    Wood = checked(Wood + amount);
                    break;
                case C3ResourceKind.Stone:
                    Stone = checked(Stone + amount);
                    break;
                case C3ResourceKind.Gold:
                    Gold = checked(Gold + amount);
                    break;
                case C3ResourceKind.Iron:
                    Iron = checked(Iron + amount);
                    break;
                case C3ResourceKind.Coal:
                    Coal = checked(Coal + amount);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(kind));
            }

            Revision++;
        }

        public bool CanAfford(IReadOnlyList<C3ResourceCost> costs)
        {
            foreach (C3ResourceCost cost in costs)
            {
                if (Available(cost.Kind) < cost.Amount)
                {
                    return false;
                }
            }

            return true;
        }

        public void Debit(IReadOnlyList<C3ResourceCost> costs)
        {
            if (!CanAfford(costs))
            {
                throw new InvalidOperationException("The resource ledger cannot afford the cost.");
            }

            foreach (C3ResourceCost cost in costs)
            {
                switch (cost.Kind)
                {
                    case C3ResourceKind.Food: Food -= cost.Amount; break;
                    case C3ResourceKind.Wood: Wood -= cost.Amount; break;
                    case C3ResourceKind.Stone: Stone -= cost.Amount; break;
                    case C3ResourceKind.Gold: Gold -= cost.Amount; break;
                    case C3ResourceKind.Iron: Iron -= cost.Amount; break;
                    case C3ResourceKind.Coal: Coal -= cost.Amount; break;
                    default: throw new ArgumentOutOfRangeException(nameof(costs));
                }
            }

            if (costs.Count > 0)
            {
                Revision++;
            }
        }

        public void DebitUpTo(C3ResourceKind kind, int amount)
        {
            int debit = Math.Min(Available(kind), amount);
            if (debit == 0) return;
            switch (kind)
            {
                case C3ResourceKind.Food: Food -= debit; break;
                case C3ResourceKind.Wood: Wood -= debit; break;
                case C3ResourceKind.Stone: Stone -= debit; break;
                case C3ResourceKind.Gold: Gold -= debit; break;
                case C3ResourceKind.Iron: Iron -= debit; break;
                case C3ResourceKind.Coal: Coal -= debit; break;
                default: throw new ArgumentOutOfRangeException(nameof(kind));
            }
            Revision = checked(Revision + 1);
        }

        // Production charges one fixed price per item. Work depends on the
        // resource kinds, even for a free product or a very large batch.
        internal int DebitBatch(IReadOnlyList<C3ResourceCost> price, int requested)
        {
            int accepted = requested;
            foreach (C3ResourceCost cost in price)
                if (cost.Amount > 0) accepted = Math.Min(accepted, Available(cost.Kind) / cost.Amount);
            foreach (C3ResourceCost cost in price)
            {
                int debit = cost.Amount * accepted;
                switch (cost.Kind)
                {
                    case C3ResourceKind.Food: Food -= debit; break;
                    case C3ResourceKind.Wood: Wood -= debit; break;
                    case C3ResourceKind.Stone: Stone -= debit; break;
                    case C3ResourceKind.Gold: Gold -= debit; break;
                    case C3ResourceKind.Iron: Iron -= debit; break;
                    case C3ResourceKind.Coal: Coal -= debit; break;
                    default: throw new ArgumentOutOfRangeException(nameof(price));
                }
            }
            if (price.Count > 0) Revision += (uint)accepted;
            return accepted;
        }

        public int Available(C3ResourceKind kind) => kind switch
        {
            C3ResourceKind.Food => Food,
            C3ResourceKind.Wood => Wood,
            C3ResourceKind.Stone => Stone,
            C3ResourceKind.Gold => Gold,
            C3ResourceKind.Iron => Iron,
            C3ResourceKind.Coal => Coal,
            _ => 0
        };
    }

    // Explicit owner-to-collector handoff. Revision remains in the wire
    // payload, but it is not used as implicit change detection.
    public struct C3ResourceReplication : IComponentData,
        IEnableableComponent
    {
    }

    public struct C3ResourceDeliveryRequest : IBufferElementData
    {
        public C3ResourceStatistic Source;
        public C3ResourceKind Kind;
        public int Amount;
    }

    public struct C3WeaponDebitRequest : IBufferElementData
    {
        public Entity Source;
        public byte WeaponSlot;
    }

    public struct C3LocalPlayerResourceState : IComponentData
    {
        public uint PlayerSlot;
        public ulong ServerTick;
        public uint Revision;
        public int Food;
        public int Wood;
        public int Stone;
        public int Gold;
        public int Iron;
        public int Coal;

        public readonly C3PlayerResourceLedger Ledger => new()
        {
            PlayerSlot = PlayerSlot, Revision = Revision, Food = Food, Wood = Wood,
            Stone = Stone, Gold = Gold, Iron = Iron, Coal = Coal
        };
    }
}
