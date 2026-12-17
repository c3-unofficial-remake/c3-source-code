// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3Objects;
using C3Terrain;
using C3World;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;
using C3Replication;

namespace C3Presentation
{
    // The selection's rally and landing markers. Which selected buildings
    // can rally and which selected units are ferries is taken when the
    // selection changes; each frame reads only those entities, and the
    // markers move only when their points do.
    internal sealed class C3RallyPointController : IDisposable
    {
        private readonly C3ClientSession client;
        private readonly C3GroundProjection ground;
        private readonly C3MoveOrderFeedback feedback;
        private readonly EntityQuery buildings;
        private readonly EntityQuery units;
        private readonly EntityQuery localPlayers;
        private readonly List<Entity> rallyBuildings = new();
        private NativeList<Entity> ferries;
        // Whether the definition at each catalog offset carries passengers.
        private NativeArray<bool> transports;
        private readonly List<Vector3> positions = new();
        private readonly List<Vector2> landingPoints = new();
        private readonly List<Vector3> shownPositions = new();
        private readonly List<Vector2> shownLandingPoints = new();
        private bool shown;

        public C3RallyPointController(C3ClientSession client,
            C3GroundProjection ground, C3MoveOrderFeedback feedback)
        {
            this.client = client;
            this.ground = ground;
            this.feedback = feedback;
            localPlayers = client.World.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3LocalPlayer>());
            buildings = client.World.EntityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3Selected>(), ComponentType.ReadOnly<C3Building>(),
                ComponentType.ReadOnly<C3ConstructionSite>(), ComponentType.ReadOnly<C3LifeState>(),
                ComponentType.ReadOnly<C3Owner>(), ComponentType.ReadOnly<C3NationUnitIndex>(),
                ComponentType.ReadOnly<WorldEntityIdentity>());
            units = client.World.EntityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3Selected>(), ComponentType.ReadOnly<C3ReplicatedUnitActivityStep>(),
                ComponentType.ReadOnly<C3NationUnitIndex>());
            C3NationUnitCatalog definitions =
                C3WorldCatalogAccess.Get(client.World.EntityManager).NationUnits;
            transports = new NativeArray<bool>(definitions.Count, Allocator.Persistent);
            for (int offset = 0; offset < definitions.Count; offset++)
                transports[offset] = definitions.DefinitionAt(offset).Definition.Transport != null;
            ferries = new NativeList<Entity>(Allocator.Persistent);
        }

        public void Update(bool selectionChanged)
        {
            EntityManager entities = client.World.EntityManager;
            if (selectionChanged)
            {
                rallyBuildings.Clear();
                using NativeArray<Entity> selected = buildings.ToEntityArray(Allocator.Temp);
                foreach (Entity building in selected)
                    if (CanRally(entities, building)) rallyBuildings.Add(building);
                ferries.Clear();
                new CollectFerries
                {
                    Entities = entities.GetEntityTypeHandle(),
                    Definitions = entities.GetComponentTypeHandle<C3NationUnitIndex>(true),
                    Transports = transports,
                    Ferries = ferries
                }.Run(units);
            }

            positions.Clear();
            C3CommandPredictionSystem? predictions = client.World.GetExistingSystemManaged<C3CommandPredictionSystem>();
            foreach (Entity building in rallyBuildings)
            {
                if (!entities.Exists(building) || !Shows(entities, building)) continue;
                // This client's own unanswered rally command shows at once;
                // the replicated point takes over once it is the same.
                float2 position;
                if (predictions != null && predictions.TryPredictedRallyPoint(
                        entities.GetComponentData<WorldEntityIdentity>(building).Id.Value, out float2 predicted))
                    position = predicted;
                else if (entities.HasComponent<C3RallyPoint>(building))
                    position = entities.GetComponentData<C3RallyPoint>(building).Position;
                else
                    continue;
                positions.Add(new Vector3(position.x, ground.Height(position.x, position.y), position.y));
            }

            // A moored ferry's rally point is its landing point.
            landingPoints.Clear();
            foreach (Entity ferry in ferries)
            {
                if (!entities.Exists(ferry) || !Shows(entities, ferry)) continue;
                C3ReplicatedUnitActivityStep step = entities.GetComponentData<C3ReplicatedUnitActivityStep>(ferry);
                if (step.Moored != 0) landingPoints.Add(step.LandingPoint);
            }

            if (shown && Same(positions, shownPositions) && Same(landingPoints, shownLandingPoints)) return;
            shown = true;
            shownPositions.Clear();
            shownPositions.AddRange(positions);
            shownLandingPoints.Clear();
            shownLandingPoints.AddRange(landingPoints);
            feedback.ShowRallyPoints(positions);
            feedback.ShowLandingPoints(landingPoints);
        }

        private static bool Same<T>(List<T> current, List<T> previous) where T : IEquatable<T>
        {
            if (current.Count != previous.Count) return false;
            for (int index = 0; index < current.Count; index++)
                if (!current[index].Equals(previous[index])) return false;
            return true;
        }

        // A followed replay player's (their sight) or the interface player's.
        private bool Own(EntityManager entities, Entity entity) =>
            (client.Followed != null
                ? localPlayers.TryGetSingleton(out C3LocalPlayer local) &&
                  local.Sight.Contains(entities.GetComponentData<WorldEntityOwner>(entity).SlotId)
                : entities.GetComponentData<C3Owner>(entity).PlayerIndex == 0) &&
            entities.GetComponentData<C3LifeState>(entity).IsAlive;

        // A spectator or replay viewer is sent every side's rally points and
        // sees each selected one as its owner does.
        private bool Shows(EntityManager entities, Entity entity) =>
            Own(entities, entity) ||
            client.Followed == null && localPlayers.TryGetSingleton(out C3LocalPlayer local) && local.IsSpectator &&
            entities.GetComponentData<C3LifeState>(entity).IsAlive;

        [BurstCompile]
        private struct CollectFerries : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<C3NationUnitIndex> Definitions;
            [ReadOnly] public NativeArray<bool> Transports;
            public NativeList<Entity> Ferries;

            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                NativeArray<Entity> entities = chunk.GetNativeArray(Entities);
                NativeArray<C3NationUnitIndex> definitions = chunk.GetNativeArray(ref Definitions);
                var selected = new ChunkEntityEnumerator(useEnabledMask, chunkEnabledMask, chunk.Count);
                while (selected.NextEntityIndex(out int index))
                {
                    C3NationUnitIndex definition = definitions[index];
                    if (definition.IsResolved && Transports[definition.BlobArrayIndex - 1])
                        Ferries.Add(entities[index]);
                }
            }
        }

        public bool TrySetSelectedRallyPoints(Vector3 point)
        {
            EntityManager entities = client.World.EntityManager;
            using NativeArray<Entity> selected = buildings.ToEntityArray(Allocator.Temp);
            var orders = new List<(WorldEntityId Host, int Amount)>();
            foreach (Entity building in selected)
                if (Own(entities, building) && CanRally(entities, building))
                    orders.Add((entities.GetComponentData<WorldEntityIdentity>(building).Id, 0));
            return orders.Count != 0 && client.Commands.SubmitProduction(orders, C3ProductionCommandKind.SetRallyPoint,
                rallyPoint: new Unity.Mathematics.float2(point.x, point.z)) == PlayerCommandSubmissionResult.Queued;
        }

        private static bool CanRally(EntityManager entities, Entity building)
        {
            C3NationUnitId id = C3WorldCatalogAccess.IdOf(entities, building);
            return C3WorldCatalogAccess.Get(entities).NationUnits.TryGet(id, out var definition) &&
                definition.Definition.CanSetRally;
        }

        public void Dispose()
        {
            buildings.Dispose();
            units.Dispose();
            ferries.Dispose();
            transports.Dispose();
        }
    }
}
