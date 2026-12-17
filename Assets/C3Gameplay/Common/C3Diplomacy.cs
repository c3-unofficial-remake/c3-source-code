// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Collections;
using Unity.Entities;

namespace C3Gameplay
{
    public struct C3DiplomacyMask : IBufferElementData
    {
        public uint PlayerSlot;
        public ulong EnemyMask;
    }

    // The owner marks changed masks; the replicator sends them to every peer
    // and clears the mark.
    public struct C3DiplomacyReplication : IComponentData, IEnableableComponent
    {
    }

    // An entity a mission made unplayable: no player selects, orders or
    // targets it until the mission makes it playable again.
    public struct C3MissionUnplayable : IComponentData
    {
    }

    // A value copy survives projectile/command structural changes during an update.
    // The 64 player rows fit inline, with no allocation when refreshing the snapshot.
    public readonly struct C3DiplomacySnapshot
    {
        private readonly FixedList4096Bytes<C3DiplomacyMask> masks;

        public C3DiplomacySnapshot(in DynamicBuffer<C3DiplomacyMask> source)
        {
            masks = default;
            foreach (C3DiplomacyMask mask in source) masks.Add(mask);
        }

        public bool IsHostile(uint sourceSlot, uint targetSlot)
        {
            if (sourceSlot == targetSlot) return false;
            for (int index = 0; index < masks.Length; index++)
            {
                C3DiplomacyMask mask = masks[index];
                if (mask.PlayerSlot == sourceSlot)
                    return targetSlot is >= 1 and <= 64 &&
                        (mask.EnemyMask & (1UL << (int)(targetSlot - 1))) != 0;
            }
            return true;
        }
    }

    public static class C3Diplomacy
    {
        public static bool IsHostile(EntityManager entities, uint sourceSlot, uint targetSlot)
        {
            if (sourceSlot == targetSlot) return false;
            using EntityQuery query = entities.CreateEntityQuery(
                ComponentType.ReadOnly<C3DiplomacyMask>());
            if (query.IsEmpty) return true;
            DynamicBuffer<C3DiplomacyMask> masks = entities.GetBuffer<C3DiplomacyMask>(
                query.GetSingletonEntity(), true);
            return IsHostile(new C3DiplomacySnapshot(masks), sourceSlot, targetSlot);
        }

        public static bool IsHostile(in C3DiplomacySnapshot snapshot, uint sourceSlot, uint targetSlot) =>
            snapshot.IsHostile(sourceSlot, targetSlot);

        // The masks need not be mutual, and each action reads one side: an
        // attack the attacker's, a capture the target owner's. The authority and the cursor share these so
        // the cursor shows what the click does.
        public static bool MayAttack(in C3DiplomacySnapshot snapshot, uint attackerSlot, uint targetSlot) =>
            snapshot.IsHostile(attackerSlot, targetSlot);

        public static bool MayAttack(EntityManager entities, uint attackerSlot, uint targetSlot) =>
            IsHostile(entities, attackerSlot, targetSlot);

        public static bool MayCapture(in C3DiplomacySnapshot snapshot, uint captorSlot, uint targetSlot) =>
            snapshot.IsHostile(targetSlot, captorSlot);

        public static bool MayCapture(EntityManager entities, uint captorSlot, uint targetSlot) =>
            IsHostile(entities, targetSlot, captorSlot);

        // Slots are one-based. A row describes only this player's relation;
        // changing it never changes the other player's mask.
        public static void SetEnemyMask(EntityManager entities, uint playerSlot, ulong enemyMask)
        {
            if (playerSlot is < 1 or > 64)
                throw new ArgumentOutOfRangeException(nameof(playerSlot));
            using EntityQuery query = entities.CreateEntityQuery(
                ComponentType.ReadOnly<C3DiplomacyMask>());
            Entity entity = query.GetSingletonEntity();
            if (entities.HasComponent<C3DiplomacyReplication>(entity))
                entities.SetComponentEnabled<C3DiplomacyReplication>(entity, true);
            DynamicBuffer<C3DiplomacyMask> masks = entities.GetBuffer<C3DiplomacyMask>(entity);
            var next = new C3DiplomacyMask { PlayerSlot = playerSlot, EnemyMask = enemyMask };
            for (int index = 0; index < masks.Length; index++)
            {
                if (masks[index].PlayerSlot != playerSlot) continue;
                masks[index] = next;
                return;
            }
            masks.Add(next);
        }

    }
}
