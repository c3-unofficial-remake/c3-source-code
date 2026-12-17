// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using C3Navigation;
using C3Objects;
using C3Replication;
using C3Terrain;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3World
{
    // Taken and given back by a move (C3ObjectEditAuthority.Stand).
    internal struct C3MovedInPlace : IComponentData
    {
    }

    internal sealed partial class C3ObjectEditAuthority
    {
        // The ids with every piece of each bridge they touch: a bridge goes whole.
        private static IReadOnlyList<ulong> WholeBridges(EntityManager entities, WorldBootstrap bootstrap, IReadOnlyList<ulong> ids)
        {
            using EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityIdentity>(),
                ComponentType.ReadOnly<WorldContentReference>(), ComponentType.ReadOnly<LocalTransform>());
            using NativeArray<WorldEntityIdentity> found = query.ToComponentDataArray<WorldEntityIdentity>(Allocator.Temp);
            using NativeArray<WorldContentReference> contents = query.ToComponentDataArray<WorldContentReference>(Allocator.Temp);
            using NativeArray<LocalTransform> poses = query.ToComponentDataArray<LocalTransform>(Allocator.Temp);
            var pieces = new List<(ulong Id, float2 Position, float Yaw)>();
            for (int index = 0; index < found.Length; index++)
                if (bootstrap.Catalogs.Rules.Bridge.IsPiece(bootstrap.Catalog.Content(contents[index].Id).Value.Split('/')[^1]))
                {
                    float3 forward = math.mul(poses[index].Rotation, new float3(0f, 0f, 1f));
                    pieces.Add((found[index].Id.Value, poses[index].Position.xz, math.degrees(math.atan2(forward.x, forward.z))));
                }
            if (!pieces.Any(piece => ids.Contains(piece.Id))) return ids;
            int[] bridge = C3Bridge.Bridges(bootstrap.Catalogs.Rules.Bridge, pieces.Select(piece => (piece.Position, piece.Yaw)).ToList());
            var touched = new HashSet<int>(pieces.Select((piece, index) => (piece, index))
                .Where(pair => ids.Contains(pair.piece.Id)).Select(pair => bridge[pair.index]));
            return ids.Concat(pieces.Where((_, index) => touched.Contains(bridge[index])).Select(piece => piece.Id))
                .Distinct().ToList();
        }

        internal struct Move
        {
            public ulong Id;
            public LocalTransform From;
            public LocalTransform To;
        }

        // Moves the objects where placing them there would stand them, each
        // keeping its id and state: a building on the construction grid, a
        // wall piece on its raster cell (its neighbours rejoin as on a place),
        // a deposit fitted to the ground, with the mines bound to it. One that
        // would leave the map stays. A tree whose gathering the new spot
        // changes is placed anew there, with a new id. With a pivot, the turn
        // carries each around it as well. A dead unit left standing (a sunk
        // ship, a wrecked cannon, a ruin) moves too: the editor selects it.
        private Entry MoveEdit(EntityManager entities, WorldBootstrap bootstrap, IReadOnlyList<ulong> ids, float2 offset,
            float turn, float2? pivot)
        {
            var objects = (C3ObjectCatalog)bootstrap.Catalogs.Objects;
            WorldTerrainBlueprint terrain = bootstrap.Blueprint.Terrain;
            float2 half = new float2(terrain.Width, terrain.Height) * 0.5f;
            var moves = new List<Move>();
            var anew = new List<(ulong Id, C3EditedObject To)>();
            var walls = new List<C3EditedObject>();
            var resourceDeposits = new Dictionary<ulong, Entity>();
            var poses = new Dictionary<Entity, LocalTransform>();
            // Each kind's building and medium, or scenery's resource, asked once.
            var kinds = new Dictionary<(string Country, string Sid), (bool Building, bool Turns, C3ObjectMedium Medium, bool Resource,
                C3ResourceKind? Surface, bool Floats)>();
            foreach ((Entity entity, C3EditedObject item) in Capture(entities, bootstrap, Targets(entities, ids, false, resourceDeposits),
                         dead: true))
            {
                // A bridge stays where it was laid: lay another to have it elsewhere.
                if (item.IsScenery && bootstrap.Catalogs.Rules.Bridge.IsPiece(item.Sid)) continue;
                if (!kinds.TryGetValue((item.Country, item.Sid), out var kind))
                {
                    C3ResourceKind? surface = null;
                    if (!item.IsScenery &&
                        bootstrap.Catalogs.NationUnits.TryGet(new C3NationUnitId(item.Country, item.Sid), out C3NationUnit unit))
                        kind = (unit.Definition.Building, C3ObjectPalette.Turns(bootstrap.Catalogs, unit), unit.Definition.Medium, false, null, false);
                    else kind = (false, false, C3ObjectMedium.Land,
                        item.IsScenery && C3CanonicalWorldImport.IsSceneryResource(objects, item.Sid, out surface), surface,
                        item.IsScenery && objects.Floats(item.Sid));
                    kinds.Add((item.Country, item.Sid), kind);
                }
                // A building turns by the nearest quarter turn, a wall, a gate
                // or one without construction stages not at all (C3ObjectPalette.Turns).
                float2 around = pivot is { } centre
                    ? centre + math.rotate(quaternion.RotateY(math.radians(turn)), new float3(item.Position.x - centre.x, 0f,
                        item.Position.y - centre.y)).xz
                    : item.Position;
                float turned = !kind.Building ? item.Yaw + turn
                    : kind.Turns ? item.Yaw + C3BuildingTurn.Nearest(turn) * 90f : item.Yaw;
                C3EditedObject to = item.At(around + offset, turned);
                if (item.Wall.HasValue) to = to.At(C3WallLayout.UnityCenter(C3WallLayout.WallCellAt(to.Position)), to.Yaw);
                else if (item.IsScenery && objects.Scenery.DepositKind(item.Sid) != 0)
                {
                    depositTerrain ??= new C3DepositTerrain(objects.Assets, C3TerrainSeason.Summer, objects.Scenery);
                    (float2 position, float yaw) = depositTerrain.Align(item.Sid, to.Position, to.Yaw);
                    to = to.At(position, yaw);
                }
                else if (kind.Building) to = to.At(C3ConstructionPlacement.SnapGround(to.Position), to.Yaw);
                if (math.any(math.abs(to.Position) > half)) continue;
                ulong id = Id(entities, entity);
                // A food field has no surface kind: it keeps its growth wherever it stands.
                if (kind.Resource && kind.Surface.HasValue &&
                    C3CanonicalWorldMaterializer.Gatherable(terrain, true, kind.Surface, new float3(to.Position.x, 0f, to.Position.y)) !=
                    entities.HasComponent<C3SurfaceResource>(entity))
                {
                    anew.Add((id, to));
                    continue;
                }
                if (item.Wall.HasValue)
                {
                    walls.Add(item);
                    walls.Add(to);
                }
                LocalTransform from = entities.GetComponentData<LocalTransform>(entity);
                float height = C3ObjectPlacementAuthority.Height(entities, kind.Medium, to.Position,
                    kind.Floats || entities.HasComponent<C3Balloon>(entity));
                quaternion rotation = to.Yaw == item.Yaw ? from.Rotation : quaternion.RotateY(math.radians(to.Yaw));
                var pose = LocalTransform.FromPositionRotationScale(new float3(to.Position.x, height, to.Position.y), rotation,
                    from.Scale);
                moves.Add(new Move { Id = id, From = from, To = pose });
                poses.Add(entity, pose);
            }

            Stand(entities, poses, resourceDeposits);
            Entry placed = PlaceEdit(entities, bootstrap, Remove(entities, bootstrap, anew.ConvertAll(each => each.Id)),
                anew.ConvertAll(each => each.To), walls);
            ulong[] moved = moves.ConvertAll(move => move.Id).ToArray();
            return new Entry((placed.RemovedIds, placed.Removed, placed.Kept), placed.Added, moved.Concat(placed.SelectedBefore).ToArray(),
                moved.Concat(placed.SelectedAfter).ToArray(), moved: moves.ToArray());
        }

        private static float Yaw(quaternion rotation)
        {
            float3 forward = math.mul(rotation, new float3(0f, 0f, 1f));
            return math.degrees(math.atan2(forward.x, forward.z));
        }

        // Undo's and redo's moves: each object with an id back at its pose.
        // Returns the ids it found.
        private static HashSet<ulong> StandBack(EntityManager entities, IEnumerable<(ulong Id, LocalTransform Pose)> moves)
        {
            var wanted = new Dictionary<ulong, LocalTransform>();
            foreach ((ulong id, LocalTransform pose) in moves) wanted[id] = pose;
            if (wanted.Count == 0) return new HashSet<ulong>();
            var resourceDeposits = new Dictionary<ulong, Entity>();
            var poses = new Dictionary<Entity, LocalTransform>();
            foreach (Entity entity in Targets(entities, wanted.Keys.ToList(), false, resourceDeposits))
                if (wanted.TryGetValue(Id(entities, entity), out LocalTransform pose)) poses[entity] = pose;
            Stand(entities, poses, resourceDeposits);
            return new HashSet<ulong>(poses.Keys.Select(entity => Id(entities, entity)));
        }

        // Stands each object at its pose in place, keeping its id and state;
        // what its position decides follows it. Chunk by chunk: an entity's
        // lookup searches its archetype's hundred-odd types.
        private static void Stand(EntityManager entities, Dictionary<Entity, LocalTransform> poses,
            Dictionary<ulong, Entity> resourceDeposits)
        {
            if (poses.Count == 0) return;
            var chunks = new HashSet<ArchetypeChunk>();
            foreach (Entity entity in poses.Keys) chunks.Add(entities.GetChunk(entity));
            EntityTypeHandle entityHandle = entities.GetEntityTypeHandle();
            var transformHandle = entities.GetComponentTypeHandle<LocalTransform>(false);
            var avoidanceHandle = entities.GetComponentTypeHandle<C3UnitAvoidanceState>(false);
            var stallHandle = entities.GetComponentTypeHandle<C3NavigationTerrainStall>(false);
            var collisionHandle = entities.GetComponentTypeHandle<C3UnitCollisionDirty>(false);
            var obstacleHandle = entities.GetComponentTypeHandle<C3NavigationObstacleDirty>(false);
            var obstacleReplicationHandle = entities.GetComponentTypeHandle<C3NavigationObstacleReplication>(false);
            var unitHandle = entities.GetComponentTypeHandle<C3Unit>(true);
            var portHandle = entities.GetComponentTypeHandle<C3PortWaterPoint>(true);
            var mineHandle = entities.GetComponentTypeHandle<C3MineRuntime>(true);
            var buildingHandle = entities.GetComponentTypeHandle<C3Building>(true);
            var turned = new List<(Entity Building, int By)>();
            BufferTypeHandle<C3OrderRequest> orderHandle = entities.GetBufferTypeHandle<C3OrderRequest>(false);
            using var statics = new NativeList<Entity>(Allocator.Temp);
            using var ports = new NativeList<Entity>(Allocator.Temp);
            var mines = new List<Entity>();
            foreach (ArchetypeChunk chunk in chunks)
            {
                NativeArray<Entity> chunkEntities = chunk.GetNativeArray(entityHandle);
                Span<LocalTransform> transforms = chunk.GetNativeArray(ref transformHandle).AsSpan();
                bool avoids = chunk.Has(ref avoidanceHandle), stalls = chunk.Has(ref stallHandle);
                Span<C3UnitAvoidanceState> avoidance = avoids ? chunk.GetNativeArray(ref avoidanceHandle).AsSpan() : default;
                Span<C3NavigationTerrainStall> stall = stalls ? chunk.GetNativeArray(ref stallHandle).AsSpan() : default;
                bool collides = chunk.Has(ref collisionHandle), obstructs = chunk.Has(ref obstacleHandle);
                bool replicatesObstacle = chunk.Has(ref obstacleReplicationHandle), orders = chunk.Has(ref orderHandle);
                BufferAccessor<C3OrderRequest> requests = orders ? chunk.GetBufferAccessor(ref orderHandle) : default;
                bool unit = chunk.Has(ref unitHandle), port = chunk.Has(ref portHandle), mine = chunk.Has(ref mineHandle);
                bool building = chunk.Has(ref buildingHandle);
                for (int slot = 0; slot < chunk.Count; slot++)
                {
                    Entity entity = chunkEntities[slot];
                    if (!poses.TryGetValue(entity, out LocalTransform pose)) continue;
                    // A building turned, by a move or its undo, turns its cells with it.
                    if (building && obstructs && Yaw(pose.Rotation) - Yaw(transforms[slot].Rotation) is var by &&
                        C3BuildingTurn.Nearest(by) is var quarters and not 0)
                        turned.Add((entity, quarters));
                    transforms[slot] = pose;
                    if (avoids) avoidance[slot] = C3UnitEntityComponents.Avoidance(pose);
                    if (stalls) stall[slot].PreviousPosition = pose.Position.xz;
                    if (collides) chunk.SetComponentEnabled(ref collisionHandle, slot, true);
                    // Its obstacle restamps where it now stands.
                    if (obstructs) chunk.SetComponentEnabled(ref obstacleHandle, slot, true);
                    if (replicatesObstacle) chunk.SetComponentEnabled(ref obstacleReplicationHandle, slot, true);
                    // It stops, as one placed there stands.
                    if (orders) requests[slot].Add(new C3OrderRequest { Kind = C3OrderRequestKind.Clear });
                    if (!unit) statics.Add(entity);
                    // A port finds its water point again.
                    if (port) ports.Add(entity);
                    if (mine) mines.Add(entity);
                }
            }
            entities.RemoveComponent<C3PortWaterPoint>(ports.AsArray());
            foreach ((Entity turning, int by) in turned)
            {
                foreach (ref C3NavigationObstacleCell cell in entities.GetBuffer<C3NavigationObstacleCell>(turning).AsNativeArray().AsSpan())
                    cell.Offset = C3BuildingTurn.Turn(cell.Offset, by);
                int quarters = (C3BuildingTurn.Of(entities, turning) + by) & 3;
                if (quarters == 0) entities.RemoveComponent<C3BuildingTurn>(turning);
                else if (entities.HasComponent<C3BuildingTurn>(turning))
                    entities.SetComponentData(turning, new C3BuildingTurn { Quarters = (byte)quarters });
                else entities.AddComponentData(turning, new C3BuildingTurn { Quarters = (byte)quarters });
            }

            var replication = entities.World.GetExistingSystemManaged<C3ServerReplicationSystem>();
            // A mine takes the deposit where it now stands, unless its own moved with it.
            foreach (Entity mine in mines)
            {
                if (!entities.HasComponent<C3ConstructionSite>(mine) ||
                    resourceDeposits.TryGetValue(entities.GetComponentData<C3ConstructionSite>(mine).BoundDepositEntityId,
                        out Entity own) && poses.ContainsKey(own)) continue;
                Entity left = Unbind(entities, mine, resourceDeposits);
                C3ConstructionSite site = entities.GetComponentData<C3ConstructionSite>(mine);
                site.BoundDepositEntityId = 0;
                entities.SetComponentData(mine, site);
                C3CanonicalWorldMaterializer.BindExistingMineDeposits(entities,
                    C3WorldCatalogAccess.Get(entities).Construction.Placement.DepositClearance, mine);
                if (left != Entity.Null) replication?.Respawn(left);
                if (resourceDeposits.TryGetValue(entities.GetComponentData<C3ConstructionSite>(mine).BoundDepositEntityId,
                        out Entity taken)) replication?.Respawn(taken);
            }

            // A move is no structural change, yet the position indexes of
            // scenery and buildings (construction's decor and resources,
            // gathering, mills, deliveries) rebuild only on one: a tag taken
            // and given back marks their chunks.
            entities.AddComponent<C3MovedInPlace>(statics.AsArray());
            entities.RemoveComponent<C3MovedInPlace>(statics.AsArray());
            if (replication != null)
                foreach (Entity entity in poses.Keys) replication.Respawn(entity);
        }
    }
}
