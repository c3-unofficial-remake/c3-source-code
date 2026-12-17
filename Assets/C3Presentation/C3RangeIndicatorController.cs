// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3Objects;
using C3Runtime;
using C3Terrain;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using C3Replication;

namespace C3Presentation
{
    // The weapon ranges of the selected towers, artillery and ships, marked
    // on the ground they can hit; the original draws none.
    // Which selected objects have a range is taken when the selection
    // changes; each frame reads only those, and the indicators move only
    // when their centres or ranges do.
    internal sealed class C3RangeIndicatorController : IDisposable
    {
        private readonly C3ClientSession client;
        private readonly C3GroundProjection ground;
        private readonly C3MoveOrderFeedback feedback;
        private readonly EntityQuery selected;
        private readonly EntityQuery catalogs;
        private readonly List<Entity> ranged = new();
        private readonly List<C3RangeIndicator> ranges = new();
        private readonly List<C3RangeIndicator> shownRanges = new();
        private readonly List<C3RangeIndicator> placementRanges = new(C3RangeIndicator.MaximumOutline + 1);
        private bool shown;
        // A selection change waits here until the catalog is there to scan it.
        private bool stale = true;

        private readonly C3Settings settings;

        public C3RangeIndicatorController(C3Settings settings, C3ClientSession client,
            C3GroundProjection ground, C3MoveOrderFeedback feedback)
        {
            this.settings = settings;
            this.client = client;
            this.ground = ground;
            this.feedback = feedback;
            EntityManager entities = client.World.EntityManager;
            selected = entities.CreateEntityQuery(
                ComponentType.ReadOnly<C3Selected>(), ComponentType.ReadOnly<C3NationUnitIndex>(),
                ComponentType.ReadOnly<LocalTransform>(),
                ComponentType.ReadOnly<WorldEntityOwner>(), ComponentType.ReadOnly<C3LifeState>());
            catalogs = entities.CreateEntityQuery(ComponentType.ReadOnly<C3NationUnitCatalogReference>());
        }

        internal IReadOnlyList<C3RangeIndicator> Shown => shownRanges;

        public void Update(bool selectionChanged)
        {
            EntityManager entities = client.World.EntityManager;
            stale |= selectionChanged;
            if (catalogs.CalculateEntityCount() != 1) return;
            ref C3NationUnitCatalogBlob catalog =
                ref catalogs.GetSingleton<C3NationUnitCatalogReference>().Blob.Value;
            if (stale)
            {
                stale = false;
                ranged.Clear();
                using NativeArray<Entity> objects = selected.ToEntityArray(Allocator.Temp);
                foreach (Entity entity in objects)
                {
                    C3NationUnitIndex index = entities.GetComponentData<C3NationUnitIndex>(entity);
                    if (index.IsResolved && HasRange(ref catalog.DefinitionAt(index.BlobArrayIndex), catalog.Combat.MeleeAttackRadius))
                        ranged.Add(entity);
                }
            }

            ranges.Clear();
            C3ClientFogSystem? fog = client.World.GetExistingSystemManaged<C3ClientFogSystem>();
            bool show = settings.Effective.ShowWeaponRanges;
            foreach (Entity entity in ranged)
            {
                if (!show || !entities.Exists(entity) || !entities.GetComponentData<C3LifeState>(entity).IsAlive ||
                    (entities.HasComponent<C3ConstructionSite>(entity) &&
                     entities.GetComponentData<C3ConstructionSite>(entity).Status == C3ConstructionStatus.Unfinished))
                    continue;
                float3 position = entities.GetComponentData<LocalTransform>(entity).Position;
                PlayerSlotId owner = entities.GetComponentData<WorldEntityOwner>(entity).SlotId;
                if (!client.ControlledSlots.Contains(owner) && fog != null && !fog.IsVisible(position.xz))
                    continue;
                ref C3GameplayDefinitionBlob definition =
                    ref catalog.DefinitionAt(entities.GetComponentData<C3NationUnitIndex>(entity).BlobArrayIndex);
                // Research reaches only owners whose economy this client
                // receives; others show the base ranges.
                C3DefinitionResearch research = C3ClientReplicationReceiveSystem.EconomyOf(entities, owner.Value)?
                    .Player.DefinitionResearch(C3WorldCatalogAccess.IdOf(entities, entity)) ??
                    C3DefinitionResearch.None;
                Add(ranges, new Vector3(position.x, ground.Height(position.x, position.z), position.z),
                    ref definition, research, catalog.Combat.MeleeAttackRadius);
            }

            if (shown && Same(ranges, shownRanges)) return;
            shown = true;
            shownRanges.Clear();
            shownRanges.AddRange(ranges);
            feedback.ShowSelectionRanges(ranges);
        }

        // The cheat tool's object ghost shows the ranges its selection would.
        public void ShowPlacement(C3NationUnitId id, Vector3 center)
        {
            placementRanges.Clear();
            EntityManager entities = client.World.EntityManager;
            if (catalogs.CalculateEntityCount() == 1 &&
                C3WorldCatalogAccess.Get(entities).NationUnits.TryResolve(id, out C3NationUnitIndex index, out _))
            {
                ref C3NationUnitCatalogBlob catalog = ref catalogs.GetSingleton<C3NationUnitCatalogReference>().Blob.Value;
                ref C3GameplayDefinitionBlob definition = ref catalog.DefinitionAt(index.BlobArrayIndex);
                if (HasRange(ref definition, catalog.Combat.MeleeAttackRadius))
                    Add(placementRanges, center, ref definition,
                        C3ClientReplicationReceiveSystem.LocalEconomyOf(entities)?.Player.DefinitionResearch(id) ??
                        C3DefinitionResearch.None, catalog.Combat.MeleeAttackRadius);
            }
            feedback.ShowPlacementRanges(placementRanges);
        }

        internal IReadOnlyList<C3RangeIndicator> PlacementShown => placementRanges;

        // Towers, other ranged buildings, artillery and armed ships: what
        // reaches past the melee reach (C3CombatRules).
        internal static bool HasRange(ref C3GameplayDefinitionBlob definition, float meleeReach) =>
            ((definition.Capabilities & (C3GameplayCapabilityFlags.Building | C3GameplayCapabilityFlags.Artillery)) != 0 ||
             definition.Medium == C3ObjectMedium.Water) &&
            C3CombatDecisionSystem.MaximumWeaponRadius(ref definition, C3DefinitionResearch.None) > meleeReach;

        // The simulation's own ranges: the largest researched maximum and,
        // where every weapon has one, the minimum; a ship adds its shorter
        // reaches.
        internal static void Add(List<C3RangeIndicator> ranges, Vector3 center,
            ref C3GameplayDefinitionBlob definition, in C3DefinitionResearch research, float meleeReach)
        {
            C3RangeIndicator zone = new(center, math.max(C3CombatDecisionSystem.MinimumAttackRadius(ref definition), 0f),
                C3CombatDecisionSystem.MaximumWeaponRadius(ref definition, research));
            ranges.Add(zone);
            if (definition.Medium == C3ObjectMedium.Water) AddShorterReaches(ranges, zone, ref definition, research, meleeReach);
        }

        // A ship's other ranged weapons, one outline per distinct reach
        // inside its zone, numbered from the longest.
        private static void AddShorterReaches(List<C3RangeIndicator> ranges, C3RangeIndicator zone,
            ref C3GameplayDefinitionBlob definition, in C3DefinitionResearch research, float meleeReach)
        {
            float shorter = zone.Maximum;
            for (int outline = 1; outline <= C3RangeIndicator.MaximumOutline; outline++)
            {
                float reach = 0f;
                for (byte index = 0; index < definition.WeaponCount; index++)
                {
                    ref C3WeaponMountBlob weapon = ref C3CombatDefinitions.WeaponAtPhysical(ref definition, index);
                    float candidate = weapon.Definition.Value.MaximumRange * research.Weapon(weapon.SourceSlot).RangeFactor;
                    if (candidate < shorter) reach = math.max(reach, candidate);
                }
                if (reach <= meleeReach) return;
                ranges.Add(new C3RangeIndicator(zone.Center, 0f, reach, outline));
                shorter = reach;
            }
        }

        private static bool Same(List<C3RangeIndicator> current, List<C3RangeIndicator> previous)
        {
            if (current.Count != previous.Count) return false;
            for (int index = 0; index < current.Count; index++)
                if (!current[index].Equals(previous[index])) return false;
            return true;
        }

        public void Dispose()
        {
            if (!client.World.IsCreated) return;
            selected.Dispose();
            catalogs.Dispose();
        }
    }
}
