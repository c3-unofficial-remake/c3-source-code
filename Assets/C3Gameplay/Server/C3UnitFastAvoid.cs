// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Navigation;
using Unity.Entities;
using Unity.Collections;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Gameplay
{
    internal struct C3UnitFastAvoid
    {
        [ReadOnly] public BufferLookup<C3NavigationWaypoint> Waypoints;
        [ReadOnly] public ComponentLookup<C3NavigationWaypointCursor> Cursors;
        [NativeDisableParallelForRestriction] public ComponentLookup<C3UnitExternalWaypoint> External;
        [ReadOnly] public BlobAssetReference<C3NavigationMapBlob> Map;
        [ReadOnly] public C3NavigationDynamicTags DynamicTags;
        [ReadOnly] public ComponentLookup<C3UnitNavigationTraversal> Traversals;

        private const float ForwardConeCosine = 0.70710678118f;

        public bool TryApply(
            Entity owner,
            Entity target,
            LocalTransform ownerTransform,
            LocalTransform targetTransform,
            C3UnitCollisionBody ownerBody,
            C3UnitCollisionBody targetBody,
            float2 ownerMovementDirection,
            float2 targetVirtualDirection,
            bool targetMoving)
        {
            if ((!ownerBody.CanFastAvoidMovableObjects && targetBody.CanMove) ||
                !TryGetRoutePoint(
                    owner,
                    out float2 routePoint))
            {
                return false;
            }

            float2 ownerPosition = ownerTransform.Position.xz;
            float2 targetPosition = targetTransform.Position.xz;
            float2 routeDelta = routePoint - ownerPosition;
            float routeDistance = C3UnitCollisionResolution.Length(routeDelta);
            float targetDistance = C3UnitCollisionResolution.Distance(ownerPosition, targetPosition);
            if (routeDistance <= 0.000001f || targetDistance > routeDistance)
            {
                return false;
            }

            float2 routeDirection = routeDelta / routeDistance;
            float2 targetDelta = targetPosition - ownerPosition;
            float combinedRadius = ownerBody.Radius + targetBody.Radius + 0.00001f;
            float lineDistance = math.abs(
                routeDirection.x * targetDelta.y - routeDirection.y * targetDelta.x);
            if (lineDistance >= combinedRadius)
            {
                return false;
            }

            if (targetMoving && C3UnitCollisionResolution.Dot(
                    ownerMovementDirection,
                    targetVirtualDirection) >= 0f)
            {
                return false;
            }

            float2 targetDirection = C3UnitCollisionResolution.NormalizeSafe(
                targetDelta,
                routeDirection);
            if (C3UnitCollisionResolution.Dot(routeDirection, targetDirection) <=
                ForwardConeCosine)
            {
                return false;
            }

            float2 perpendicular = new(
                routeDirection.y,
                -routeDirection.x);
            if (!targetMoving)
            {
                return ApplyStationary(
                    owner,
                    target,
                    ownerPosition,
                    targetPosition,
                    routeDirection,
                    routeDistance,
                    perpendicular,
                    combinedRadius,
                    ownerBody,
                    ownerMovementDirection);
            }

            // The moving-object midpoint detour is a walker's sidestep. Ships
            // turn in place toward these short points and can circle one another.
            // Their shared separation already yields on approaching courses.
            if (Traversals[owner].Kind == C3NavigationTraversalKind.Water) return false;
            return ApplyMoving(
                owner,
                target,
                ownerBody,
                ownerMovementDirection,
                ownerPosition,
                targetPosition,
                routeDirection,
                perpendicular);
        }

        // Whether a ship sidestepping the hull is clear of it: the hull lies
        // beyond the two hulls' reach of its course, or level with it or
        // behind. Several ships sent past one hull sidestep to one of the
        // two points beside it, and only one fits at each; the others,
        // wider than the distance at which a point counts as reached, would
        // turn in place around each other for it, so a ship clear of the
        // hull sails on.
        public bool ShipClear(Entity owner, float2 ownerPosition, float ownerRadius, float2 blockerPosition,
            float blockerRadius)
        {
            if (!Traversals.TryGetComponent(owner, out C3UnitNavigationTraversal traversal) ||
                traversal.Kind != C3NavigationTraversalKind.Water ||
                !TryGetRoutePoint(owner, out float2 routePoint))
            {
                return false;
            }

            float2 routeDelta = routePoint - ownerPosition;
            float routeDistance = C3UnitCollisionResolution.Length(routeDelta);
            if (routeDistance <= 0.000001f)
            {
                return false;
            }

            float2 routeDirection = routeDelta / routeDistance;
            float2 blockerDelta = blockerPosition - ownerPosition;
            float lineDistance = math.abs(
                routeDirection.x * blockerDelta.y - routeDirection.y * blockerDelta.x);
            return lineDistance >= ownerRadius + blockerRadius + 0.00001f ||
                C3UnitCollisionResolution.Dot(routeDirection, blockerDelta) <= 0f;
        }

        private bool ApplyStationary(
            Entity owner,
            Entity blocker,
            float2 ownerPosition,
            float2 targetPosition,
            float2 routeDirection,
            float routeDistance,
            float2 perpendicular,
            float combinedRadius,
            C3UnitCollisionBody ownerBody,
            float2 movementDirection)
        {
            float2 plus = targetPosition + perpendicular * combinedRadius;
            float2 minus = targetPosition - perpendicular * combinedRadius;
            float2 chosen = C3UnitCollisionResolution.Distance(ownerPosition, minus) <=
                C3UnitCollisionResolution.Distance(ownerPosition, plus)
                ? minus
                : plus;
            float chosenDistance = C3UnitCollisionResolution.Distance(ownerPosition, chosen);
            float2 chosenDirection = C3UnitCollisionResolution.NormalizeSafe(
                chosen - ownerPosition,
                routeDirection);
            if (chosenDistance >= routeDistance ||
                C3UnitCollisionResolution.Dot(movementDirection, chosenDirection) <=
                ownerBody.AvoidPointCosineThreshold)
            {
                External.SetComponentEnabled(owner, false);
                return false;
            }

            return SetExternalWaypoint(owner, blocker, chosen, ownerPosition);
        }

        private bool ApplyMoving(
            Entity owner,
            Entity target,
            C3UnitCollisionBody ownerBody,
            float2 ownerMovementDirection,
            float2 ownerPosition,
            float2 targetPosition,
            float2 routeDirection,
            float2 perpendicular)
        {
            float2 midpoint = 0.5f * (ownerPosition + targetPosition);
            float2 plus = midpoint + perpendicular * ownerBody.Radius;
            float2 minus = midpoint - perpendicular * ownerBody.Radius;
            bool choseMinus = C3UnitCollisionResolution.Distance(ownerPosition, minus) <
                C3UnitCollisionResolution.Distance(ownerPosition, plus);
            float2 chosen = choseMinus ? minus : plus;
            float chosenDistance = C3UnitCollisionResolution.Distance(ownerPosition, chosen);
            float2 chosenDirection = C3UnitCollisionResolution.NormalizeSafe(
                chosen - ownerPosition,
                routeDirection);
            if (chosenDistance > ownerBody.Radius &&
                C3UnitCollisionResolution.Dot(
                    ownerMovementDirection,
                    chosenDirection) > ownerBody.AvoidPointCosineThreshold)
            {
                return SetExternalWaypoint(
                    owner,
                    target,
                    chosen,
                    ownerPosition);
            }
            return false;
        }

        private bool TryGetRoutePoint(
            Entity entity,
            out float2 routePoint)
        {
            DynamicBuffer<C3NavigationWaypoint> waypoints =
                Waypoints[entity];
            C3NavigationWaypointCursor cursor = Cursors[entity];
            if ((uint)cursor.Index >= (uint)waypoints.Length)
            {
                routePoint = default;
                return false;
            }

            routePoint = waypoints[cursor.Index].Position;
            return true;
        }

        private bool SetExternalWaypoint(
            Entity owner,
            Entity blocker,
            float2 position,
            float2 start)
        {
            if (!C3NavigationMapQueries.CanPush(ref Map.Value, DynamicTags, start, position,
                C3NavigationTraversalProfileResolver.Resolve(Traversals[owner].Kind)))
            {
                External.SetComponentEnabled(owner, false);
                return false;
            }
            External[owner] = new C3UnitExternalWaypoint
            {
                Position = position,
                Blocker = blocker
            };
            External.SetComponentEnabled(owner, true);
            return true;
        }
    }
}
