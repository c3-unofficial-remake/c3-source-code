// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Gameplay;
using C3World;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Profiling;
using C3Replication;

namespace C3Objects
{
    public partial class C3SelectionUiSystem
    {
        // The original's ShowUnitControl rebuilds the roster only when
        // gbool_gui_update_unitcontrol is raised by a selection or command event,
        // and otherwise refreshes the displayed object once per GUI progress step:
        // DoProgress runs every ProgressInterval = 10 ms.
        private float progressInterval;

        private static readonly ProfilerMarker RefreshSelectedMarker = new("C3.SelectionUi.RefreshSelected");
        private static readonly ProfilerMarker CensusMarker = new("C3.SelectionUi.Census");
        private NativeList<Entity> selectedEntities;
        private NativeList<Entity> collectedEntities;
        private NativeList<CensusGroup> censusGroups;
        private NativeHashMap<CensusKey, int> censusIndex;
        private NativeReference<bool> censusInvalid;
        private NativeReference<CensusSummary> censusSummary;
        private NativeHashMap<int, int> formationUnitCounts;
        // Set by OnUpdate: its selection list is exactly the enabled members of
        // selectedRoots, so the census may walk chunks.
        private bool chunkCensus;

        // A loose unit groups by its gameplay definition, which is its country
        // and object SID, within its owner; squads group by squad.
        private struct CensusKey : IEquatable<CensusKey>
        {
            public ulong Squad;
            public int Definition;
            public uint Owner;

            public bool Equals(CensusKey other) => Squad == other.Squad && Definition == other.Definition && Owner == other.Owner;

            public override int GetHashCode() => (int)Squad ^ (int)(Squad >> 32) ^ Definition * 397 ^ (int)Owner;
        }

        // Selection-wide facts the command panel needs; computed with the roster.
        private struct CensusSummary
        {
            public bool Building;
            public bool Armed;
            public bool Hold;
            public bool Release;
            public bool Acquire;
            public bool Disable;
            public bool Guarding;
            public C3SquadRuntime HoldSquad;
            public int HoldSquadIndex;
            public bool AllLooseSameType;
            public bool HasSquad;
            public bool CanPatrol;
            public ulong FirstSquad;
            public bool AllSameSquad;
            public bool AllSameCountryType;
            public bool AllSameOwner;
        }

        private struct CensusGroup
        {
            public CensusKey Key;
            public Entity First;
            public int Count;
            public int RosterIndex;
        }

        private void CreateCensus()
        {
            selectedEntities = new NativeList<Entity>(256, Allocator.Persistent);
            collectedEntities = new NativeList<Entity>(256, Allocator.Persistent);
            censusGroups = new NativeList<CensusGroup>(16, Allocator.Persistent);
            censusIndex = new NativeHashMap<CensusKey, int>(16, Allocator.Persistent);
            censusInvalid = new NativeReference<bool>(Allocator.Persistent);
            censusSummary = new NativeReference<CensusSummary>(Allocator.Persistent);
            formationUnitCounts = new NativeHashMap<int, int>(64, Allocator.Persistent);
        }

        private void DisposeCensus()
        {
            selectedEntities.Dispose();
            collectedEntities.Dispose();
            censusGroups.Dispose();
            censusIndex.Dispose();
            censusInvalid.Dispose();
            censusSummary.Dispose();
            formationUnitCounts.Dispose();
        }

        // Structural churn elsewhere (corpses, spawns) moves the order version
        // without changing who is selected; report only real membership changes.
        private bool RefreshSelectedCache()
        {
            using var profile = RefreshSelectedMarker.Auto();
            collectedEntities.Clear();
            new CollectSelectedJob
            {
                Entities = GetEntityTypeHandle(),
                Selected = GetComponentTypeHandle<C3Selected>(true),
                Output = collectedEntities
            }.Run(selectedRoots);
            if (collectedEntities.Length == selected.Count)
            {
                bool same = true;
                for (int index = 0; index < selected.Count && same; index++)
                    same = collectedEntities[index] == selected[index];
                if (same) return false;
            }
            selected.Clear();
            foreach (Entity entity in collectedEntities) selected.Add(entity);
            return true;
        }

        // Groups the selection into roster entries in first-appearance order. Only
        // selection changes pay for this pass; the displayed representative is
        // refreshed separately on the original's progress cadence.
        private bool RunCensus(System.Collections.Generic.IReadOnlyList<Entity> entities, bool requireSelected)
        {
            using var profile = CensusMarker.Auto();
            EnsureFormationUnitCounts();
            if (chunkCensus && requireSelected && ReferenceEquals(entities, selected))
            {
                censusGroups.Clear();
                censusIndex.Clear();
                censusInvalid.Value = false;
                censusSummary.Value = new CensusSummary { HoldSquadIndex = -1, AllSameSquad = true, AllSameCountryType = true };
                new SelectionChunkCensusJob
                {
                    Entities = GetEntityTypeHandle(),
                    Selected = GetComponentTypeHandle<C3Selected>(true),
                    Selectables = GetComponentTypeHandle<C3Selectable>(true),
                    Definitions = GetComponentTypeHandle<C3NationUnitIndex>(true),
                    Squads = GetComponentTypeHandle<C3SquadRuntime>(true),
                    Policies = GetComponentTypeHandle<C3CombatPolicy>(true),
                    Combat = GetComponentTypeHandle<C3ReplicaCombat>(true),
                    Owners = GetComponentTypeHandle<WorldEntityOwner>(true),
                    Census = new CensusAccumulator
                    {
                        Groups = censusGroups,
                        Index = censusIndex,
                        Catalog = CensusCatalog(),
                        FormationUnitCounts = formationUnitCounts
                    },
                    Summary = censusSummary
                }.Run(selectedRoots);
                return true;
            }

            selectedEntities.Clear();
            foreach (Entity entity in entities) selectedEntities.Add(entity);

            new SelectionCensusJob
            {
                Selected = selectedEntities.AsArray(),
                MapObjects = GetComponentLookup<C3MapObject>(true),
                Selectables = GetComponentLookup<C3Selectable>(true),
                SelectedFlags = GetComponentLookup<C3Selected>(true),
                Health = GetComponentLookup<C3Health>(true),
                Definitions = GetComponentLookup<C3NationUnitIndex>(true),
                Squads = GetComponentLookup<C3SquadRuntime>(true),
                Policies = GetComponentLookup<C3CombatPolicy>(true),
                Combat = GetComponentLookup<C3ReplicaCombat>(true),
                Owners = GetComponentLookup<WorldEntityOwner>(true),
                Catalog = CensusCatalog(),
                Summary = censusSummary,
                FormationUnitCounts = formationUnitCounts,
                RequireSelected = requireSelected,
                Groups = censusGroups,
                Index = censusIndex,
                Invalid = censusInvalid
            }.Run();
            return !censusInvalid.Value;
        }

        private void EnsureFormationUnitCounts()
        {
            if (formationUnitCounts.Count != 0) return;
            C3FormationCatalog formations = C3WorldCatalogAccess.Get(EntityManager).Formations;
            for (int index = 0; index < formations.Count; index++)
            {
                C3Formation definition = formations.DefinitionAt(index);
                formationUnitCounts[definition.Id] = definition.UnitCount;
            }
        }

        private BlobAssetReference<C3NationUnitCatalogBlob> CensusCatalog() =>
            definitionCatalog.IsEmptyIgnoreFilter
                ? default
                : definitionCatalog.GetSingleton<C3NationUnitCatalogReference>().Blob;

        [BurstCompile]
        private struct CollectSelectedJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<C3Selected> Selected;
            public NativeList<Entity> Output;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                EnabledMask enabled = chunk.GetEnabledMask(ref Selected);
                NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                for (int index = 0; index < entities.Length; index++)
                    if (enabled.GetBit(index)) Output.Add(entities[index]);
            }
        }

        private struct CensusAccumulator
        {
            public NativeList<CensusGroup> Groups;
            public NativeHashMap<CensusKey, int> Index;
            public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            public NativeHashMap<int, int> FormationUnitCounts;
            private CensusSummary summary;
            private C3Selectable first;
            private bool started;
            private uint firstOwner;

            public void Add(Entity entity, in C3Selectable selectable, bool hasSquad, C3SquadRuntime squad,
                C3NationUnitIndex definition, C3CombatPolicyFlags policy, bool guarding, uint owner)
            {
                if (!started)
                {
                    started = true;
                    first = selectable;
                    firstOwner = owner;
                    summary = new CensusSummary
                    {
                        HoldSquadIndex = -1, AllSameSquad = true, AllSameCountryType = true, AllSameOwner = true,
                        AllLooseSameType = true, FirstSquad = squad.SquadId
                    };
                }
                summary.HasSquad |= squad.SquadId != 0 && selectable.Group != C3SelectionGroup.Ship;
                summary.Building |= selectable.Group == C3SelectionGroup.Building;
                if (definition.IsResolved && Catalog.IsCreated &&
                    definition.BlobArrayIndex < Catalog.Value.NationUnits.Length)
                    summary.CanPatrol |= C3Patrol.Allowed(ref Catalog.Value.DefinitionAt(definition.BlobArrayIndex));
                if (!summary.Armed && definition.IsResolved && Catalog.IsCreated &&
                    definition.BlobArrayIndex < Catalog.Value.NationUnits.Length)
                    summary.Armed = Catalog.Value.DefinitionAt(definition.BlobArrayIndex).WeaponCount > 0;
                summary.Hold |= (policy & C3CombatPolicyFlags.HoldGround) != 0;
                summary.Release |= (policy & C3CombatPolicyFlags.HoldGround) == 0;
                summary.Acquire |= (policy & C3CombatPolicyFlags.AutoAcquire) != 0;
                summary.Disable |= (policy & C3CombatPolicyFlags.AutoAcquire) == 0;
                summary.Guarding |= guarding;
                summary.AllSameOwner &= owner == firstOwner;
                // The original's panel uses the last selected squad.
                if (squad.SquadId != 0 && squad.RosterIndex >= summary.HoldSquadIndex)
                {
                    summary.HoldSquadIndex = squad.RosterIndex;
                    summary.HoldSquad = squad;
                }
                if (summary.AllLooseSameType)
                    summary.AllLooseSameType = squad.SquadId == 0 && selectable.Group != C3SelectionGroup.Ship &&
                        selectable.TypeId.Equals(first.TypeId);
                summary.AllSameSquad &= hasSquad && squad.SquadId == summary.FirstSquad;
                if (summary.AllSameCountryType)
                    summary.AllSameCountryType = selectable.TypeId.Equals(first.TypeId) &&
                        selectable.CountryId.Equals(first.CountryId);
                // The original's roster groups squads separately and counts only ordinary troops.
                if (squad.SquadId != 0 &&
                    FormationUnitCounts.TryGetValue(squad.FormationDefinitionId, out int unitCount) &&
                    squad.SlotIndex >= unitCount)
                    return;
                // A ship's squad is its own crew: the roster groups ships by
                // type and owner, as it does loose units.
                var key = squad.SquadId != 0 && selectable.Group != C3SelectionGroup.Ship
                    ? new CensusKey { Squad = squad.SquadId }
                    : new CensusKey { Definition = definition.BlobArrayIndex, Owner = owner };
                if (Index.TryGetValue(key, out int group))
                {
                    CensusGroup value = Groups[group];
                    value.Count++;
                    Groups[group] = value;
                    return;
                }

                Index.Add(key, Groups.Length);
                Groups.Add(new CensusGroup { Key = key, First = entity, Count = 1, RosterIndex = squad.RosterIndex });
            }

            public CensusSummary Finish() =>
                started ? summary : new CensusSummary { HoldSquadIndex = -1, AllSameSquad = true, AllSameCountryType = true };
        }

        // The system's own selection is the enabled members of selectedRoots in
        // chunk order, so its census reads chunk columns instead of lookups.
        [BurstCompile]
        private struct SelectionChunkCensusJob : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<C3Selected> Selected;
            [ReadOnly] public ComponentTypeHandle<C3Selectable> Selectables;
            [ReadOnly] public ComponentTypeHandle<C3NationUnitIndex> Definitions;
            [ReadOnly] public ComponentTypeHandle<C3SquadRuntime> Squads;
            [ReadOnly] public ComponentTypeHandle<C3CombatPolicy> Policies;
            [ReadOnly] public ComponentTypeHandle<C3ReplicaCombat> Combat;
            [ReadOnly] public ComponentTypeHandle<WorldEntityOwner> Owners;
            public CensusAccumulator Census;
            public NativeReference<CensusSummary> Summary;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                EnabledMask enabled = chunk.GetEnabledMask(ref Selected);
                NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                NativeArray<C3Selectable> selectables = chunk.GetNativeArray(ref Selectables);
                NativeArray<C3NationUnitIndex> definitions = chunk.GetNativeArray(ref Definitions);
                bool hasSquads = chunk.Has(ref Squads), hasPolicies = chunk.Has(ref Policies), hasCombat = chunk.Has(ref Combat);
                NativeArray<C3SquadRuntime> squads = hasSquads ? chunk.GetNativeArray(ref Squads) : default;
                NativeArray<C3CombatPolicy> policies = hasPolicies ? chunk.GetNativeArray(ref Policies) : default;
                NativeArray<C3ReplicaCombat> combat = hasCombat ? chunk.GetNativeArray(ref Combat) : default;
                NativeArray<WorldEntityOwner> owners = chunk.Has(ref Owners) ? chunk.GetNativeArray(ref Owners) : default;
                for (int index = 0; index < entities.Length; index++)
                {
                    if (!enabled.GetBit(index)) continue;
                    Census.Add(entities[index], selectables[index], hasSquads, hasSquads ? squads[index] : default,
                        definitions[index], hasPolicies ? policies[index].Flags : default,
                        hasCombat && combat[index].Guarding, owners.IsCreated ? owners[index].SlotId.Value : 0);
                }
                Summary.Value = Census.Finish();
            }
        }

        [BurstCompile]
        private struct SelectionCensusJob : IJob
        {
            [ReadOnly] public NativeArray<Entity> Selected;
            [ReadOnly] public ComponentLookup<C3MapObject> MapObjects;
            [ReadOnly] public ComponentLookup<C3Selectable> Selectables;
            [ReadOnly] public ComponentLookup<C3Selected> SelectedFlags;
            [ReadOnly] public ComponentLookup<C3Health> Health;
            [ReadOnly] public ComponentLookup<C3NationUnitIndex> Definitions;
            [ReadOnly] public ComponentLookup<C3SquadRuntime> Squads;
            [ReadOnly] public ComponentLookup<C3CombatPolicy> Policies;
            [ReadOnly] public ComponentLookup<C3ReplicaCombat> Combat;
            [ReadOnly] public ComponentLookup<WorldEntityOwner> Owners;
            [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            [ReadOnly] public NativeHashMap<int, int> FormationUnitCounts;
            public NativeReference<CensusSummary> Summary;
            public bool RequireSelected;
            public NativeList<CensusGroup> Groups;
            public NativeHashMap<CensusKey, int> Index;
            public NativeReference<bool> Invalid;

            public void Execute()
            {
                Groups.Clear();
                Index.Clear();
                Invalid.Value = false;
                foreach (Entity entity in Selected)
                {
                    if (!MapObjects.HasComponent(entity) || !Selectables.HasComponent(entity) ||
                        !SelectedFlags.HasComponent(entity) ||
                        (RequireSelected && !SelectedFlags.IsComponentEnabled(entity)) ||
                        !Health.HasComponent(entity) || !Definitions.HasComponent(entity))
                    {
                        Invalid.Value = true;
                        return;
                    }
                }

                var census = new CensusAccumulator
                {
                    Groups = Groups,
                    Index = Index,
                    Catalog = Catalog,
                    FormationUnitCounts = FormationUnitCounts
                };
                foreach (Entity entity in Selected)
                {
                    bool hasSquad = Squads.HasComponent(entity);
                    census.Add(entity, Selectables[entity], hasSquad, hasSquad ? Squads[entity] : default,
                        Definitions[entity], Policies.HasComponent(entity) ? Policies[entity].Flags : default,
                        Combat.HasComponent(entity) && Combat[entity].Guarding,
                        Owners.HasComponent(entity) ? Owners[entity].SlotId.Value : 0);
                }
                Summary.Value = census.Finish();
            }
        }
    }
}
