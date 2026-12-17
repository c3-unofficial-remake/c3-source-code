// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Gameplay;
using Unity.Collections;
using Unity.Entities;

namespace C3World
{
    // The objects edits take stay in the world, disabled (Unity's Disabled):
    // every query, replication and save leaves them out. Taking one does what
    // its removal would do: its replica despawns, its obstacle and idle cell
    // free, its deposit is released and its side's counts drop. Undo enables
    // it again, the same entity with the same id and state, and undoes those.
    // A host's passengers or workers go and come back with it. An entry that
    // leaves the history destroys its objects for real.
    internal sealed partial class C3ObjectEditAuthority
    {
        // Objects of entries that left the history, destroyed at the next edit.
        private readonly List<Entity> forgotten = new();

        private void Forget(Entry entry) => forgotten.AddRange(entry.Kept);

        private void DestroyForgotten(EntityManager entities)
        {
            using var gone = new NativeList<Entity>(Allocator.Temp);
            foreach (Entity entity in forgotten)
                if (entities.Exists(entity) && entities.HasComponent<Disabled>(entity)) gone.Add(entity);
            forgotten.Clear();
            if (gone.Length == 0) return;
            AddOccupants(entities, gone);
            entities.DestroyEntity(gone.AsArray());
        }

        // The objects, and those aboard or inside them, disabled.
        private static void Disable(EntityManager entities, List<Entity> taken, ulong tick)
        {
            using var all = new NativeList<Entity>(taken.Count, Allocator.Temp);
            foreach (Entity entity in taken) all.Add(entity);
            AddOccupants(entities, all);
            Count(entities, all.AsArray(), tick, -1);
            entities.World.GetExistingSystemManaged<C3IdleDisperseSystem>()?.Release(all.AsArray());
            entities.AddComponent<Disabled>(all.AsArray());
        }

        // An entry's removed objects back as they were, with their ids;
        // returns each one's id. One the world no longer holds (an entry from
        // before Play, whose snapshot leaves disabled objects out) is placed
        // anew from what the entry recorded.
        private ulong[] Return(EntityManager entities, WorldBootstrap bootstrap, Entry entry)
        {
            var placed = new ulong[entry.Removed.Length];
            var lost = new List<int>();
            using var back = new NativeList<Entity>(placed.Length, Allocator.Temp);
            for (int index = 0; index < placed.Length; index++)
            {
                Entity kept = index < entry.Kept.Length ? entry.Kept[index] : Entity.Null;
                if (entities.Exists(kept) && entities.HasComponent<Disabled>(kept))
                {
                    back.Add(kept);
                    placed[index] = entry.RemovedIds[index];
                }
                else lost.Add(index);
            }
            if (lost.Count != 0)
            {
                ulong[] made = Place(entities, bootstrap, lost.ConvertAll(index => entry.Removed[index]));
                for (int index = 0; index < made.Length; index++) placed[lost[index]] = made[index];
            }
            if (back.Length == 0) return placed;
            AddOccupants(entities, back);
            entities.RemoveComponent<Disabled>(back.AsArray());
            // Squad members come back without the squad system adding them.
            entities.World.GetExistingSystemManaged<C3SquadSystem>()?.InvalidateMembersIndex();
            using EntityQuery clock = entities.CreateEntityQuery(typeof(C3SimulationClock));
            ulong tick = clock.GetSingleton<C3SimulationClock>().Tick;
            Reseat(entities, back, tick);
            Count(entities, back.AsArray(), tick, 1);
            // Mines and deposits pair up again where they stand.
            bool binds = false;
            foreach (Entity entity in back)
                if (entities.HasComponent<C3MineRuntime>(entity))
                {
                    C3ConstructionSite site = entities.GetComponentData<C3ConstructionSite>(entity);
                    site.BoundDepositEntityId = 0;
                    entities.SetComponentData(entity, site);
                    binds = true;
                }
                else binds |= entities.HasComponent<C3ResourceDeposit>(entity);
            if (binds) C3CanonicalWorldMaterializer.BindExistingMineDeposits(entities,
                C3WorldCatalogAccess.Get(entities).Construction.Placement.DepositClearance);
            return placed;
        }

        // A passenger or worker taken without its host left the host's list
        // with the next tick; put back, it takes its place there again, or,
        // its host no longer standing, goes as it would have gone with it.
        private static void Reseat(EntityManager entities, NativeList<Entity> back, ulong tick)
        {
            var inside = new List<(Entity Unit, ulong Host)>();
            foreach (Entity entity in back)
                if (entities.HasComponent<C3Interior>(entity))
                    inside.Add((entity, entities.GetComponentData<C3Interior>(entity).HostEntityId));
            if (inside.Count == 0) return;

            var hosts = new Dictionary<ulong, Entity>();
            using (EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityIdentity>(),
                       ComponentType.ReadOnly<C3LifeState>()))
            using (NativeArray<Entity> all = query.ToEntityArray(Allocator.Temp))
            using (NativeArray<WorldEntityIdentity> ids = query.ToComponentDataArray<WorldEntityIdentity>(Allocator.Temp))
                for (int index = 0; index < all.Length; index++) hosts[ids[index].Id.Value] = all[index];

            foreach ((Entity unit, ulong hostId) in inside)
            {
                ulong id = entities.GetComponentData<WorldEntityIdentity>(unit).Id.Value;
                if (!hosts.TryGetValue(hostId, out Entity host) || !entities.GetComponentData<C3LifeState>(host).IsAlive)
                {
                    C3EntityDeletion.QueueRemoval(entities, unit, tick);
                    continue;
                }
                if (entities.HasBuffer<C3TransportPassenger>(host))
                {
                    DynamicBuffer<C3TransportPassenger> passengers = entities.GetBuffer<C3TransportPassenger>(host);
                    bool seated = false;
                    foreach (C3TransportPassenger passenger in passengers) seated |= passenger.UnitEntityId == id;
                    if (!seated) passengers.Add(new C3TransportPassenger { UnitEntityId = id });
                }
                else if (entities.HasBuffer<C3MineOccupant>(host))
                {
                    DynamicBuffer<C3MineOccupant> occupants = entities.GetBuffer<C3MineOccupant>(host);
                    if (C3MineAuthority.IndexOf(occupants, id) < 0)
                        occupants.Add(new C3MineOccupant
                        {
                            WorkerEntityId = id,
                            Definition = entities.GetComponentData<C3NationUnitIndex>(unit)
                        });
                }
            }
        }

        // The passengers aboard these ferries and the workers in these mines,
        // enabled or disabled alike, added to them.
        internal static void AddOccupants(EntityManager entities, NativeList<Entity> hosts)
        {
            var ids = new HashSet<ulong>();
            var included = new HashSet<Entity>();
            foreach (Entity host in hosts)
            {
                included.Add(host);
                if (entities.HasComponent<WorldEntityIdentity>(host))
                    ids.Add(entities.GetComponentData<WorldEntityIdentity>(host).Id.Value);
            }
            if (ids.Count == 0) return;
            using EntityQuery occupants = new EntityQueryBuilder(Allocator.Temp).WithAll<C3Interior>()
                .WithOptions(EntityQueryOptions.IncludeDisabledEntities).Build(entities);
            using NativeArray<Entity> inside = occupants.ToEntityArray(Allocator.Temp);
            using NativeArray<C3Interior> hostOf = occupants.ToComponentDataArray<C3Interior>(Allocator.Temp);
            for (int index = 0; index < inside.Length; index++)
                if (ids.Contains(hostOf[index].HostEntityId) && included.Add(inside[index])) hosts.Add(inside[index]);
        }

        // Their sides' counts and score, by owner, kind and whether finished,
        // read chunk by chunk.
        private static void Count(EntityManager entities, NativeArray<Entity> objects, ulong tick, int sign)
        {
            var counted = new Dictionary<(uint Owner, int Definition, bool Finished), (Entity First, int Count)>();
            var wanted = new HashSet<Entity>();
            var chunks = new HashSet<ArchetypeChunk>();
            foreach (Entity entity in objects)
            {
                wanted.Add(entity);
                chunks.Add(entities.GetChunk(entity));
            }
            EntityTypeHandle entityHandle = entities.GetEntityTypeHandle();
            var ownerHandle = entities.GetComponentTypeHandle<WorldEntityOwner>(true);
            var indexHandle = entities.GetComponentTypeHandle<C3NationUnitIndex>(true);
            var siteHandle = entities.GetComponentTypeHandle<C3ConstructionSite>(true);
            foreach (ArchetypeChunk chunk in chunks)
            {
                if (!chunk.Has(ref ownerHandle) || !chunk.Has(ref indexHandle)) continue;
                NativeArray<Entity> chunkEntities = chunk.GetNativeArray(entityHandle);
                NativeArray<WorldEntityOwner> owners = chunk.GetNativeArray(ref ownerHandle);
                NativeArray<C3NationUnitIndex> indices = chunk.GetNativeArray(ref indexHandle);
                NativeArray<C3ConstructionSite> sites = chunk.Has(ref siteHandle) ? chunk.GetNativeArray(ref siteHandle) : default;
                for (int slot = 0; slot < chunk.Count; slot++)
                {
                    if (!wanted.Contains(chunkEntities[slot])) continue;
                    bool finished = !sites.IsCreated || sites[slot].Status == C3ConstructionStatus.Complete;
                    var key = (owners[slot].SlotId.Value, indices[slot].BlobArrayIndex, finished);
                    counted[key] = counted.TryGetValue(key, out var group) ? (group.First, group.Count + 1) : (chunkEntities[slot], 1);
                }
            }
            foreach ((Entity first, int count) in counted.Values) C3EconomyAuthority.Counted(entities, first, tick, sign * count);
        }
    }
}
