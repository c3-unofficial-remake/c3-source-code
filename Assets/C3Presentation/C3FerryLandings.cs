// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using C3Navigation;
using C3Replication;
using C3World;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Presentation
{
    // Ferries sent to a shore each land at their own spot.
    // The client works the spots out and sends each ferry an ordinary
    // landing order; the server knows nothing of it.
    public static class C3FerryLandings
    {
        // Hulls this many collision radii apart: a half beam between them.
        public const float LandingSpacing = 3f;

        // How far along the coast from the target a spot may lie; the first
        // ferry with no spot within it breaks the chain.
        public const float ChainReach = 40f;

        // Each ferry a one-ship move: to its spot, the original's landing
        // there, or to its place behind. True once any is queued, as a
        // fallback order would re-order the ones already sent.
        public static bool Send(PlayerCommandGateway commands, Dictionary<ulong, (float2 Hull, float2 Spot, bool Moors)> landings,
            bool append)
        {
            bool queued = false;
            foreach (var (id, landing) in landings)
                queued |= commands.MoveFormation(new[] { new WorldEntityId(id) }, landing.Moors ? landing.Spot : landing.Hull,
                    math.normalizesafe(landing.Spot - landing.Hull, new float2(0f, 1f)), append) == PlayerCommandSubmissionResult.Queued;
            return queued;
        }

        // Whether a move of these ferries at target is a landing: the one
        // nearest it would lower its ladder there, the landing cursor's rule.
        public static bool IsLanding(EntityManager entityManager, IEnumerable<Entity> ships, float2 target)
        {
            // A ferry lost since it was selected lands nothing.
            Entity nearest = ships.Where(ship => entityManager.Exists(ship) &&
                    (!entityManager.HasComponent<C3LifeState>(ship) || entityManager.GetComponentData<C3LifeState>(ship).IsAlive))
                .OrderBy(ship => math.distancesq(entityManager.GetComponentData<LocalTransform>(ship).Position.xz, target))
                .FirstOrDefault();
            using EntityQuery maps = entityManager.CreateEntityQuery(ComponentType.ReadOnly<C3NavigationMap>());
            // The ground the ladder needs must be in sight, or the answer
            // would tell what fog hides there.
            return nearest != Entity.Null && maps.CalculateEntityCount() == 1 &&
                C3WorldCatalogAccess.CountryUnitOf(entityManager, nearest).Definition.Transport is C3TransportDefinition transport &&
                entityManager.World.GetExistingSystemManaged<C3NavigationObstacleSystem>() is { } obstacles &&
                C3NavigationTopologyQueries.TryGetSnapshot(entityManager, out C3NavigationTopologySnapshot topology) &&
                C3NavigationLanding.WillLand(maps.GetSingleton<C3NavigationMap>().Blob, topology, obstacles.DynamicTags,
                    entityManager.GetComponentData<LocalTransform>(nearest).Position.xz, target, transport.LandingDistance,
                    out float2 ladder) &&
                Fog(entityManager).IsVisible(ladder);
        }

        private static C3ClientFogView Fog(EntityManager entityManager) =>
            entityManager.World.GetExistingSystemManaged<C3ClientFogSystem>()?.View ?? default;

        // Spots on the target's coastline, walked outward from it up to
        // ChainReach, where a lone ferry would moor: its hull where an
        // ordinary landing on the spot ends, in the ferries' water, in sight
        // and LandingSpacing clear of the other hulls. The ferries nearest the
        // target take them; the first left without one breaks the chain, and
        // it and the rest wait unmoored behind the landed hulls (Moors
        // false). Ships and places are matched across the approach, so no
        // two routes cross. Null for no landing, no spot, ferries in more
        // than one water body or no water behind for the waiting ones.
        public static Dictionary<ulong, (float2 Hull, float2 Spot, bool Moors)>? AssignLandings(EntityManager entityManager,
            IEnumerable<Entity> ships, float2 target)
        {
            var ferries = new List<(ulong Id, float2 From)>();
            float spacing = 0f, ladder = float.MaxValue;
            foreach (Entity ship in ships)
            {
                C3GameplayDefinition definition = C3WorldCatalogAccess.CountryUnitOf(entityManager, ship).Definition;
                if (definition.Transport is not C3TransportDefinition transport) continue;
                ferries.Add((entityManager.GetComponentData<WorldEntityIdentity>(ship).Id.Value,
                    entityManager.GetComponentData<LocalTransform>(ship).Position.xz));
                spacing = math.max(spacing, LandingSpacing * (definition.UnitCollision?.Radius ?? 0f));
                ladder = math.min(ladder, transport.LandingDistance);
            }
            C3NavigationObstacleSystem? obstacles = entityManager.World.GetExistingSystemManaged<C3NavigationObstacleSystem>();
            using EntityQuery maps = entityManager.CreateEntityQuery(ComponentType.ReadOnly<C3NavigationMap>());
            if (ferries.Count == 0 || obstacles == null || maps.CalculateEntityCount() != 1 ||
                !IsLanding(entityManager, ships, target) ||
                !C3NavigationTopologyQueries.TryGetSnapshot(entityManager, out C3NavigationTopologySnapshot topology)) return null;
            ref C3NavigationMapBlob map = ref maps.GetSingleton<C3NavigationMap>().Blob.Value;
            C3NavigationDynamicTags dynamicTags = obstacles.DynamicTags;
            var waters = new HashSet<int>();
            if (topology.IsCreated)
                foreach (var ferry in ferries) waters.Add(topology.RegionAt(ref map, new float3(ferry.From.x, 0f, ferry.From.y)));
            if (waters.Count > 1) return null;

            // The server resolves a landing's water by this bounded probe
            // first; its whole-map fallback would cost a frame per spot.
            // A spot fog hides, or the ground its ladder needs, is no spot:
            // the places must not trace a shore the player has not seen.
            C3ClientFogView fog = Fog(entityManager);
            var landings = new List<(float2 Hull, float2 Spot)>();
            foreach (float2 spot in Coastline(ref map, target, ladder))
            {
                if (landings.Count == ferries.Count) break;
                if (!fog.IsVisible(spot) ||
                    !C3NavigationTargetResolution.TryResolve(ref map, dynamicTags, spot,
                        C3NavigationTraversalProfiles.Water, out float2 hull) ||
                    !C3NavigationLanding.Lowers(ref map, dynamicTags, hull, spot, ladder, out float2 lowered) ||
                    !fog.IsVisible(lowered) ||
                    topology.IsCreated && !waters.Contains(topology.RegionAt(ref map, new float3(hull.x, 0f, hull.y))) ||
                    landings.Exists(taken => math.distance(taken.Hull, hull) < spacing)) continue;
                landings.Add((hull, spot));
            }
            if (landings.Count == 0) return null;

            // The waiting ones line up out from the landed hulls, a berth per
            // row, facing the shore.
            ferries.Sort((a, b) => math.distancesq(a.From, target).CompareTo(math.distancesq(b.From, target)));
            var waiting = ferries.GetRange(landings.Count, ferries.Count - landings.Count);
            ferries.RemoveRange(landings.Count, waiting.Count);
            var rows = new List<(float2 Hull, float2 Spot)>();
            for (int index = 0; index < waiting.Count; index++)
            {
                var (landed, spot) = landings[index % landings.Count];
                float2 outward = math.normalizesafe(landed - spot);
                float2 hull = landed + outward * spacing * (1 + index / landings.Count);
                if (!C3NavigationMapQueries.TryWorldToCell(ref map, new float3(hull.x, 0f, hull.y), out C3NavigationCell cell) ||
                    C3NavigationMapQueries.IsBlocked(ref map, dynamicTags, cell, C3NavigationTraversalProfiles.Water) ||
                    topology.IsCreated && !waters.Contains(topology.RegionAt(ref map, new float3(hull.x, 0f, hull.y))))
                    return null;
                rows.Add((hull, hull - outward));
            }

            float2 fleet = default;
            foreach (var ferry in ferries.Concat(waiting)) fleet += ferry.From / (ferries.Count + waiting.Count);
            float2 approach = math.normalizesafe(fleet - target);
            float2 across = new(-approach.y, approach.x);
            var result = new Dictionary<ulong, (float2 Hull, float2 Spot, bool Moors)>();
            void Match(List<(ulong Id, float2 From)> group, List<(float2 Hull, float2 Spot)> places, bool moors)
            {
                group.Sort((a, b) => math.dot(a.From, across).CompareTo(math.dot(b.From, across)));
                places.Sort((a, b) => math.dot(a.Hull, across).CompareTo(math.dot(b.Hull, across)));
                for (int index = 0; index < places.Count; index++) result.Add(group[index].Id, (places[index].Hull, places[index].Spot, moors));
            }
            Match(ferries, landings, true);
            Match(waiting, rows, false);
            return result;
        }

        // The target's coastline, the land cells touching water, nearest
        // first by the walk along it from the coast cell nearest the target
        // (within search), at most ChainReach long. The walk never crosses
        // water.
        private static List<float2> Coastline(ref C3NavigationMapBlob map, float2 target, float search)
        {
            if (!C3NavigationMapQueries.TryWorldToCell(ref map, new float3(target.x, 0f, target.y), out C3NavigationCell centre))
                return new List<float2>();
            float2 origin = C3NavigationMapQueries.CellToWorld(ref map, centre).xz;
            float2 start = default;
            float nearest = float.MaxValue;
            int cells = (int)math.ceil(search / map.CellSize);
            for (int x = -cells; x <= cells; x++)
                for (int z = -cells; z <= cells; z++)
                    if (x * x + z * z < nearest && Coast(ref map, origin + new float2(x, z) * map.CellSize))
                    {
                        nearest = x * x + z * z;
                        start = origin + new float2(x, z) * map.CellSize;
                    }
            if (nearest == float.MaxValue) return new List<float2>();

            var walked = new Dictionary<int2, float> { [int2.zero] = 0f };
            var open = new SortedSet<(float Walk, int X, int Z)> { (0f, 0, 0) };
            while (open.Count > 0)
            {
                var (walk, cx, cz) = open.Min;
                open.Remove(open.Min);
                for (int dx = -1; dx <= 1; dx++)
                    for (int dz = -1; dz <= 1; dz++)
                    {
                        int2 next = new(cx + dx, cz + dz);
                        float step = walk + (dx != 0 && dz != 0 ? math.SQRT2 : 1f) * map.CellSize;
                        if (dx == 0 && dz == 0 || step > ChainReach || !Coast(ref map, start + (float2)next * map.CellSize) ||
                            walked.TryGetValue(next, out float known) && known <= step) continue;
                        if (walked.TryGetValue(next, out known)) open.Remove((known, next.x, next.y));
                        walked[next] = step;
                        open.Add((step, next.x, next.y));
                    }
            }
            float cellSize = map.CellSize;
            return walked.OrderBy(entry => entry.Value).ThenBy(entry => entry.Key.x).ThenBy(entry => entry.Key.y)
                .Select(entry => start + (float2)entry.Key * cellSize).ToList();
        }

        // A land cell touching water or the water's border.
        private static bool Coast(ref C3NavigationMapBlob map, float2 point)
        {
            if (Water(ref map, point)) return false;
            for (int dx = -1; dx <= 1; dx++)
                for (int dz = -1; dz <= 1; dz++)
                    if (Water(ref map, point + new float2(dx, dz) * map.CellSize)) return true;
            return false;
        }

        private static bool Water(ref C3NavigationMapBlob map, float2 point) =>
            C3NavigationMapQueries.TryWorldToCell(ref map, new float3(point.x, 0f, point.y), out C3NavigationCell cell) &&
            C3NavigationMapQueries.GetTag(ref map, cell) is C3NavigationTraversalProfiles.WaterTag or C3NavigationTraversalProfiles.WaterBorderTag;
    }
}
