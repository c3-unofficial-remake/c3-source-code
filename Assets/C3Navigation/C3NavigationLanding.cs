// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Entities;
using Unity.Mathematics;

namespace C3Navigation
{
    // Whether a ship sent at a point lowers its ladder there: the
    // authority's land order and the cursor that announces it share it.
    public static class C3NavigationLanding
    {
        // A landing point: inside the map on plain land, past the shore band,
        // with no obstacle on it.
        public static bool IsFreeLand(ref C3NavigationMapBlob map, in C3NavigationDynamicTags dynamicTags, float2 point) =>
            C3NavigationMapQueries.TryWorldToCell(ref map, new float3(point.x, 0f, point.y), out C3NavigationCell cell) &&
            dynamicTags.Resolve(cell.Row * map.Width + cell.Column, C3NavigationMapQueries.GetTag(ref map, cell)) == 0;

        // A ship ordered at a point it cannot sail to stops on the water
        // nearest it, facing it, and lands when free land lies its landing
        // distance ahead. Water out of its own region it never reaches. The
        // point counts only on the shore its ladder spans: within the landing
        // distance of the mooring cell's centre, plus half a cell for where
        // in that cell the hull stops. The authority lands farther inland
        // clicks too, at the nearest shore.
        public static bool WillLand(
            BlobAssetReference<C3NavigationMapBlob> map,
            in C3NavigationTopologySnapshot topology,
            in C3NavigationDynamicTags dynamicTags,
            float2 ship,
            float2 target,
            float landingDistance) =>
            WillLand(map, topology, dynamicTags, ship, target, landingDistance, out _);

        // ladder: where the ladder comes down, the free land it needs.
        public static bool WillLand(
            BlobAssetReference<C3NavigationMapBlob> map,
            in C3NavigationTopologySnapshot topology,
            in C3NavigationDynamicTags dynamicTags,
            float2 ship,
            float2 target,
            float landingDistance,
            out float2 ladder)
        {
            ladder = default;
            if (landingDistance <= 0f ||
                !C3NavigationTargetResolution.TryResolveFormationCenter(map, topology, dynamicTags, target,
                    C3NavigationTraversalProfiles.Water, out float2 mooring) ||
                !topology.SameRegion(ref map.Value, new float3(ship.x, 0f, ship.y), new float3(mooring.x, 0f, mooring.y)))
                return false;
            return Lowers(ref map.Value, dynamicTags, mooring, target, landingDistance, out ladder);
        }

        // A ship moored at mooring facing target lowers its ladder: target
        // lies within the ladder's span, as WillLand reads it, and free land
        // lies the landing distance ahead.
        public static bool Lowers(ref C3NavigationMapBlob map, in C3NavigationDynamicTags dynamicTags, float2 mooring,
            float2 target, float landingDistance) =>
            Lowers(ref map, dynamicTags, mooring, target, landingDistance, out _);

        // ladder: where the ladder comes down, the free land it needs.
        public static bool Lowers(ref C3NavigationMapBlob map, in C3NavigationDynamicTags dynamicTags, float2 mooring,
            float2 target, float landingDistance, out float2 ladder)
        {
            ladder = default;
            if (landingDistance <= 0f || math.distancesq(mooring, target) <= 0.000001f ||
                math.distance(mooring, target) > landingDistance + map.CellSize * 0.5f) return false;
            ladder = mooring + math.normalize(target - mooring) * landingDistance;
            return IsFreeLand(ref map, dynamicTags, ladder);
        }
    }
}
