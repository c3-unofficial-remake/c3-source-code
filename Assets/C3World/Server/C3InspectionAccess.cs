// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Gameplay;
using Unity.Entities;
using Unity.Mathematics;

namespace C3World
{
    // One policy for owner economy, queues, resources and kill counts.
    // Build before emitting packets, which may invalidate the diplomacy buffer.
    internal sealed class C3InspectionAccess
    {
        private readonly ulong[] enemies = new ulong[65];
        private readonly ulong[] grants = new ulong[32];
        private ulong playingSlots;
        private bool outKeepsSight;

        // outKeepsSight: a player out of the match keeps its own sight
        // rather than watching everything, as in a mission played alone.
        public void Refresh(DynamicBuffer<C3DiplomacyMask> diplomacy,
            IReadOnlyList<C3PlayerResultEntry> results, bool outKeepsSight = false)
        {
            this.outKeepsSight = outKeepsSight;
            playingSlots = 0;
            for (int index = 0; index < results.Count; index++)
            {
                C3PlayerResultEntry result = results[index];
                if (result.Result == C3PlayerResult.Playing)
                    playingSlots |= 1UL << (int)(result.Slot.Value - 1);
            }
            System.Array.Fill(enemies, ulong.MaxValue);
            if (diplomacy.IsCreated)
                foreach (var row in diplomacy)
                    if (row.PlayerSlot is >= 1 and <= 64) enemies[row.PlayerSlot] = row.EnemyMask;
            for (int own = 1; own <= grants.Length; own++)
            {
                ulong ownBit = 1UL << (own - 1);
                ulong slots = ownBit;
                for (int other = 1; other <= 64; other++)
                    if ((enemies[own] & (1UL << (other - 1))) == 0 && (enemies[other] & ownBit) == 0)
                        slots |= 1UL << (other - 1);
                grants[own - 1] = slots;
            }
        }

        public uint ViewControls(C3ConnectionPlayer player)
        {
            if (!player.Controls.IsEmpty) return player.Controls.Mask;
            uint finished = player.FinishedControls.Mask;
            return finished != 0 && (outKeepsSight || (Slots(finished) & playingSlots) != 0) ? finished : 0;
        }

        public ulong Slots(uint controls)
        {
            if (controls == 0) return ulong.MaxValue;
            ulong slots = 0;
            for (; controls != 0; controls &= controls - 1) slots |= grants[math.tzcnt(controls)];
            return slots;
        }

        public bool CanInspect(uint owner, uint controls) => owner is >= 1 and <= 64 &&
            (Slots(controls) & (1UL << (int)(owner - 1))) != 0;
    }
}
