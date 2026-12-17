// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3Navigation;
using C3Objects;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3World
{
    // Creates complete objects without economy or builder requirements. The caller owns authorization.
    internal static class C3ObjectPlacementAuthority
    {
        internal static Entity MaterializeBalloon(EntityManager entities, ContentId content, in C3EditedObject item)
        {
            using EntityQuery clock = entities.CreateEntityQuery(typeof(C3SimulationClock));
            float height = Height(entities, C3ObjectMedium.Land, item.Position, floats: true);
            var pose = LocalTransform.FromPositionRotation(new float3(item.Position.x, height, item.Position.y),
                quaternion.RotateY(math.radians(item.Yaw)));
            return C3BalloonLaunch.Create(entities, content, item.Owner, pose, C3Balloon.PlacedAt(clock.GetSingleton<C3SimulationClock>().Tick));
        }

        // Places one object at each requested position. A batch answers with
        // its first placed object, and each position that does not fit is
        // skipped; the queries and the scan of existing objects are shared.
        // placed collects every object it placed, for the editor's undo.
        internal static C3ObjectPlacementReply Place(EntityManager entities, WorldBootstrap bootstrap,
            in C3ObjectPlacement request, List<ulong>? placed = null)
        {
            entities.CompleteAllTrackedJobs();
            C3WorldCatalogs catalogs = bootstrap.Catalogs;
            if (request.Definition.IsValid && request.Definition.Equals(C3ObjectPalette.Balloon(catalogs)) &&
                bootstrap.Catalog.TryResolve(new ContentKey(catalogs.Rules.Balloon.Content), out ContentId balloon))
                return PlaceBalloons(entities, balloon, request, placed);

            if (!catalogs.NationUnits.TryGet(request.Definition, out var definition) ||
                !C3ObjectPalette.Contains(catalogs, definition))
                return new C3ObjectPlacementReply(C3ObjectPlacementResult.InvalidDefinition);
            int capacity = C3Rules.ObjectCapacity(entities);
            if (capacity == 0) return new C3ObjectPlacementReply(C3ObjectPlacementResult.Capacity);

            string sid = definition.Id.ObjectSid.ToString();
            var objectCatalog = (C3ObjectCatalog)catalogs.Objects;
            WorldNavigationObstacle? obstacle = definition.Definition.Building
                ? C3CanonicalWorldImport.ImportNavigationObstacle(objectCatalog.ResolveBuildingNavigationMask(sid)) : null;
            // A mine needs a resource deposit to build on; it keeps the plain
            // collision check below.
            C3ConstructionPlacementSystem? groundRules =
                definition.Definition.Building && catalogs.Construction.TryGetDefinition(definition.Id, out var construction) &&
                construction.PlacementKind != C3ConstructionPlacementKind.ResourceDeposit
                    ? entities.World.GetExistingSystemManaged<C3ConstructionPlacementSystem>() : null;
            using EntityQuery mapQuery = entities.CreateEntityQuery(typeof(C3NavigationMap));
            var map = mapQuery.GetSingleton<C3NavigationMap>();
            var dynamicTags = entities.World.GetExistingSystemManaged<C3NavigationObstacleSystem>().DynamicTags;
            var profile = definition.Definition.Medium == C3ObjectMedium.Water
                ? C3NavigationTraversalProfiles.Water : C3NavigationTraversalProfiles.Land;
            float cellSize = map.Blob.Value.CellSize;
            float halfCell = cellSize * 0.5f;
            float facing = C3ObjectPalette.Facing(catalogs, definition, request.Facing);
            int quarters = C3ObjectPalette.Turns(catalogs, definition) ? C3BuildingTurn.Nearest(facing) : 0;
            IReadOnlyList<int2>? footprint = obstacle == null ? null : C3BuildingTurn.Turn(obstacle.CellOffsets, quarters);
            // A unit needs only an open cell to stand on: collision resolution
            // parts overlapping units. A building's cells must clear unit bodies,
            // which do not stamp navigation, and building stamps, including ones
            // queued in this update.
            // One pass keeps the living objects within reach of the batch: a
            // body or a stamp further out cannot touch any of its positions.
            const float Reach = 24f;
            float2 low = float.MaxValue, high = float.MinValue;
            foreach (float2 requested in request.Positions)
            {
                low = math.min(low, requested);
                high = math.max(high, requested);
            }
            low -= Reach;
            high += Reach;
            // Their bodies, bucketed by cell, and the map cells their stamps
            // cover, so each position checks what stands near it instead of
            // every object in reach.
            var bodies = new C3PlacementBodies();
            var stamped = new HashSet<int2>();
            if (obstacle != null)
            {
                using EntityQuery bodyQuery = entities.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityIdentity>(),
                    ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<C3UnitCollisionBody>());
                var transformType = entities.GetComponentTypeHandle<LocalTransform>(true);
                var bodyType = entities.GetComponentTypeHandle<C3UnitCollisionBody>(true);
                var lifeType = entities.GetComponentTypeHandle<C3LifeState>(true);
                using (NativeArray<ArchetypeChunk> chunks = bodyQuery.ToArchetypeChunkArray(Allocator.Temp))
                    foreach (ArchetypeChunk chunk in chunks)
                    {
                        NativeArray<LocalTransform> transforms = chunk.GetNativeArray(ref transformType);
                        NativeArray<C3UnitCollisionBody> collision = chunk.GetNativeArray(ref bodyType);
                        NativeArray<C3LifeState> lives = chunk.Has(ref lifeType) ? chunk.GetNativeArray(ref lifeType) : default;
                        for (int index = 0; index < chunk.Count; index++)
                        {
                            if (lives.IsCreated && !lives[index].IsAlive) continue;
                            float2 at = transforms[index].Position.xz;
                            if (math.all(at >= low) && math.all(at <= high)) bodies.Add(at, collision[index].Radius);
                        }
                    }
                using EntityQuery stampQuery = entities.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityIdentity>(),
                    ComponentType.ReadOnly<LocalTransform>(), ComponentType.ReadOnly<C3NavigationObstacleCell>());
                using (NativeArray<Entity> stamps = stampQuery.ToEntityArray(Allocator.Temp))
                    foreach (Entity entity in stamps)
                    {
                        if (entities.HasComponent<C3LifeState>(entity) && !entities.GetComponentData<C3LifeState>(entity).IsAlive) continue;
                        float2 at = entities.GetComponentData<LocalTransform>(entity).Position.xz;
                        if (math.all(at >= low) && math.all(at <= high)) Stamp(entity, at);
                    }
            }
            var cells = new List<float2>();
            var footprintCells = new HashSet<int2>();

            float2[] positions = request.Positions;
            if (definition.Definition.Building)
            {
                positions = new float2[request.Positions.Length];
                for (int index = 0; index < positions.Length; index++)
                    positions[index] = C3ConstructionPlacement.SnapGround(request.Positions[index]);
            }
            bool[]? ground = groundRules?.ValidateGround(definition.Id, positions, quarters);
            var reply = new C3ObjectPlacementReply(C3ObjectPlacementResult.Blocked);
            for (int index = 0; index < positions.Length; index++)
            {
                if (capacity == 0) break;
                float2 position = positions[index];
                if (ground != null && !ground[index]) continue;
                if (!Fits(position)) continue;

                Entity created = Materialize(entities, bootstrap, definition, request.Side, position, facing, obstacle);
                ulong id = entities.GetComponentData<WorldEntityIdentity>(created).Id.Value;
                placed?.Add(id);
                if (obstacle != null) Occupy(created);
                capacity--;
                if (reply.Result != C3ObjectPlacementResult.Placed)
                    reply = new C3ObjectPlacementReply(C3ObjectPlacementResult.Placed, id);
            }
            return reply;

            bool Fits(float2 position)
            {
                cells.Clear();
                footprintCells.Clear();
                float2 minimum = position;
                float2 maximum = position;
                if (obstacle == null)
                    cells.Add(position);
                else
                    foreach (int2 offset in footprint!)
                    {
                        float2 point = position + new float2(offset.x, -offset.y) * obstacle.CellSize;
                        cells.Add(point);
                        footprintCells.Add((int2)math.floor(point / cellSize));
                        minimum = math.min(minimum, point - halfCell);
                        maximum = math.max(maximum, point + halfCell);
                    }
                foreach (float2 point in cells)
                {
                    if (!C3NavigationMapQueries.TryWorldToCell(ref map.Blob.Value, new float3(point.x, 0, point.y), out var cell) ||
                        C3NavigationMapQueries.IsBlocked(ref map.Blob.Value, dynamicTags, cell, profile))
                        return false;
                }
                if (obstacle == null) return true;

                foreach (int2 cell in footprintCells)
                    if (stamped.Contains(cell)) return false;
                return !bodies.Touch(minimum, maximum, cells, halfCell);
            }

            void Occupy(Entity entity)
            {
                float2 at = entities.GetComponentData<LocalTransform>(entity).Position.xz;
                if (entities.HasComponent<C3UnitCollisionBody>(entity))
                    bodies.Add(at, entities.GetComponentData<C3UnitCollisionBody>(entity).Radius);
                if (entities.HasBuffer<C3NavigationObstacleCell>(entity)) Stamp(entity, at);
            }

            void Stamp(Entity entity, float2 at)
            {
                if (!C3NavigationMapQueries.TryWorldToCell(ref map.Blob.Value, new float3(at.x, 0, at.y), out var anchor))
                    return;
                float2 center = C3NavigationMapQueries.CellToWorld(ref map.Blob.Value, anchor).xz;
                foreach (var offset in entities.GetBuffer<C3NavigationObstacleCell>(entity, true))
                    stamped.Add((int2)math.floor((center + new float2(offset.Offset.x, -offset.Offset.y) * cellSize) / cellSize));
            }
        }

        private static C3ObjectPlacementReply PlaceBalloons(EntityManager entities, ContentId content,
            in C3ObjectPlacement request, List<ulong>? placed)
        {
            int capacity = C3Rules.ObjectCapacity(entities);
            if (capacity == 0) return new C3ObjectPlacementReply(C3ObjectPlacementResult.Capacity);
            // Manual balloons are visual objects outside economy counts, but
            // repeated placements still share the remaining object budget.
            using (EntityQuery balloons = entities.CreateEntityQuery(ComponentType.ReadOnly<C3Balloon>()))
            using (NativeArray<C3Balloon> existing = balloons.ToComponentDataArray<C3Balloon>(Allocator.Temp))
                foreach (C3Balloon balloon in existing)
                    if (balloon.Placed) capacity--;
            if (capacity <= 0) return new C3ObjectPlacementReply(C3ObjectPlacementResult.Capacity);
            ulong first = 0;
            for (int index = 0; index < math.min(capacity, request.Positions.Length); index++)
            {
                var item = new C3EditedObject(request.Side, request.Definition.NationSid.ToString(),
                    request.Definition.ObjectSid.ToString(), request.Positions[index], request.Facing);
                Entity balloon = MaterializeBalloon(entities, content, item);
                ulong id = entities.GetComponentData<WorldEntityIdentity>(balloon).Id.Value;
                if (index == 0) first = id;
                placed?.Add(id);
            }
            return new C3ObjectPlacementReply(C3ObjectPlacementResult.Placed, first);
        }

        // A complete unit or building of side's at position, on the ground or
        // the water, with no placement rule; obstacle: the building's, unturned.
        internal static Entity Materialize(EntityManager entities, WorldBootstrap bootstrap, C3NationUnit definition,
            PlayerSlotId side, float2 position, float facing, WorldNavigationObstacle? obstacle) =>
            Materialize(entities, bootstrap, definition, side, new[] { (position, facing) }, obstacle)[0];

        // Several of one definition and side: the first made whole, the
        // rest copies of it (C3CanonicalWorldMaterializer.MaterializeCopies).
        internal static Entity[] Materialize(EntityManager entities, WorldBootstrap bootstrap, C3NationUnit definition,
            PlayerSlotId side, IReadOnlyList<(float2 Position, float Facing)> poses, WorldNavigationObstacle? obstacle)
        {
            C3WorldCatalogs catalogs = bootstrap.Catalogs;
            using EntityQuery clock = entities.CreateEntityQuery(typeof(C3SimulationClock));
            using EntityQuery terrainQuery = entities.CreateEntityQuery(typeof(C3CombatTerrain));
            using EntityQuery sequence = C3ObjectSpawner.IdSequence(entities);
            ulong tick = clock.GetSingleton<C3SimulationClock>().Tick;
            var content = bootstrap.Catalog.Resolve(new ContentKey($"c3.object:{definition.Id}"));
            var key = bootstrap.Catalog.Resolve(new DefinitionKey($"c3.country-unit:{definition.Id}"));
            WorldUnitLocomotion? locomotion = obstacle == null
                ? C3CanonicalWorldImport.ImportLocomotion(definition.Definition.UnitMotion!.Value) : null;
            WorldUnitCollision? collision = obstacle == null
                ? C3CanonicalWorldImport.ImportCollision(((C3ObjectCatalog)catalogs.Objects)
                    .ResolveUnitCollision(definition.Id.ObjectSid.ToString())) : null;
            ref C3CombatTerrainBlob ground = ref terrainQuery.GetSingleton<C3CombatTerrain>().Blob.Value;
            using EntityQuery navigationQuery = entities.CreateEntityQuery(typeof(C3NavigationMap));
            ref C3NavigationMapBlob walkways = ref navigationQuery.GetSingleton<C3NavigationMap>().Blob.Value;
            var declarations = new GenesisEntityDeclaration[poses.Count];
            // A building that turns turns its cells by its facing.
            var quarters = new int[poses.Count];
            bool turns = C3ObjectPalette.Turns(catalogs, definition);
            for (int index = 0; index < declarations.Length; index++)
            {
                if (turns) quarters[index] = C3BuildingTurn.Nearest(poses[index].Facing);
                float2 position = poses[index].Position;
                if (definition.Definition.Building) position = C3ConstructionPlacement.SnapGround(position);
                float height = definition.Definition.Medium == C3ObjectMedium.Water
                    ? ground.ShipHeight(position) : C3ConstructionPlacement.GroundHeight(ref ground, ref walkways, position);
                var pose = new WorldPose(new float3(position.x, height, position.y),
                    quaternion.RotateY(math.radians(poses[index].Facing)));
                WorldEntityId id = C3ObjectSpawner.AllocateId(sequence);
                declarations[index] = obstacle != null
                    ? new BuildingGenesisEntity(id, content, pose, side, key, true, quarters[index] == 0 ? obstacle
                        : new WorldNavigationObstacle(obstacle.Priority, obstacle.CellSize,
                            C3BuildingTurn.Turn(obstacle.CellOffsets, quarters[index])))
                    : new UnitGenesisEntity(id, content, pose, side, key, true,
                        definition.Definition.Medium == C3ObjectMedium.Water ? WorldUnitTraversal.Water : WorldUnitTraversal.Land,
                        locomotion, collision);
            }

            Entity[] placed = MaterializeAlike(entities, bootstrap, declarations, tick);
            for (int index = 0; index < placed.Length; index++)
            {
                if (quarters[index] != 0)
                    entities.AddComponentData(placed[index], new C3BuildingTurn { Quarters = (byte)quarters[index] });
                // Copies take the first one's cells (MaterializeCopies).
                if (quarters[index] == quarters[0]) continue;
                DynamicBuffer<C3NavigationObstacleCell> cells = entities.GetBuffer<C3NavigationObstacleCell>(placed[index]);
                cells.Clear();
                foreach (int2 cell in obstacle!.CellOffsets)
                    cells.Add(new C3NavigationObstacleCell { Offset = C3BuildingTurn.Turn(cell, quarters[index]) });
            }
            if (entities.HasComponent<C3MineRuntime>(placed[0]))
                foreach (Entity mine in placed) C3CanonicalWorldMaterializer.BindExistingMineDeposits(entities,
                    C3WorldCatalogAccess.Get(entities).Construction.Placement.DepositClearance, mine);
            C3EconomyAuthority.Created(entities, placed[0], tick, placed.Length);
            return placed;
        }

        // Declarations of one kind: the first made whole, the rest copies
        // of it (C3CanonicalWorldMaterializer.MaterializeCopies).
        internal static Entity[] MaterializeAlike(EntityManager entities, WorldBootstrap bootstrap,
            GenesisEntityDeclaration[] declarations, ulong tick)
        {
            C3WorldCatalogs catalogs = bootstrap.Catalogs;
            var placed = new Entity[declarations.Length];
            placed[0] = C3CanonicalWorldMaterializer.MaterializeEntity(entities, bootstrap.Catalog,
                catalogs.NationUnits, catalogs.Construction, catalogs.Production, declarations[0],
                bootstrap.Blueprint.Terrain, new C3ServerReplicaStateEncoder(entities), tick);
            if (placed.Length == 1) return placed;
            using var copies = new NativeArray<Entity>(placed.Length - 1, Allocator.Temp);
            C3CanonicalWorldMaterializer.MaterializeCopies(entities, placed[0],
                new ArraySegment<GenesisEntityDeclaration>(declarations, 1, copies.Length), copies);
            NativeArray<Entity>.Copy(copies, 0, placed, 1, copies.Length);
            return placed;
        }

        // What floats stands on the water (C3CombatMath.StandHeight); it is
        // never on a bridge, so the walkway and the water never meet here.
        internal static float Height(EntityManager entities, C3ObjectMedium medium, float2 position, bool floats = false)
        {
            using EntityQuery terrainQuery = entities.CreateEntityQuery(typeof(C3CombatTerrain));
            ref C3CombatTerrainBlob terrain = ref terrainQuery.GetSingleton<C3CombatTerrain>().Blob.Value;
            if (medium == C3ObjectMedium.Water) return terrain.ShipHeight(position);
            if (floats)
                return C3CombatMath.StandHeight(ref terrain, position, true);
            using EntityQuery navigationQuery = entities.CreateEntityQuery(typeof(C3NavigationMap));
            return C3ConstructionPlacement.GroundHeight(ref terrain, ref navigationQuery.GetSingleton<C3NavigationMap>().Blob.Value, position);
        }
    }

    // Unit bodies by cell, for the footprints of a placement batch.
    internal sealed class C3PlacementBodies
    {
        private const float CellSize = 2f;
        private readonly Dictionary<long, List<(float2 At, float Radius)>> cells = new();
        private float widest;

        public void Add(float2 at, float radius)
        {
            long key = Key(Cell(at));
            if (!cells.TryGetValue(key, out var bucket)) cells.Add(key, bucket = new List<(float2, float)>());
            bucket.Add((at, radius));
            widest = math.max(widest, radius);
        }

        // Whether a body overlaps one of the footprint's square cells,
        // halfCell from centre to side, all within minimum..maximum. Only a
        // body within its radius of that box can.
        public bool Touch(float2 minimum, float2 maximum, List<float2> footprint, float halfCell)
        {
            int2 first = Cell(minimum - widest), last = Cell(maximum + widest);
            for (int row = first.y; row <= last.y; row++)
                for (int column = first.x; column <= last.x; column++)
                {
                    if (!cells.TryGetValue(Key(new int2(column, row)), out var near)) continue;
                    foreach ((float2 at, float radius) in near)
                    {
                        if (math.distancesq(at, math.clamp(at, minimum, maximum)) >= radius * radius) continue;
                        foreach (float2 point in footprint)
                        {
                            float2 separation = math.max(math.abs(at - point) - halfCell, 0f);
                            if (math.lengthsq(separation) < radius * radius) return true;
                        }
                    }
                }
            return false;
        }

        private static int2 Cell(float2 at) => (int2)math.floor(at / CellSize);

        private static long Key(int2 cell) => ((long)cell.x << 32) ^ (uint)cell.y;
    }
}
