// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using C3Navigation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3World
{
    internal sealed partial class C3ObjectEditAuthority
    {
        private static C3ConstructionDefinition? WallFamily(C3WorldCatalogs catalogs, in C3EditedObject item)
        {
            var id = new C3NationUnitId(item.Country, item.Sid);
            return catalogs.Construction.TryGetWallFamily(id, out var definition) ? definition : null;
        }

        private static IEnumerable<int2> WallCells(C3EditedObject item)
        {
            int2 cell = C3WallLayout.WallCellAt(item.Position);
            yield return cell;
            if (item.Wall is not { Sprite: >= C3WallLayout.GateSpriteFirst } gate) yield break;
            int straight = gate.Sprite switch { 14 => 2, 15 => 0, 16 => 1, 17 => 3, _ => throw new ArgumentOutOfRangeException() };
            int2 step = C3WallLayout.StraightDelta(straight);
            yield return cell - step;
            yield return cell + step;
        }

        private static List<(ulong Id, C3EditedObject Item)> Walls(EntityManager entities, WorldBootstrap bootstrap)
        {
            var result = new List<(ulong, C3EditedObject)>();
            using EntityQuery query = entities.CreateEntityQuery(typeof(C3WallPiece), typeof(LocalTransform), typeof(WorldEntityIdentity));
            using NativeArray<Entity> all = query.ToEntityArray(Allocator.Temp);
            foreach ((Entity entity, C3EditedObject item) in Capture(entities, bootstrap, all.ToArray()))
                result.Add((entities.GetComponentData<WorldEntityIdentity>(entity).Id.Value, item));
            return result;
        }

        // Refuse a wall overlap before taking anything. A gate reserves the
        // three wall cells its door replaced, even while that door is open.
        private static bool WallPositionsFit(EntityManager entities, WorldBootstrap bootstrap, in C3ObjectEdit edit)
        {
            if (edit.Kind is not (C3ObjectEditKind.Place or C3ObjectEditKind.Move)) return true;
            if (edit.Kind == C3ObjectEditKind.Place && !edit.Objects.Any(item => item.Wall.HasValue)) return true;
            var walls = Walls(entities, bootstrap);
            var removed = edit.Kind == C3ObjectEditKind.Move ? new HashSet<ulong>(edit.Ids) : new HashSet<ulong>();
            if (edit.Kind == C3ObjectEditKind.Move && !walls.Any(wall => removed.Contains(wall.Id))) return true;
            float2 offset = edit.Offset;
            float turn = edit.Turn;
            float2? pivot = edit.Pivot;
            float2 Moved(float2 position) => offset + (pivot is { } centre
                ? centre + math.rotate(quaternion.RotateY(math.radians(turn)), new float3(position.x - centre.x, 0f, position.y - centre.y)).xz
                : position);
            IEnumerable<C3EditedObject> proposed = edit.Kind == C3ObjectEditKind.Place ? edit.Objects :
                walls.Where(wall => removed.Contains(wall.Id)).Select(wall => wall.Item.At(
                    C3WallLayout.UnityCenter(C3WallLayout.WallCellAt(Moved(wall.Item.Position))), wall.Item.Yaw));
            var occupied = new HashSet<int2>();
            foreach (var wall in walls)
                if (!removed.Contains(wall.Id)) foreach (int2 cell in WallCells(wall.Item)) occupied.Add(cell);
            float2 half = new float2(bootstrap.Blueprint.Terrain.Width, bootstrap.Blueprint.Terrain.Height) * .5f;
            foreach (C3EditedObject item in proposed)
                if (item.Wall is { } piece)
                {
                    C3ConstructionDefinition? family = WallFamily(bootstrap.Catalogs, item);
                    if (family?.Wall == null || !Participates(bootstrap, item.Owner) ||
                        !bootstrap.Catalogs.NationUnits.TryGet(new C3NationUnitId(item.Country, item.Sid), out var definition) ||
                        definition.Definition.Gate != (piece.Sprite >= C3WallLayout.GateSpriteFirst) ||
                        !family.Wall.Pieces.Any(known => known.Sprite == piece.Sprite)) return false;
                    foreach (int2 cell in WallCells(item))
                        if (math.any(math.abs(C3WallLayout.UnityCenter(cell)) > half) || !occupied.Add(cell)) return false;
                }
            return true;
        }

        // Each straight wall piece that the game would turn into a gate
        // (C3WallAuthority.TryFindGate: its two neighbours on its line, no
        // other wall near) gives way, with them, to the gate at its spot,
        // turned as building one turns it (C3WallAuthority.TryConvertToGate);
        // a piece whose neighbour an earlier gate took stays, as the original's
        // would; free, as every edit is, and one undo entry.
        private Entry GateEdit(EntityManager entities, WorldBootstrap bootstrap, IReadOnlyList<ulong> ids)
        {
            var taken = new List<ulong>();
            var gates = new List<C3EditedObject>();
            foreach ((Entity center, C3EditedObject item) in Capture(entities, bootstrap,
                         Targets(entities, ids, true, new Dictionary<ulong, Entity>())))
            {
                if (!C3WallAuthority.TryFindGate(entities, center, out Entity previous, out Entity next, out int sprite) ||
                    new[] { previous, center, next }.Any(piece => taken.Contains(Id(entities, piece))) ||
                    !bootstrap.Catalogs.Construction.TryGetDefinition(new C3NationUnitId(item.Country, item.Sid),
                        out C3ConstructionDefinition? wall) || wall.Wall == null) continue;
                taken.AddRange(new[] { Id(entities, previous), Id(entities, center), Id(entities, next) });
                float roll = math.radians(-wall.Wall.Piece(sprite).RollAngle);
                gates.Add(new C3EditedObject(item.Owner, wall.Wall.Gate.NationSid.ToString(), wall.Wall.Gate.ObjectSid.ToString(),
                    item.Position, math.degrees(-math.atan2(math.cos(roll), math.sin(roll))), new C3EditedWall((byte)sprite)));
            }
            return PlaceEdit(entities, bootstrap, Remove(entities, bootstrap, taken), gates);
        }

        // moved: where wall pieces moved in place stood and stand, for their
        // neighbours to rejoin.
        private Entry PlaceEdit(EntityManager entities, WorldBootstrap bootstrap,
            (ulong[] Ids, C3EditedObject[] Items, Entity[] Kept) taken, IReadOnlyList<C3EditedObject> requested,
            IEnumerable<C3EditedObject>? moved = null)
        {
            var items = requested.ToList();
            var affected = new HashSet<(PlayerSlotId Owner, C3NationUnitId Family, int2 Cell)>();
            foreach (C3EditedObject item in taken.Items.Concat(requested).Concat(moved ?? Enumerable.Empty<C3EditedObject>()))
                if (item.Wall.HasValue)
                {
                    C3ConstructionDefinition? family = WallFamily(bootstrap.Catalogs, item);
                    if (family == null) continue;
                    foreach (int2 cell in WallCells(item))
                        for (int x = -1; x <= 1; x++)
                            for (int z = -1; z <= 1; z++) affected.Add((item.Owner, family.Id, cell + new int2(x, z)));
                }
            if (affected.Count == 0) return new Entry(taken, Placed(Place(entities, bootstrap, items)));

            // Connectivity is spatial, shared with ordinary wall placement:
            // same owner and wall family, on the original wall raster.
            var occupied = new HashSet<(PlayerSlotId Owner, C3NationUnitId Family, int2 Cell)>();
            var candidates = new List<(ulong Id, C3EditedObject Item, int Requested)>();
            foreach (var wall in Walls(entities, bootstrap)) candidates.Add((wall.Id, wall.Item, -1));
            for (int index = 0; index < items.Count; index++)
                if (items[index].Wall.HasValue) candidates.Add((0, items[index], index));
            foreach (var candidate in candidates)
            {
                C3ConstructionDefinition? family = WallFamily(bootstrap.Catalogs, candidate.Item);
                if (family == null) continue;
                foreach (int2 cell in WallCells(candidate.Item)) occupied.Add((candidate.Item.Owner, family.Id, cell));
            }
            var neighbors = new List<ulong>();
            var sprites = new List<int>();
            foreach (var candidate in candidates)
            {
                C3EditedObject item = candidate.Item;
                if (item.Wall is not { Sprite: < C3WallLayout.GateSpriteFirst } wall) continue;
                int2 cell = C3WallLayout.WallCellAt(item.Position);
                C3ConstructionDefinition? family = WallFamily(bootstrap.Catalogs, item);
                if (family == null || !affected.Contains((item.Owner, family.Id, cell))) continue;
                bool Contains(int2 at) => occupied.Contains((item.Owner, family.Id, at));
                var connected = new List<int2>(8);
                for (int direction = 0; direction < 8; direction++)
                {
                    int2 delta = C3WallLayout.Delta(direction);
                    if (!Contains(cell + delta)) continue;
                    // A right-angle corner already joins its two cardinal
                    // arms; the diagonal across that corner is not a third arm.
                    if (delta.x != 0 && delta.y != 0 &&
                        (Contains(cell + new int2(delta.x, 0)) || Contains(cell + new int2(0, delta.y)))) continue;
                    connected.Add(cell + delta);
                }
                int sprite = wall.Sprite;
                if (connected.Count == 1) sprite = C3WallLayout.Direction(connected[0] - cell) & 3;
                else if (connected.Count == 2)
                {
                    C3WallLayout.CreateSprites(new[] { connected[0], cell, connected[1] }, sprites);
                    sprite = sprites[1];
                }
                else if (connected.Count > 2) sprite = 12;
                if (sprite == wall.Sprite) continue;
                var updated = new C3EditedObject(item.Owner, item.Country, item.Sid, item.Position, item.Yaw,
                    new C3EditedWall((byte)sprite));
                if (candidate.Requested >= 0) items[candidate.Requested] = updated;
                else { neighbors.Add(candidate.Id); items.Add(updated); }
            }
            var replaced = Remove(entities, bootstrap, neighbors);
            var removed = (taken.Ids.Concat(replaced.Ids).ToArray(), taken.Items.Concat(replaced.Items).ToArray(),
                taken.Kept.Concat(replaced.Kept).ToArray());
            ulong[] added = Place(entities, bootstrap, items);
            return new Entry(removed, Placed(added), taken.Ids, added.Take(requested.Count).Where(id => id != 0).ToArray());
        }

        private static Entity MaterializeWall(EntityManager entities, WorldBootstrap bootstrap, EntityQuery sequence,
            in C3EditedObject item,
            C3ConstructionDefinition family, C3WallPieceDefinition piece)
        {
            C3NationUnitId definition = piece.IsGate ? family.Wall!.Gate : family.Id;
            IReadOnlyList<int2> footprint = item.Wall!.Value.Open ? piece.OpenFootprint : piece.Footprint;
            WorldNavigationObstacle? obstacle = footprint.Count == 0 ? null :
                new WorldNavigationObstacle(piece.Priority, C3ConstructionPlacement.NavigationCellSize, footprint);
            float2 position = C3WallLayout.UnityCenter(C3WallLayout.WallCellAt(item.Position));
            var pose = new WorldPose(new float3(position.x,
                C3ObjectPlacementAuthority.Height(entities, C3ObjectMedium.Land, position), position.y),
                quaternion.RotateY(math.radians(item.Yaw)));
            using EntityQuery clocks = entities.CreateEntityQuery(typeof(C3SimulationClock));
            Entity created = C3CanonicalWorldMaterializer.MaterializeEntity(entities, bootstrap.Catalog,
                bootstrap.Catalogs.NationUnits, bootstrap.Catalogs.Construction, bootstrap.Catalogs.Production,
                new BuildingGenesisEntity(C3ObjectSpawner.AllocateId(sequence),
                    bootstrap.Catalog.Resolve(piece.ContentKey), pose, item.Owner,
                    bootstrap.Catalog.Resolve(new DefinitionKey($"c3.country-unit:{definition}")), true, obstacle!, item.Wall.Value.Open),
                bootstrap.Blueprint.Terrain, new C3ServerReplicaStateEncoder(entities), clocks.GetSingleton<C3SimulationClock>().Tick);
            C3EconomyAuthority.Created(entities, created, clocks.GetSingleton<C3SimulationClock>().Tick);
            return created;
        }
    }
}
