// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;

namespace C3World
{
    // The country slots a player may command: a mask of slots 1 to 32, so a
    // command's membership test is one AND. Empty for a spectator.
    public readonly struct C3ControlSet : IEquatable<C3ControlSet>
    {
        public const uint MaximumSlot = 32;

        private C3ControlSet(uint mask)
        {
            Mask = mask;
        }

        public uint Mask { get; }
        public bool IsEmpty => Mask == 0;

        // The lowest slot of the set: the HUD's resource bar and colours.
        // Invalid for an empty set.
        public PlayerSlotId Primary => IsEmpty
            ? default
            : new PlayerSlotId((uint)TrailingZeroCount(Mask) + 1);

        public IEnumerable<PlayerSlotId> Slots
        {
            get
            {
                for (uint slot = 1; slot <= MaximumSlot; slot++)
                {
                    if (Contains(slot))
                    {
                        yield return new PlayerSlotId(slot);
                    }
                }
            }
        }

        public static C3ControlSet FromMask(uint mask) => new(mask);

        public static C3ControlSet Of(params PlayerSlotId[] slots)
        {
            uint mask = 0;
            foreach (PlayerSlotId slot in slots)
            {
                mask |= Bit(slot.Value);
            }

            return new C3ControlSet(mask);
        }

        public bool Contains(PlayerSlotId slot) => Contains(slot.Value);

        public bool Contains(uint slot) => slot is >= 1 and <= MaximumSlot && (Mask & (1u << (int)(slot - 1))) != 0;

        public C3ControlSet With(PlayerSlotId slot) => new(Mask | Bit(slot.Value));

        public bool Equals(C3ControlSet other) => Mask == other.Mask;
        public override bool Equals(object? obj) => obj is C3ControlSet other && Equals(other);
        public override int GetHashCode() => (int)Mask;
        public override string ToString() => "{" + string.Join(",", Slots) + "}";
        public static bool operator ==(C3ControlSet left, C3ControlSet right) => left.Equals(right);
        public static bool operator !=(C3ControlSet left, C3ControlSet right) => !left.Equals(right);

        public static uint Bit(uint slot)
        {
            if (slot is < 1 or > MaximumSlot)
            {
                throw new ArgumentOutOfRangeException(nameof(slot), slot,
                    $"A control set holds slots 1 to {MaximumSlot}.");
            }

            return 1u << (int)(slot - 1);
        }

        private static int TrailingZeroCount(uint value)
        {
            int count = 0;
            while ((value & 1) == 0)
            {
                value >>= 1;
                count++;
            }

            return count;
        }
    }
}
