// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Navigation;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;

namespace C3Gameplay
{
    // Min-heap of decision due ticks. Native storage so the decision job can
    // reschedule its own work without a managed pass per processed unit.
    internal struct C3CombatDueQueue : System.IDisposable
    {
        private NativeList<C3CombatDueEntry> entries;

        public C3CombatDueQueue(Allocator allocator)
        {
            entries = new NativeList<C3CombatDueEntry>(1024, allocator);
        }

        public void Dispose() => entries.Dispose();

        // The heap as it is, for a world snapshot.
        public NativeList<C3CombatDueEntry> Entries => entries;

        public void Enqueue(Entity entity, ulong tick)
        {
            entries.Add(default);
            int index = entries.Length - 1;
            while (index > 0)
            {
                int parent = (index - 1) / 2;
                if (entries[parent].Tick <= tick)
                {
                    break;
                }

                entries[index] = entries[parent];
                index = parent;
            }

            entries[index] = new C3CombatDueEntry { Entity = entity, Tick = tick };
        }

        public bool TryDequeueDue(
            ulong currentTick,
            out Entity entity,
            out ulong dueTick)
        {
            if (entries.Length == 0 || entries[0].Tick > currentTick)
            {
                entity = default;
                dueTick = default;
                return false;
            }

            C3CombatDueEntry next = entries[0];
            C3CombatDueEntry last = entries[entries.Length - 1];
            entries.RemoveAt(entries.Length - 1);
            if (entries.Length > 0)
            {
                int index = 0;
                while (true)
                {
                    int left = index * 2 + 1;
                    if (left >= entries.Length)
                    {
                        break;
                    }

                    int right = left + 1;
                    int child = right < entries.Length &&
                        entries[right].Tick < entries[left].Tick
                        ? right
                        : left;
                    if (entries[child].Tick >= last.Tick)
                    {
                        break;
                    }

                    entries[index] = entries[child];
                    index = child;
                }

                entries[index] = last;
            }

            entity = next.Entity;
            dueTick = next.Tick;
            return true;
        }

        [C3SnapshotRow("combat-due-entry")]
        public struct C3CombatDueEntry
        {
            public Entity Entity;
            public ulong Tick;
        }
    }

    internal static class C3CombatOutbox
    {
        public static void Emit(
            EntityManager entityManager,
            Entity outbox,
            ulong tick,
            C3CombatEventKind kind,
            ulong sourceEntityId,
            ulong targetEntityId,
            float3 position,
            byte weaponSlot,
            uint data, uint seed = 0)
        {
            if (!entityManager.Exists(outbox))
            {
                return;
            }

            entityManager.GetBuffer<C3CombatEvent>(outbox).Add(new C3CombatEvent
            {
                Tick = tick,
                Kind = kind,
                SourceEntityId = sourceEntityId,
                TargetEntityId = targetEntityId,
                Position = position,
                WeaponSlot = weaponSlot,
                Data = data, Seed = seed
            });
        }

        public static void QueueDamage(
            EntityManager entityManager,
            Entity outbox,
            ulong tick,
            ulong sourceEntityId,
            ulong projectileEntityId,
            ulong targetEntityId,
            C3WeaponKind weaponKind,
            int rawDamage,
            float3 position)
        {
            if (!entityManager.Exists(outbox))
            {
                return;
            }

            entityManager.GetBuffer<C3DamageRequest>(outbox).Add(
                new C3DamageRequest
                {
                    Tick = tick,
                    SourceEntityId = sourceEntityId,
                    ProjectileEntityId = projectileEntityId,
                    TargetEntityId = targetEntityId,
                    WeaponKind = weaponKind,
                    RawDamage = rawDamage,
                    Position = position
                });
        }
    }

}
