// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3Lua;
using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Transforms;

namespace C3Scripting
{
    // What a set query or filter keeps (sets.query, set:filter): the
    // living objects a slot owns, whose definition is of these kinds, and
    // only those with these world entity IDs. A field left out keeps any.
    // Numbers are the enums' (<module>.enums).
    [C3LuaRecord(Read = true)]
    internal sealed class C3ScriptSetFilter
    {
        public int? Slot;
        public C3ObjectMedium? Medium;
        public C3GameplayMovementClassification? Movement;
        // One of these (any when empty), none of those.
        public List<C3ObjectUsage>? Usage;
        public List<C3ObjectUsage>? NotUsage;
        // C3GameplayCapabilityFlags: all of these, none of those.
        public int? Capabilities;
        public int? NotCapabilities;
        public List<double>? Ids;
    }

    // A member of an entity set, as its world holds it: its world entity ID
    // and squad's as float64, where it stands, its definition (a match
    // catalog number) and what that is, and what it does. A client's
    // replica knows no orders: its rows answer 0 there.
    [C3LuaRecord(Row = true)]
    internal struct C3ScriptUnitRow
    {
        public double Id;
        // 0 for none.
        public double Squad;
        // The entity its combat targets, 0 for none.
        public double Target;
        public float X;
        public float Z;
        public uint Definition;
        public int Health;
        // C3GameplayCapabilityFlags.
        public ushort Capabilities;
        public byte Slot;
        public C3ObjectUsage Usage;
        public C3ObjectMedium Medium;
        public C3GameplayMovementClassification Movement;
        public C3UnitActivityKind Activity;
        // The orders it has queued, at most 255.
        public byte Orders;
    }

    // What a client runtime sees of its world: its controlled slots' own
    // objects, and the rest where its fog shows them. A server runtime's
    // sets see everything.
    internal struct C3SetSight
    {
        public bool Fogged;
        public C3Presentation.C3ClientFogView Fog;
        // Bit n: slot n is controlled.
        public ulong Own;
    }

    // The entity sets one runtime holds: every set is
    // a handle with the world its members live in, one Set kind whatever
    // the world. The server's are over the authoritative world, a client's
    // over its replica, fogged. A set lives until its script frees it or
    // drops it: the runtime releases what the collector freed before it
    // makes the next set and after each slice.
    [C3ScriptGlobal("sets")]
    internal sealed partial class C3ScriptSets : IDisposable
    {
        private readonly C3EntitySetStore store = new();
        private readonly Dictionary<long, (World World, Func<C3SetSight>? Sight)> worlds = new();
        private readonly C3ScriptRows<C3ScriptUnitRow> units = new();
        private C3ScriptHost? host;

        // The runtime whose scripts get the sets' objects.
        internal void Attach(C3ScriptHost runtime)
        {
            host = runtime;
            runtime.Releases("Set", Free);
        }

        // How many sets are live, after releasing those the scripts dropped.
        internal int Live
        {
            get
            {
                host?.ReleaseCollected();
                return store.Count;
            }
        }

        // The bytes the live sets' members take.
        internal long Bytes => store.AllBytes();

        // A set made or grown: the collector cannot see its members, so
        // they pace it as Luau memory would.
        private void Owe(long bytes)
        {
            if (bytes > 0) host?.Owe(bytes);
        }

        private long Make(World world, Func<C3SetSight>? sight)
        {
            host?.ReleaseCollected();
            long set = store.Make();
            worlds[set] = (world, sight);
            return set;
        }

        // A new set of every object in world that passes filter, as sight lets it.
        public C3ScriptObject Query(World world, EntityQuery living, C3ScriptSetFilter? filter, Func<C3SetSight>? sight)
        {
            long set = Make(world, sight);
            try
            {
                world.EntityManager.CompleteAllTrackedJobs();
                using (NativeArray<Entity> all = living.ToEntityArray(Allocator.TempJob)) store.Assign(set, all);
                Narrow(set, filter ?? new C3ScriptSetFilter());
            }
            catch
            {
                // No script holds it yet: nothing else would free it.
                Free(set);
                throw;
            }
            Owe(store.Bytes(set));
            return new C3ScriptObject("Set", set);
        }

        // A new set of these members of world, as a unit plan found them.
        public C3ScriptObject Of(World world, NativeArray<Entity> members, Func<C3SetSight>? sight)
        {
            long set = Make(world, sight);
            store.Assign(set, members);
            Owe(store.Bytes(set));
            return new C3ScriptObject("Set", set);
        }

        private World WorldOf(long set) =>
            store[set].IsCreated && worlds[set].World is { IsCreated: true } world
                ? world
                : throw new C3LuaException("The set's world is gone.");

        // The set's world and members, for a command that names them.
        public (World World, NativeList<Entity> Members) Members(long set) => (WorldOf(set), store[set]);

        // The world entity IDs of the members that still exist.
        public static ulong[] Ids(EntityManager entities, NativeList<Entity> members)
        {
            List<ulong> ids = new();
            foreach (Entity entity in members)
                if (entities.Exists(entity) && entities.HasComponent<WorldEntityIdentity>(entity))
                    ids.Add(entities.GetComponentData<WorldEntityIdentity>(entity).Id.Value);
            return ids.ToArray();
        }

        // Keeps the set's members that still live and pass the filter.
        [C3ScriptMethod("Set", "filter")]
        private void Filter(long set, C3ScriptSetFilter filter) => Narrow(set, filter);

        private void Narrow(long set, C3ScriptSetFilter filter)
        {
            World world = WorldOf(set);
            world.EntityManager.CompleteAllTrackedJobs();
            using EntityQuery catalogs = world.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3NationUnitCatalogReference>());
            world.GetOrCreateSystemManaged<C3SetFilterSystem>().Filter(store[set], C3SetFilter.Of(filter),
                worlds[set].Sight?.Invoke() ?? default, catalogs.GetSingleton<C3NationUnitCatalogReference>().Blob);
            if (filter.Ids is { } ids)
            {
                var kept = new HashSet<ulong>();
                foreach (double id in ids) kept.Add((ulong)id);
                EntityManager entities = world.EntityManager;
                NativeList<Entity> members = store[set];
                for (int index = members.Length - 1; index >= 0; index--)
                    if (!entities.HasComponent<WorldEntityIdentity>(members[index]) ||
                        !kept.Contains(entities.GetComponentData<WorldEntityIdentity>(members[index]).Id.Value))
                        members.RemoveAt(index);
            }
            // A query starts from every living object: what the filter drops
            // would otherwise stay allocated for as long as the set lives.
            store.Trim(set);
        }

        [C3ScriptMethod("Set", "copy", Returns = "Set")]
        private C3ScriptObject Copy(long set)
        {
            WorldOf(set);
            long copy = Make(worlds[set].World, worlds[set].Sight);
            store.Combine(copy, set, C3SetOperation.Assign);
            Owe(store.Bytes(copy));
            return new C3ScriptObject("Set", copy);
        }

        [C3ScriptMethod("Set", "add")]
        private void Add(long set, C3ScriptHandle other) => Combine(set, other.Value, C3SetOperation.Add);

        [C3ScriptMethod("Set", "remove")]
        private void Remove(long set, C3ScriptHandle other) => Combine(set, other.Value, C3SetOperation.Remove);

        [C3ScriptMethod("Set", "intersect")]
        private void Intersect(long set, C3ScriptHandle other) => Combine(set, other.Value, C3SetOperation.Intersect);

        private void Combine(long set, long other, C3SetOperation operation)
        {
            if (WorldOf(set) != WorldOf(other)) throw new C3LuaException("The sets are of different worlds: a server's and a client's.");
            long before = store.Bytes(set);
            store.Combine(set, other, operation);
            Owe(store.Bytes(set) - before);
        }

        [C3ScriptMethod("Set", "count")]
        private int Count(long set) => store[set].Length;

        // Frees the set now, before the collector would; a freed set's
        // methods raise, and freeing it again does nothing.
        [C3ScriptMethod("Set", "free")]
        private void Free(long set)
        {
            store.Free(set);
            worlds.Remove(set);
        }

        // The members as rows, in the set's order; a member gone is left out.
        [C3ScriptMethod("Set", "rows")]
        private C3ScriptRows<C3ScriptUnitRow> Rows(long set)
        {
            EntityManager entities = WorldOf(set).EntityManager;
            entities.CompleteAllTrackedJobs();
            units.Clear();
            using EntityQuery catalogs = entities.CreateEntityQuery(ComponentType.ReadOnly<C3NationUnitCatalogReference>());
            ref C3NationUnitCatalogBlob catalog = ref catalogs.GetSingleton<C3NationUnitCatalogReference>().Blob.Value;
            foreach (Entity entity in store[set])
                if (Row(entities, entity, ref catalog, out C3ScriptUnitRow row)) units.Add(row);
            return units;
        }

        // A member's row; false for one gone or of no definition.
        public static bool Row(EntityManager entities, Entity entity, ref C3NationUnitCatalogBlob catalog, out C3ScriptUnitRow row)
        {
            row = default;
            if (!entities.Exists(entity) || !entities.HasComponent<C3NationUnitIndex>(entity)) return false;
            C3NationUnitIndex index = entities.GetComponentData<C3NationUnitIndex>(entity);
            if (!index.IsResolved) return false;
            ref C3GameplayDefinitionBlob definition = ref catalog.DefinitionAt(index.BlobArrayIndex);
            var position = entities.GetComponentData<LocalTransform>(entity).Position;
            row = new C3ScriptUnitRow
            {
                Id = entities.GetComponentData<WorldEntityIdentity>(entity).Id.Value,
                Squad = entities.HasComponent<C3SquadRuntime>(entity) ? entities.GetComponentData<C3SquadRuntime>(entity).SquadId : 0,
                Target = entities.HasComponent<C3CombatRuntime>(entity) ? entities.GetComponentData<C3CombatRuntime>(entity).TargetEntityId : 0,
                X = position.x,
                Z = position.z,
                Definition = index.Value,
                Health = entities.HasComponent<C3Health>(entity) ? entities.GetComponentData<C3Health>(entity).CurrentHitPoints : 0,
                Capabilities = (ushort)definition.Capabilities,
                Slot = (byte)entities.GetComponentData<WorldEntityOwner>(entity).SlotId.Value,
                Usage = definition.Usage,
                Medium = definition.Medium,
                Movement = definition.MovementClassification,
                Activity = entities.HasComponent<C3UnitActivity>(entity) ? entities.GetComponentData<C3UnitActivity>(entity).Kind : C3UnitActivityKind.Idle,
                Orders = entities.HasBuffer<C3UnitOrder>(entity) ? (byte)Math.Min(entities.GetBuffer<C3UnitOrder>(entity).Length, 255) : (byte)0
            };
            return true;
        }

        public void Dispose() => store.Dispose();
    }

    // A filter as the job reads it: -1 for any, usage as bit masks.
    internal struct C3SetFilter
    {
        public int Slot, Medium, Movement;
        public ulong Usage, NotUsage;
        public int Capabilities, NotCapabilities;

        public static C3SetFilter Of(C3ScriptSetFilter given)
        {
            // A list left out reads as empty: no constraint.
            static ulong Mask(List<C3ObjectUsage>? usages, ulong none)
            {
                if (usages == null || usages.Count == 0) return none;
                ulong mask = 0;
                foreach (C3ObjectUsage usage in usages)
                {
                    int number = (int)usage;
                    if (number is < 0 or > 63) throw new C3LuaException($"No usage is numbered {number}.");
                    mask |= 1UL << number;
                }
                return mask;
            }

            return new C3SetFilter
            {
                Slot = given.Slot ?? -1,
                Medium = given.Medium is { } medium ? (int)medium : -1,
                Movement = given.Movement is { } movement ? (int)movement : -1,
                Usage = Mask(given.Usage, ulong.MaxValue),
                NotUsage = Mask(given.NotUsage, 0),
                Capabilities = given.Capabilities ?? 0,
                NotCapabilities = given.NotCapabilities ?? 0
            };
        }
    }

    // Keeps the members that live, pass the filter and are in sight, in their order.
    [BurstCompile]
    internal struct C3SetFilterJob : IJob
    {
        public NativeList<Entity> Set;
        public C3SetFilter Filter;
        public C3SetSight Sight;
        [ReadOnly] public EntityStorageInfoLookup Storage;
        [ReadOnly] public ComponentLookup<WorldEntityOwner> Owners;
        [ReadOnly] public ComponentLookup<C3LifeState> Lives;
        [ReadOnly] public ComponentLookup<C3NationUnitIndex> Definitions;
        [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
        [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;

        public void Execute()
        {
            int kept = 0;
            for (int index = 0; index < Set.Length; index++)
            {
                Entity entity = Set[index];
                if (Keeps(entity)) Set[kept++] = entity;
            }
            Set.ResizeUninitialized(kept);
        }

        private bool Keeps(Entity entity)
        {
            if (!Storage.Exists(entity) || !Owners.HasComponent(entity) || !Definitions.HasComponent(entity)) return false;
            uint slot = Owners[entity].SlotId.Value;
            if (slot == 0 || (Filter.Slot >= 0 && slot != (uint)Filter.Slot)) return false;
            if (Lives.HasComponent(entity) && !Lives[entity].IsAlive) return false;
            if (Sight.Fogged && (slot > 63 || (Sight.Own & (1UL << (int)slot)) == 0) &&
                (!Transforms.HasComponent(entity) || !Sight.Fog.IsVisible(Transforms[entity].Position.xz))) return false;
            C3NationUnitIndex index = Definitions[entity];
            if (!index.IsResolved) return false;
            ref C3GameplayDefinitionBlob definition = ref Catalog.Value.DefinitionAt(index.BlobArrayIndex);
            if (Filter.Medium >= 0 && (int)definition.Medium != Filter.Medium) return false;
            if (Filter.Movement >= 0 && (int)definition.MovementClassification != Filter.Movement) return false;
            ulong usage = 1UL << (int)definition.Usage;
            if ((Filter.Usage & usage) == 0 || (Filter.NotUsage & usage) != 0) return false;
            int capabilities = (int)definition.Capabilities;
            return (capabilities & Filter.Capabilities) == Filter.Capabilities && (capabilities & Filter.NotCapabilities) == 0;
        }
    }

    // Where a runtime's set filters get their lookups: a system no group
    // updates, made for its world by the first runtime that filters there.
    [DisableAutoCreation]
    internal sealed partial class C3SetFilterSystem : SystemBase
    {
        protected override void OnUpdate()
        {
        }

        public void Filter(NativeList<Entity> set, C3SetFilter filter, C3SetSight sight,
            BlobAssetReference<C3NationUnitCatalogBlob> catalog)
        {
            new C3SetFilterJob
            {
                Set = set,
                Filter = filter,
                Sight = sight,
                Storage = GetEntityStorageInfoLookup(),
                Owners = GetComponentLookup<WorldEntityOwner>(true),
                Lives = GetComponentLookup<C3LifeState>(true),
                Definitions = GetComponentLookup<C3NationUnitIndex>(true),
                Transforms = GetComponentLookup<LocalTransform>(true),
                Catalog = catalog
            }.Run();
        }
    }
}
