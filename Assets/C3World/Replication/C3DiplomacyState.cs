// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using Unity.Entities;

namespace C3World
{
    // Every player's enemy mask as a Diplomacy packet carries them; generated
    // codec (C3WireTypes).
    internal partial struct C3DiplomacyState
    {
        public ulong Tick;
        [C3WireRows(64)] public C3DiplomacyRow[] Masks;

        public static C3DiplomacyState Of(in DynamicBuffer<C3DiplomacyMask> masks, ulong tick)
        {
            C3DiplomacyState state = new() { Tick = tick, Masks = new C3DiplomacyRow[masks.Length] };
            for (int index = 0; index < masks.Length; index++)
                state.Masks[index] = new C3DiplomacyRow
                {
                    PlayerSlot = masks[index].PlayerSlot, EnemyMask = masks[index].EnemyMask
                };
            return state;
        }

        // Replaces the replica's masks with the packet's.
        public readonly void ApplyTo(DynamicBuffer<C3DiplomacyMask> masks)
        {
            masks.Clear();
            foreach (C3DiplomacyRow row in Masks)
            {
                if (row.PlayerSlot is < 1 or > 64) throw new C3WireFormatException("Invalid diplomacy slot.");
                masks.Add(new C3DiplomacyMask { PlayerSlot = row.PlayerSlot, EnemyMask = row.EnemyMask });
            }
        }
    }

    internal struct C3DiplomacyRow
    {
        public uint PlayerSlot;
        public ulong EnemyMask;
    }
}
