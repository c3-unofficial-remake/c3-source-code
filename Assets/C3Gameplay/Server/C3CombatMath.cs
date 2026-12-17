// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Navigation;
using C3World;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;

namespace C3Gameplay
{
    internal static class C3CombatMath
    {
        public static uint Seed(ulong value)
        {
            value ^= value >> 33;
            value *= 0xff51afd7ed558ccdUL;
            value ^= value >> 33;
            value *= 0xc4ceb9fe1a85ec53UL;
            value ^= value >> 33;
            return (uint)(value ^ (value >> 32));
        }

        public static float UnitFraction(uint seed) =>
            seed / (float)uint.MaxValue;

        // The first authority tick after `tick` at which the unit's own
        // state-machine pass runs: every unit passes once per interval, at a
        // phase its seed fixes.
        public static ulong NextStateMachinePass(ulong tick, uint seed, int intervalMilliseconds)
        {
            ulong interval = (ulong)math.max(1, intervalMilliseconds);
            const ulong ticksPerSecond = C3AuthoredTime.AuthoredFramesPerSecond;
            ulong phase = (ulong)(interval * UnitFraction(seed)) % interval;
            ulong now = tick * 1000 / ticksPerSecond;
            ulong pass = ((now + phase) / interval + 1) * interval - phase;
            return math.max(tick + 1, (pass * ticksPerSecond + 999) / 1000);
        }

        public static float2 Facing(quaternion rotation, float2 fallback)
        {
            float3 forward = math.mul(rotation, new float3(0f, 0f, 1f));
            return math.normalizesafe(forward.xz, fallback);
        }

        public static float HorizontalDistance(float3 source, float3 target) =>
            math.distance(source.xz, target.xz);

        public static bool TrySegmentMeshHit(float3 start, float3 end,
            in LocalTransform transform, ref C3GameplayDefinitionBlob definition, out float progress, int wallSprite = -1,
            float fallbackRadius = 0.5f)
        {
            var testedTriangles = new UnsafeHashSet<int>(64, Allocator.Temp);
            bool hit = TrySegmentMeshHit(start, end, transform, ref definition, out progress, ref testedTriangles,
                wallSprite, fallbackRadius);
            testedTriangles.Dispose();
            return hit;
        }

        // The tested set is scratch the caller reuses across tests.
        public static bool TrySegmentMeshHit(float3 start, float3 end,
            in LocalTransform transform, ref C3GameplayDefinitionBlob definition, out float progress,
            ref UnsafeHashSet<int> testedTriangles, int wallSprite = -1, float fallbackRadius = 0.5f)
        {
            ref BlobArray<float3> triangles = ref definition.HitTriangles;
            ref C3CombatMeshGridBlob grid = ref definition.HitTriangleGrid;
            float3 minimum = definition.HitBoundsMinimum, maximum = definition.HitBoundsMaximum;
            if (wallSprite >= 0 && wallSprite < definition.WallGeometry.Length)
            {
                triangles = ref definition.WallGeometry[wallSprite].Triangles;
                grid = ref definition.WallGeometry[wallSprite].Grid;
                minimum = definition.WallGeometry[wallSprite].HitMinimum;
                maximum = definition.WallGeometry[wallSprite].HitMaximum;
            }
            if (triangles.Length == 0 && !math.any(maximum > minimum))
            {
                float3 segment = end - start;
                float lengthSquared = math.lengthsq(segment);
                progress = lengthSquared <= 0.000001f ? 0f :
                    math.clamp(math.dot(transform.Position - start, segment) / lengthSquared, 0f, 1f);
                return math.distancesq(start + segment * progress, transform.Position) <= fallbackRadius * fallbackRadius;
            }
            quaternion inverse = math.inverse(transform.Rotation);
            float3 localStart = math.rotate(inverse, start - transform.Position) / transform.Scale;
            float3 direction = math.rotate(inverse, end - start) / transform.Scale;
            progress = float.MaxValue;
            if (!TrySegmentBoundsHit(localStart, direction, minimum, maximum, out float boundsProgress, out float boundsExit)) return false;
            if (triangles.Length == 0)
            {
                progress = boundsProgress;
                return true;
            }
            // A triangle spanning several grid cells is tested once.
            testedTriangles.Clear();
            float2 point = localStart.xz + direction.xz * boundsProgress;
            int2 cell = math.clamp((int2)math.floor((point - minimum.xz) / C3CombatMeshGridBlob.CellSize),
                int2.zero, grid.Dimensions - 1);
            int2 step = (int2)math.sign(direction.xz);
            float2 next = new(float.PositiveInfinity);
            float2 delta = new(float.PositiveInfinity);
            for (int axis = 0; axis < 2; axis++)
            {
                if (step[axis] == 0) continue;
                float boundary = minimum.xz[axis] + (cell[axis] + (step[axis] > 0 ? 1 : 0)) * C3CombatMeshGridBlob.CellSize;
                next[axis] = (boundary - localStart.xz[axis]) / direction.xz[axis];
                delta[axis] = C3CombatMeshGridBlob.CellSize / math.abs(direction.xz[axis]);
            }
            while (math.all(cell >= 0) && math.all(cell < grid.Dimensions))
            {
                TestMeshCell(cell, ref grid, ref triangles, localStart, direction, ref testedTriangles, ref progress);
                float crossing = math.cmin(next);
                if (crossing > boundsExit || crossing > progress || !math.isfinite(crossing)) break;
                if (next.x == next.y)
                {
                    // A corner touches both side cells as well as the diagonal.
                    TestMeshCell(cell + new int2(step.x, 0), ref grid, ref triangles, localStart, direction, ref testedTriangles, ref progress);
                    TestMeshCell(cell + new int2(0, step.y), ref grid, ref triangles, localStart, direction, ref testedTriangles, ref progress);
                    cell += step;
                    next += delta;
                }
                else if (next.x < next.y)
                {
                    cell.x += step.x;
                    next.x += delta.x;
                }
                else
                {
                    cell.y += step.y;
                    next.y += delta.y;
                }
            }
            return progress != float.MaxValue;
        }

        private static void TestMeshCell(int2 cell, ref C3CombatMeshGridBlob grid,
            ref BlobArray<float3> triangles, float3 start, float3 direction, ref UnsafeHashSet<int> tested, ref float progress)
        {
            if (math.any(cell < 0) || math.any(cell >= grid.Dimensions)) return;
            int2 range = grid.Cells[cell.y * grid.Dimensions.x + cell.x];
            for (int item = range.x; item < range.x + range.y; item++)
            {
                int index = grid.Triangles[item];
                if (!tested.Add(index)) continue;
                float3 vertex = triangles[index];
                float3 edge1 = triangles[index + 1] - vertex;
                float3 edge2 = triangles[index + 2] - vertex;
                float3 normal = math.cross(direction, edge2);
                float determinant = math.dot(edge1, normal);
                if (math.abs(determinant) < 0.000001f) continue;
                float3 offset = start - vertex;
                float u = math.dot(offset, normal) / determinant;
                if (u < 0f || u > 1f) continue;
                float3 cross = math.cross(offset, edge1);
                float v = math.dot(direction, cross) / determinant;
                if (v < 0f || u + v > 1f) continue;
                float hit = math.dot(edge2, cross) / determinant;
                if (hit >= 0f && hit <= 1f) progress = math.min(progress, hit);
            }
        }

        private static bool TrySegmentBoundsHit(float3 start, float3 direction, float3 minimum,
            float3 maximum, out float progress, out float exitProgress)
        {
            float low = 0f, high = 1f;
            for (int axis = 0; axis < 3; axis++)
            {
                if (math.abs(direction[axis]) < 0.000001f)
                {
                    if (start[axis] < minimum[axis] || start[axis] > maximum[axis])
                    {
                        progress = default;
                        exitProgress = default;
                        return false;
                    }
                    continue;
                }
                float entry = (minimum[axis] - start[axis]) / direction[axis];
                float exit = (maximum[axis] - start[axis]) / direction[axis];
                low = math.max(low, math.min(entry, exit));
                high = math.min(high, math.max(entry, exit));
                if (low > high)
                {
                    progress = default;
                    exitProgress = default;
                    return false;
                }
            }
            progress = low;
            exitProgress = high;
            return true;
        }

        public static float3 AimPoint(in LocalTransform target,
            ref C3GameplayDefinitionBlob definition, float random, int wallSprite = -1)
        {
            if ((definition.Capabilities & C3GameplayCapabilityFlags.Building) == 0 &&
                definition.ExplosionMedium != C3ExplosionMedium.Ship) return target.Position;
            float3 minimum = definition.AimBoundsMinimum, maximum = definition.AimBoundsMaximum;
            if (wallSprite >= 0 && wallSprite < definition.WallGeometry.Length)
            {
                minimum = definition.WallGeometry[wallSprite].Minimum;
                maximum = definition.WallGeometry[wallSprite].Maximum;
            }
            float3 point = (minimum + maximum) * 0.5f;
            float factor = definition.ExplosionMedium == C3ExplosionMedium.Ship
                ? 0.05f + random * 0.075f
                : (definition.Capabilities & C3GameplayCapabilityFlags.Wall) != 0
                    ? 0.15f + random * 0.3f
                    : 0.2f + random * 0.4f;
            point.y = (minimum.y + maximum.y) * factor;
            return target.Position + math.rotate(target.Rotation, point * target.Scale);
        }

        public static bool TryTerrainImpact(
            ref C3CombatTerrainBlob terrain,
            float3 start,
            float3 velocity,
            float gravity,
            float radius,
            out float progress,
            out float3 position)
        {
            float3 nextVelocity = velocity;
            float3 end = C3ProjectileFlight.Step(start, ref nextVelocity, gravity);
            float ground = terrain.GroundHeight(end.xz);
            bool hitsWater = terrain.TryWaterSurfaceHeight(end.xz, out float water) && water > ground;
            float surface = (hitsWater ? water : ground) + radius;
            float horizontalSpeedSquared = math.lengthsq(velocity.xz);
            if (horizontalSpeedSquared < math.square(0.01f)) horizontalSpeedSquared = 0f;
            // The original tests the endpoint, then solves against that height
            // as a fixed plane.
            if (end.y >= surface ||
                (horizontalSpeedSquared * 0.5f <= 0.000001f &&
                 velocity.y * velocity.y * 0.5f <= 0.000001f))
            {
                progress = default;
                position = default;
                return false;
            }

            float discriminant = velocity.y * velocity.y + 2f * gravity * (start.y - surface);
            float seconds = 0f;
            if (gravity > 0f)
                seconds = discriminant < 0f ? 0f : (velocity.y + math.sqrt(discriminant)) / gravity;
            else if (velocity.y != 0f)
                seconds = (surface - start.y) / velocity.y;
            if (hitsWater)
                seconds = start.y <= surface ? 0f : math.clamp(seconds, 0f, C3ProjectileFlight.Quantum);
            progress = seconds / C3ProjectileFlight.Quantum;
            position = new float3(start.x + velocity.x * seconds, surface, start.z + velocity.z * seconds);
            if (terrain.TryWaterSurfaceHeight(position.xz, out float atImpact) && atImpact > terrain.GroundHeight(position.xz))
            {
                if (hitsWater && atImpact == water) return true;
                if (!hitsWater && position.y > atImpact + radius + 0.0025f) return true;
            }
            else if (!hitsWater) return true;

            // The plane at the end of the step can be missing at the solved point near a field edge.
            position = new float3(end.x, surface, end.z);
            progress = 1f;
            return true;
        }

        public static bool TryWaterHeight(ref C3CombatTerrainBlob terrain, float2 position, out float height)
        {
            height = terrain.WaterFieldHeight(position);
            return math.isfinite(height) && height > TerrainHeight(ref terrain, position);
        }

        // The water's or ground's surface, or a bridge's walkway over it
        // (C3ConstructionPlacement.GroundHeight).
        public static float SurfaceHeight(ref C3CombatTerrainBlob terrain, ref C3NavigationMapBlob map, float2 position) =>
            C3Bridge.Stand(SurfaceHeight(ref terrain, position), ref map, new float3(position.x, 0f, position.y));

        // Where the straight step first passes into a bridge: below its
        // walkway over its deck or ramp cells, as a fraction of the step.
        public static bool TryWalkwayImpact(ref C3CombatTerrainBlob terrain, ref C3NavigationMapBlob map, float3 start,
            float3 end, float radius, out float progress)
        {
            progress = 0f;
            int steps = math.max(1, (int)math.ceil(math.distance(start.xz, end.xz) / (map.CellSize * 0.5f)));
            for (int step = 0; step <= steps; step++)
            {
                float fraction = step / (float)steps;
                float3 at = math.lerp(start, end, fraction);
                float walkway = C3ConstructionPlacement.GroundHeight(ref terrain, ref map, at.xz);
                if (walkway <= TerrainHeight(ref terrain, at.xz) || at.y > walkway + radius) continue;
                progress = fraction;
                return true;
            }
            return false;
        }

        // As above; without a navigation map, the water's or ground's.
        public static float SurfaceHeight(ref C3CombatTerrainBlob terrain, BlobAssetReference<C3NavigationMapBlob> map,
            float2 position) =>
            map.IsCreated ? SurfaceHeight(ref terrain, ref map.Value, position) : SurfaceHeight(ref terrain, position);

        // Where an object stands at a point: one that floats
        // (C3ObjectCatalog.Floats) on the drawn water over water, as ships
        // ride the sea's, every other on the ground. Placement, moves, and the
        // ghosts of both and of Landscape templates, and the drawn replica take it.
        public static float StandHeight(ref C3CombatTerrainBlob terrain, float2 position, bool floats) =>
            floats && TryWaterHeight(ref terrain, position, out float level)
                ? math.max(TerrainHeight(ref terrain, position), level + C3Ship.Waterline - C3Ship.SeaLevel)
                : TerrainHeight(ref terrain, position);

        public static float SurfaceHeight(ref C3CombatTerrainBlob terrain, float2 position)
        {
            float ground = terrain.GroundHeight(position);
            return terrain.TryWaterSurfaceHeight(position, out float water) ? math.max(water, ground) : ground;
        }

        public static bool TouchesWater(ref C3CombatTerrainBlob terrain, float3 position, float radius) =>
            terrain.TryWaterSurfaceHeight(position.xz, out float water) &&
            water > terrain.GroundHeight(position.xz) && position.y <= water + radius + 0.0025f;

        public static float TerrainHeight(ref C3CombatTerrainBlob terrain, float2 position) => terrain.GroundHeight(position);

    }

    internal static class C3CombatShotPoints
    {
        public static float3 Scatter(float3 source, float3 destination, float dispersion, ref uint seed)
        {
            float maximum = math.distance(source.xz, destination.xz) * dispersion * C3AuthoredTime.PixelsPerTile / 2000f;
            if (maximum <= 0f) return destination;
            var random = new Unity.Mathematics.Random(math.max(1u, seed));
            destination.xz += random.NextFloat2(-maximum, maximum);
            seed = random.state;
            return destination;
        }

        // A release starts at the unit root; only negative Y falls back to .05.
        // A node that uses the owner's custom points adds a shot point to it.
        public static float3 RootPosition(in LocalTransform source)
        {
            float3 position = source.Position;
            if (position.y < 0f) position.y = 0.05f;
            return position;
        }

        public static bool HasCustomShotPoints(
            ref C3GameplayDefinitionBlob definition,
            ref C3WeaponMountBlob weapon)
        {
            if (weapon.UsesCustomShotPoints == 0)
            {
                return false;
            }

            for (int index = 0; index < definition.ShotPoints.Length;
                index++)
            {
                if (MatchesSlot(definition.ShotPoints[index], weapon.SourceSlot))
                {
                    return true;
                }
            }

            return false;
        }

        // A point is chosen among those whose sector holds the target, then
        // added to the source position. A building's points and sectors are
        // world-aligned; any other object's turn with it (bRotatable = not
        // bbuilding): the original turns them by 180 - lookangle, so they are
        // authored facing its -X. The original measures a building's target
        // angle counterclockwise from its +X and a rotatable object's as
        // 180 less its angle to its orientation's up, which points astern:
        // its front at 0 and its right at 90.
        public static float3 LaunchPosition(
            ref C3GameplayDefinitionBlob definition,
            ref C3WeaponMountBlob weapon,
            byte weaponSlot,
            in LocalTransform source,
            float3 targetPosition,
            uint seed,
            int turn = 0)
        {
            if (weapon.UsesCustomShotPoints == 0)
            {
                return RootPosition(source);
            }

            if (!HasCustomShotPoints(ref definition, ref weapon))
            {
                throw new InvalidOperationException(
                    "A custom-shot-point weapon has no compatible source slot.");
            }

            int selected = -1;
            int matchingCount = 0;
            float targetAngle = TargetAngle(ref definition, in source, targetPosition, turn, out quaternion frame);
            for (int index = 0; index < definition.ShotPoints.Length; index++)
            {
                C3ShotPointBlob point = definition.ShotPoints[index];
                if (!MatchesSlot(point, weaponSlot))
                {
                    continue;
                }

                if (selected < 0)
                {
                    selected = index;
                }

                if (!MatchesDirection(point, targetAngle))
                {
                    continue;
                }

                matchingCount++;
            }

            if (matchingCount > 0)
            {
                int selectedMatch = math.min(
                    matchingCount - 1,
                    (int)math.floor(C3CombatMath.UnitFraction(seed) *
                        matchingCount));
                for (int index = 0; index < definition.ShotPoints.Length;
                    index++)
                {
                    C3ShotPointBlob point = definition.ShotPoints[index];
                    if (!MatchesSlot(point, weaponSlot) ||
                        !MatchesDirection(point, targetAngle))
                    {
                        continue;
                    }

                    if (selectedMatch-- == 0)
                    {
                        selected = index;
                        break;
                    }
                }
            }

            if (selected < 0)
            {
                throw new InvalidOperationException(
                    "A custom-shot-point weapon has no compatible source slot.");
            }

            return source.Position + math.rotate(frame, definition.ShotPoints[selected].LocalPosition);
        }

        // An object with shot points takes a target only inside one of their
        // sectors, as the original gates the long-range search. This
        // deliberately differs from it: sector edges count, so adjoining
        // sectors leave no gap at their shared angle; sectors wrap through 0;
        // a sector of 360 or more is whole; and the angle is measured in the
        // object's own frame, as LaunchPosition picks its point.
        public static bool AllowsShot(
            ref C3GameplayDefinitionBlob definition,
            in LocalTransform source,
            float3 targetPosition,
            int turn = 0)
        {
            if (definition.ShotPoints.Length == 0) return true;
            float targetAngle = TargetAngle(ref definition, in source, targetPosition, turn, out _);
            for (int index = 0; index < definition.ShotPoints.Length; index++)
            {
                C3ShotPointBlob point = definition.ShotPoints[index];
                if (point.UsesCustomDirection == 0 || point.MaximumAngle - point.MinimumAngle >= 360f) return true;
                float minimum = NormalizeAngle(point.MinimumAngle);
                float maximum = NormalizeAngle(point.MaximumAngle);
                if (minimum <= maximum
                        ? targetAngle >= minimum && targetAngle <= maximum
                        : targetAngle >= minimum || targetAngle <= maximum)
                    return true;
            }
            return false;
        }

        // The point frame is the object as if it faced Unity -X; a building's
        // turns only by its editor turn (C3BuildingTurn).
        private static float TargetAngle(
            ref C3GameplayDefinitionBlob definition,
            in LocalTransform source,
            float3 targetPosition,
            int turn,
            out quaternion frame)
        {
            bool rotatable = (definition.Capabilities & C3GameplayCapabilityFlags.Building) == 0;
            frame = rotatable
                ? math.mul(source.Rotation, quaternion.RotateY(math.PI / 2f))
                : quaternion.RotateY(turn * math.PI / 2f);
            float3 targetOffset = math.rotate(math.inverse(frame), targetPosition - source.Position);
            return NormalizeAngle(math.degrees(math.atan2(-targetOffset.z, targetOffset.x)) +
                (rotatable ? 180f : 0f));
        }

        private static bool MatchesSlot(
            in C3ShotPointBlob point,
            byte weaponSlot) =>
            point.WeaponSlot < 0 || point.WeaponSlot == weaponSlot;

        private static bool MatchesDirection(
            in C3ShotPointBlob point,
            float targetAngle)
        {
            if (point.UsesCustomDirection == 0)
            {
                return true;
            }

            if (point.MaximumAngle - point.MinimumAngle >= 360f)
            {
                return true;
            }

            float minimum = NormalizeAngle(point.MinimumAngle);
            float maximum = NormalizeAngle(point.MaximumAngle);
            return minimum <= maximum
                ? targetAngle > minimum && targetAngle < maximum
                : targetAngle > minimum || targetAngle < maximum;
        }

        private static float NormalizeAngle(float angle)
        {
            float normalized = angle % 360f;
            return normalized < 0f ? normalized + 360f : normalized;
        }
    }

    internal static class C3CombatAim
    {
        // A unit with shot sides turns the flank on its target's side to it,
        // or its stern to a target behind its beam; any other aims its bow.
        public static float2 Facing(C3ShotSides sides, float2 facing, float2 bearing)
        {
            // The facings that turn either flank to the bearing. Unity is
            // left-handed: facing +Z, the left flank looks to -X.
            float2 leftToTarget = new(bearing.y, -bearing.x);
            float2 rightToTarget = -leftToTarget;
            bool left = (sides & C3ShotSides.LeftFlank) != 0;
            bool right = (sides & C3ShotSides.RightFlank) != 0;
            if (left && right) return math.dot(facing, leftToTarget) >= 0f ? leftToTarget : rightToTarget;
            if (left) return leftToTarget;
            if (right) return rightToTarget;
            if ((sides & C3ShotSides.Back) != 0 && math.dot(facing, bearing) < 0f) return -bearing;
            return bearing;
        }
    }

    internal static class C3CombatDefinitions
    {
        public static bool CanTargetMaterial(ref C3GameplayDefinitionBlob definition,
            ref C3GameplayDefinitionBlob target, bool explicitOrder)
        {
            if (!explicitOrder && (definition.KillMask & target.MaterialMask) == 0)
                return false;
            for (byte index = 0; index < definition.WeaponCount; index++)
                if ((WeaponAtPhysical(ref definition, index).AttackMask & target.MaterialMask) != 0)
                    return true;
            return false;
        }

        public static bool TrySelectWeapon(
            ref C3GameplayDefinitionBlob definition,
            ref C3GameplayDefinitionBlob targetDefinition,
            float horizontalDistance,
            bool isIdle,
            uint seed,
            in C3DefinitionResearch research,
            out byte weaponSlot,
            out float distance,
            out float maximumRange,
            float heightDifference = 0f,
            float standingSeconds = 0f,
            bool preferLongRange = false)
        {
            distance = horizontalDistance;
            float bestScore = float.MaxValue;
            weaponSlot = 0;
            maximumRange = 0f;
            for (byte index = 0; index < definition.WeaponCount; index++)
            {
                ref C3WeaponMountBlob candidate = ref WeaponAtPhysical(
                    ref definition,
                    index);
                float heightBonus = candidate.Definition.Value.MaximumRange > 3.5f
                    ? math.max(heightDifference * ((definition.Capabilities & C3GameplayCapabilityFlags.Artillery) != 0 ? 4f : 2f), 0f) : 0f;
                if (heightBonus < 0.25f) heightBonus = 0f;
                if ((candidate.AttackMask & targetDefinition.MaterialMask) == 0 ||
                    (!preferLongRange && horizontalDistance < candidate.Definition.Value.DetectMinimumRange) ||
                    horizontalDistance > candidate.Definition.Value.DetectMaximumRange + heightBonus)
                {
                    continue;
                }

                float candidateMaximum = EffectiveMaximumRange(
                    ref candidate.Definition.Value,
                    isIdle,
                    seed,
                    research.Weapon(candidate.SourceSlot).RangeFactor,
                    heightDifference,
                    (definition.Capabilities & C3GameplayCapabilityFlags.Artillery) != 0,
                    standingSeconds,
                    targetDefinition.Usage == C3ObjectUsage.WeakWall,
                    (definition.Capabilities & C3GameplayCapabilityFlags.Building) != 0);

                float score = horizontalDistance < candidate.Definition.Value.MinimumRange
                    ? candidate.Definition.Value.MinimumRange - horizontalDistance
                    : horizontalDistance > candidateMaximum
                        ? horizontalDistance - candidateMaximum
                        : 0f;
                if (preferLongRange ? candidateMaximum > maximumRange : score < bestScore)
                {
                    bestScore = score;
                    weaponSlot = candidate.SourceSlot;
                    maximumRange = candidateMaximum;
                }
            }

            return bestScore < float.MaxValue;
        }

        // The original takes the first enabled weapon whose range holds the
        // point, else the one with the nearest range edge. Only a projectile
        // can hit a point: the original's point release with a melee weapon
        // only logs "trgHnd=0 and weaponid=0", so those are skipped.
        public static bool TrySelectPointWeapon(
            ref C3GameplayDefinitionBlob definition,
            float distance,
            bool isIdle,
            uint seed,
            in C3DefinitionResearch research,
            out byte weaponSlot,
            out float maximumRange,
            float heightDifference = 0f, float standingSeconds = 0f)
        {
            weaponSlot = 0;
            maximumRange = 0f;
            float nearestEdge = float.MaxValue;
            for (byte index = 0; index < definition.WeaponCount; index++)
            {
                ref C3WeaponMountBlob candidate = ref WeaponAtPhysical(
                    ref definition,
                    index);
                if (candidate.ProjectileRootIndex < 0)
                {
                    continue;
                }

                float candidateMaximum = EffectiveMaximumRange(
                    ref candidate.Definition.Value,
                    isIdle,
                    seed,
                    research.Weapon(candidate.SourceSlot).RangeFactor, heightDifference,
                    (definition.Capabilities & C3GameplayCapabilityFlags.Artillery) != 0, standingSeconds,
                    building: (definition.Capabilities & C3GameplayCapabilityFlags.Building) != 0);
                float edge = math.min(
                    math.abs(candidate.Definition.Value.MinimumRange - distance),
                    math.abs(candidateMaximum - distance));
                bool inRange = distance >= candidate.Definition.Value.MinimumRange &&
                    distance <= candidateMaximum;
                if (inRange || edge < nearestEdge)
                {
                    nearestEdge = edge;
                    weaponSlot = candidate.SourceSlot;
                    maximumRange = candidateMaximum;
                    if (inRange)
                    {
                        break;
                    }
                }
            }

            return nearestEdge < float.MaxValue;
        }

        // Range research scales only the maximum range, not the minimum or
        // detection ranges.
        public static float EffectiveMaximumRange(
            ref C3WeaponDefinitionBlob weapon,
            bool isIdle,
            uint seed,
            float rangeFactor,
            float heightDifference = 0f,
            bool artillery = false,
            float standingSeconds = 0f,
            bool weakWall = false,
            bool building = false)
        {
            float maximum = weapon.MaximumRange * rangeFactor;
            if (weapon.MaximumRange > 3.5f)
            {
                // A building gains three times its height above the target,
                // or loses it below; a unit only gains.
                float heightBonus = building
                    ? heightDifference * 3f
                    : math.max(heightDifference * (artillery ? 4f : 2f), 0f);
                if (building || heightBonus >= 0.25f) maximum += heightBonus;
                if (standingSeconds < 0.25f && weapon.Kind != C3WeaponKind.Canister)
                    maximum -= 3f * C3CombatMath.UnitFraction(seed) * (artillery ? 0.5f : 1f);
            }
            return maximum + (isIdle ? weapon.AddedRange : 0f) + (weakWall ? 0.36f : 0f);
        }

        public static ref C3WeaponMountBlob WeaponAt(
            ref C3GameplayDefinitionBlob definition,
            byte sourceSlot)
        {
            for (byte index = 0; index < definition.WeaponCount; index++)
            {
                ref C3WeaponMountBlob weapon = ref WeaponAtPhysical(
                    ref definition,
                    index);
                if (weapon.SourceSlot == sourceSlot)
                {
                    return ref weapon;
                }
            }

            throw new ArgumentOutOfRangeException(
                nameof(sourceSlot),
                sourceSlot,
                "The gameplay definition has no weapon for this source slot.");
        }

        internal static ref C3WeaponMountBlob WeaponAtPhysical(
            ref C3GameplayDefinitionBlob definition,
            byte index)
        {
            switch (index)
            {
                case 0:
                    return ref definition.Weapon0;
                case 1:
                    return ref definition.Weapon1;
                case 2:
                    return ref definition.Weapon2;
                case 3:
                    return ref definition.Weapon3;
                default:
                    throw new ArgumentOutOfRangeException(nameof(index));
            }
        }
    }

    internal static class C3CombatResolutionRules
    {
        public static int EffectiveShield(int shield, bool unfinishedConstruction)
        {
            int nonNegativeShield = math.max(0, shield);
            return unfinishedConstruction
                ? nonNegativeShield / 3
                : nonNegativeShield;
        }

        // The original's damage - protection[weapkind], from the target
        // owner's researched protection.
        public static int Protection(
            ref C3GameplayDefinitionBlob definition,
            in C3DefinitionResearch research,
            C3WeaponKind weaponKind) =>
            weaponKind == C3WeaponKind.None ? 0 :
                definition.Protection[(int)weaponKind] + research.AddedProtection(weaponKind);

        public static bool CanHeadshot(
            C3WeaponKind weaponKind,
            bool targetIsBuilding,
            bool movingLightCavalry) =>
            !targetIsBuilding && !movingLightCavalry &&
            (weaponKind == C3WeaponKind.Arrow ||
             weaponKind == C3WeaponKind.Bullet);

        public static bool IsHeadshot(float roll, in C3HitRules hits) =>
            roll >= 0f && roll < hits.HeadshotChance;

        public static int HeadshotBonus(uint attackerRandom, in C3HitRules hits) =>
            (int)math.floor(
                C3CombatMath.UnitFraction(attackerRandom) *
                hits.HeadshotDamage);

        public static int ResolvedDamage(
            int rawDamage,
            int squadDamageBonus,
            int shield,
            int protection,
            bool movingLightCavalry,
            bool hasDamageSource,
            int headshotBonus,
            in C3HitRules hits)
        {
            // The original's formation damage is added before the target's weapon-kind
            // protection is subtracted. A source-less hit has no weapon kind
            // owner, so it skips protection while retaining shield handling.
            long damage = (long)rawDamage + squadDamageBonus + headshotBonus;
            damage -= shield;
            if (hasDamageSource)
            {
                damage -= protection;
            }

            if (movingLightCavalry)
            {
                damage -= hits.MovingCavalryPenalty;
            }

            return (int)Math.Clamp(damage, 1L, int.MaxValue);
        }
    }

}
