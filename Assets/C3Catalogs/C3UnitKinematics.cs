// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Mathematics;

namespace C3Gameplay
{
    // The waypoints a unit walks. The server's path may skip to a visible
    // later waypoint; a replica's path never does, the server sends the new
    // cursor instead.
    public interface IC3UnitPath
    {
        int Length { get; }
        float2 Waypoint(int index);
        void SkipVisible(float2 position, ref int cursor);
    }

    public interface IC3UnitStepConstraint
    {
        float2 Clamp(float2 start, float2 destination);
    }

    public enum C3UnitStepOutcome : byte
    {
        // Still walking, or no waypoint left and no turn to make.
        Walking,
        // Turning to the final direction at the destination.
        Turning,
        // The final turn completed this step; the move is over.
        Arrived
    }

    public struct C3UnitStep
    {
        public C3UnitStepOutcome Outcome;
        // The unit walked toward a waypoint this step.
        public bool Walked;
        // The unit turned in place at the destination.
        public bool Turned;
        // Terrain cut the step short (C3UnitTerrainStep).
        public bool Blocked;
    }

    // One step of unit locomotion along a path. The server's movement and a
    // replica's evaluation of a replicated curve run this same function, held
    // to the terrain by C3UnitTerrainStep, so the server sends a curve only
    // when its inputs change.
    public static class C3UnitKinematics
    {
        private const float StationaryTurnSecondsPerCycle = 0.05f;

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
            float deltaTime)
            where TPath : struct, IC3UnitPath =>
            Step(ref position, ref rotation, ref path, ref cursor, ref detour, detourPosition,
                targetDirection, squadCell, locomotion, deltaTime, default(Unconstrained));

        public static C3UnitStep Step<TPath, TConstraint>(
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
            TConstraint constraint)
            where TPath : struct, IC3UnitPath
            where TConstraint : struct, IC3UnitStepConstraint
        {
            C3UnitStep step = default;
            float arrivalDistance = squadCell ? 0.0001f : locomotion.ArrivalDistance;
            float remainingTime = deltaTime;
            if (!detour && cursor >= path.Length)
            {
                TurnAtDestination(ref rotation, targetDirection, remainingTime, locomotion, ref step);
                return step;
            }

            while (remainingTime > 0.000001f && (detour || cursor < path.Length))
            {
                float2 current = position.xz;
                if (!detour)
                {
                    path.SkipVisible(current, ref cursor);
                }

                float2 target = detour ? detourPosition : path.Waypoint(cursor);
                float2 delta = target - current;
                float distance = math.length(delta);
                // The step moves before it checks the epsilon: reissued nearby
                // goals must advance; only skip coincident points.
                if (distance <= 0.000001f)
                {
                    Advance(ref cursor, ref detour);
                    continue;
                }

                float2 direction = delta / distance;
                float2 facing = Facing(rotation, direction);
                if (locomotion.TurnInPlace != 0 &&
                    math.dot(facing, direction) < 0.99999f &&
                    InsideTurnCircle(facing, current, target, locomotion))
                {
                    // A ship cannot snap to a point inside its turning
                    // circle; it turns on the spot at its rate first.
                    float angle = math.acos(math.clamp(math.dot(facing, direction), -1f, 1f));
                    float maximumTurn = locomotion.TurnSpeedRadians * remainingTime;
                    rotation = TurnInPlace(facing, direction, math.min(angle, maximumTurn));
                    step.Turned = true;
                    if (angle > maximumTurn) break;
                    remainingTime -= angle / locomotion.TurnSpeedRadians;
                    continue;
                }

                quaternion startRotation = rotation;
                float availableDistance = locomotion.MoveSpeed * remainingTime;
                if (squadCell && locomotion.TurnInPlace == 0 && !detour && cursor == path.Length - 1 &&
                    distance <= locomotion.ArrivalDistance && math.lengthsq(targetDirection) > 0.000001f)
                {
                    // A nearby cell needs a positional correction, not a turn
                    // away from the formation and back. Keep approaching the
                    // exact cell while aligning with the commanded facing.
                    float angle = math.acos(math.clamp(math.dot(facing, targetDirection), -1f, 1f));
                    // The destination turn receives the time left after travel.
                    float movingTime = availableDistance > distance
                        ? remainingTime * distance / availableDistance : remainingTime;
                    rotation = TurnInPlace(facing, targetDirection, math.min(angle, locomotion.TurnSpeedRadians * movingTime));
                }
                else
                    rotation = TurnTowards(facing, direction, current, target, squadCell, remainingTime, locomotion);
                facing = Facing(rotation, direction);

                // Squad members travel to their own grid cell while the model turns.
                // Moving along the transient facing makes a reversing block arc and cross.
                float2 destination = availableDistance <= distance
                    ? current + (squadCell ? direction : facing) * availableDistance
                    : target;
                position.xz = constraint.Clamp(current, destination);
                // A tick can spend time on several legs. A clamped leg cannot
                // consume its waypoint or the remaining time at the destination.
                if (math.any(position.xz != destination))
                {
                    step.Blocked = true;
                    step.Walked |= math.lengthsq(position.xz - current) > 1e-10f;
                    step.Turned |= math.any(rotation.value != startRotation.value);
                    return step;
                }

                step.Walked |= math.any(position.xz != current);
                if (availableDistance <= distance)
                {
                    remainingTime = 0f;
                    if (math.distance(position.xz, target) <= arrivalDistance)
                    {
                        Advance(ref cursor, ref detour);
                    }
                }
                else
                {
                    remainingTime *= 1f - distance / availableDistance;
                    Advance(ref cursor, ref detour);
                }
            }

            step.Walked = true;
            if (!detour && cursor >= path.Length)
            {
                TurnAtDestination(ref rotation, targetDirection, remainingTime, locomotion, ref step);
            }

            return step;
        }

        private struct Unconstrained : IC3UnitStepConstraint
        {
            public float2 Clamp(float2 start, float2 destination) => destination;
        }

        public static float2 Facing(quaternion rotation, float2 fallback)
        {
            float3 forward = math.mul(rotation, new float3(0f, 0f, 1f));
            return math.normalizesafe(forward.xz, fallback);
        }

        public static float StationaryTurnNominalSpeed(float authoredRate) =>
            math.radians(authoredRate * 2.225f) / StationaryTurnSecondsPerCycle;

        public static float SignedTurnAngle(float2 facing, float2 targetDirection)
        {
            float cross = facing.y * targetDirection.x - facing.x * targetDirection.y;
            float angle = math.atan2(math.abs(cross), math.dot(facing, targetDirection));
            return cross < 0f ? -angle : angle;
        }

        public static bool WithinStationaryTurnTolerance(float angle, float toleranceCosine)
        {
            float tolerance = math.acos(math.clamp(toleranceCosine, -1f, 1f));
            // A heading on the authored boundary can round to either side of it.
            return math.abs(angle) <= tolerance + 0.00001f;
        }

        public static float StationaryTurnSpeedRadians(float angle, float nominalRadiansPerSecond)
        {
            angle = math.abs(angle);
            float radiansPerCycle = nominalRadiansPerSecond * StationaryTurnSecondsPerCycle;
            float cycles = math.max(1f, math.ceil(angle / radiansPerCycle + 0.5f) - 1f);
            return angle / (StationaryTurnSecondsPerCycle * cycles);
        }

        private static void Advance(ref int cursor, ref bool detour)
        {
            if (detour)
            {
                detour = false;
            }
            else
            {
                cursor++;
            }
        }

        private static void TurnAtDestination(
            ref quaternion rotation,
            float2 targetDirection,
            float remainingTime,
            in C3UnitLocomotion locomotion,
            ref C3UnitStep step)
        {
            if (math.lengthsq(targetDirection) <= 0.000001f)
            {
                // A goal may leave its final facing to the activity at arrival.
                step.Outcome = C3UnitStepOutcome.Arrived;
                return;
            }
            float2 facing = Facing(rotation, targetDirection);
            float angle = math.abs(SignedTurnAngle(facing, targetDirection));
            float maximumTurn = locomotion.TurnSpeedRadians * remainingTime;
            if (angle <= maximumTurn + 0.000001f)
            {
                rotation = quaternion.LookRotationSafe(
                    new float3(targetDirection.x, 0f, targetDirection.y),
                    math.up());
                step.Outcome = C3UnitStepOutcome.Arrived;
                return;
            }

            if (maximumTurn > 0f)
            {
                rotation = TurnInPlace(facing, targetDirection, maximumTurn);
                step.Turned = true;
            }

            step.Outcome = C3UnitStepOutcome.Turning;
        }

        private static quaternion TurnInPlace(float2 facing, float2 targetDirection, float angle)
        {
            float crossY = facing.y * targetDirection.x - facing.x * targetDirection.y;
            float signedAngle = crossY < 0f ? -angle : angle;
            math.sincos(signedAngle, out float sine, out float cosine);
            float2 turned = new(
                cosine * facing.x + sine * facing.y,
                -sine * facing.x + cosine * facing.y);
            return quaternion.LookRotationSafe(new float3(turned.x, 0f, turned.y), math.up());
        }

        private static quaternion TurnTowards(
            float2 facing,
            float2 targetDirection,
            float2 position,
            float2 target,
            bool squadCell,
            float remainingTime,
            in C3UnitLocomotion locomotion)
        {
            float angle = math.abs(SignedTurnAngle(facing, targetDirection));
            if (angle <= 0.000001f)
            {
                return quaternion.LookRotationSafe(new float3(facing.x, 0f, facing.y), math.up());
            }

            float crossY = facing.y * targetDirection.x - facing.x * targetDirection.y;
            float sign = crossY < 0f ? -1f : 1f;
            // The original fully turns toward targets inside either turn
            // circle. Rate-limiting this case while advancing at full speed can
            // make the unit orbit forever.
            // Squad members already travel directly to their cells while turning.
            // Outside the circles, even a small course correction keeps the
            // walking turn rate; the angular tolerance is for stationary turns.
            float appliedAngle = !squadCell && InsideTurnCircle(facing, position, target, locomotion)
                ? angle
                : math.min(angle, locomotion.TurnSpeedRadians * remainingTime);
            float signedAngle = sign * appliedAngle;
            math.sincos(signedAngle, out float sine, out float cosineTurn);
            float2 turned = new(
                cosineTurn * facing.x + sine * facing.y,
                -sine * facing.x + cosineTurn * facing.y);
            return quaternion.LookRotationSafe(new float3(turned.x, 0f, turned.y), math.up());
        }

        private static bool InsideTurnCircle(
            float2 facing,
            float2 position,
            float2 target,
            in C3UnitLocomotion locomotion)
        {
            float radius = locomotion.MoveSpeed / locomotion.TurnSpeedRadians;
            float2 perpendicular = new(-facing.y, facing.x);
            return math.distance(target, position + perpendicular * radius) -
                locomotion.ArrivalDistance < radius ||
                math.distance(target, position - perpendicular * radius) -
                locomotion.ArrivalDistance < radius;
        }
    }
}
