// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Navigation
{
    // One step of unit locomotion held to terrain the unit can enter. A turn
    // advances along the model's facing, which can leave a passable path, so
    // the step's displacement is clamped and a hull turning off a coast
    // slides along it. Authority clamps against its obstacles; a movement
    // key's evaluation, on the server and on replicas alike, against the
    // static map, which both sides hold identically.
    public static class C3UnitTerrainStep
    {
        public static C3UnitStep Step<TPath>(
            ref float3 position,
            ref quaternion rotation,
            ref TPath path,
            ref int cursor,
            ref bool detour,
            float2 detourPosition,
            float2 targetDirection,
            bool squadCell,
            in C3UnitLocomotion locomotion,
            float deltaTime,
            bool clamp,
            BlobAssetReference<C3NavigationMapBlob> map,
            in C3NavigationDynamicTags dynamicTags,
            C3NavigationTraversalProfile profile)
            where TPath : struct, IC3UnitPath
        {
            return clamp
                ? C3UnitKinematics.Step(ref position, ref rotation, ref path, ref cursor, ref detour,
                    detourPosition, targetDirection, squadCell, locomotion, deltaTime,
                    new TerrainConstraint { Map = map, DynamicTags = dynamicTags, Profile = profile })
                : C3UnitKinematics.Step(ref position, ref rotation, ref path, ref cursor, ref detour,
                    detourPosition, targetDirection, squadCell, locomotion, deltaTime);
        }

        private struct TerrainConstraint : IC3UnitStepConstraint
        {
            public BlobAssetReference<C3NavigationMapBlob> Map;
            public C3NavigationDynamicTags DynamicTags;
            public C3NavigationTraversalProfile Profile;

            public float2 Clamp(float2 start, float2 destination)
            {
                // Let a unit already in an impassable cell recover its footing.
                ref C3NavigationMapBlob map = ref Map.Value;
                if (!C3NavigationMapQueries.TryWorldToCell(ref map, new float3(start.x, 0f, start.y), out var cell) ||
                    C3NavigationMapQueries.IsBlocked(ref map, DynamicTags, cell, Profile))
                    return destination;

                // A correction can cross a cell boundary even within the push epsilon.
                return C3NavigationMapQueries.CanPush(ref map, DynamicTags, start, destination, Profile)
                    ? destination
                    : start + C3NavigationMapQueries.ClampPush(ref map, DynamicTags, start, destination - start, Profile);
            }
        }
    }
}
