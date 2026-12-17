// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Catalogs;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Gameplay
{
    public struct C3Unit : IComponentData
    {
    }

    public readonly struct C3UnitMotionDefinition
    {
        public C3UnitMotionDefinition(
            float moveDistancePerStep,
            int moveStepIntervalMilliseconds,
            float turnRadiansPerStep,
            int turnStepIntervalMilliseconds,
            float arrivalDistance,
            float directionSnapCosineThreshold)
        {
            if (!float.IsFinite(moveDistancePerStep) ||
                moveDistancePerStep <= 0f)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(moveDistancePerStep));
            }

            if (moveStepIntervalMilliseconds <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(moveStepIntervalMilliseconds));
            }

            if (!float.IsFinite(turnRadiansPerStep) ||
                turnRadiansPerStep <= 0f)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(turnRadiansPerStep));
            }

            if (turnStepIntervalMilliseconds <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(turnStepIntervalMilliseconds));
            }

            if (!float.IsFinite(arrivalDistance) || arrivalDistance < 0f)
            {
                throw new ArgumentOutOfRangeException(nameof(arrivalDistance));
            }

            if (!float.IsFinite(directionSnapCosineThreshold))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(directionSnapCosineThreshold));
            }

            MoveDistancePerStep = moveDistancePerStep;
            MoveStepIntervalMilliseconds = moveStepIntervalMilliseconds;
            TurnRadiansPerStep = turnRadiansPerStep;
            TurnStepIntervalMilliseconds = turnStepIntervalMilliseconds;
            ArrivalDistance = arrivalDistance;
            DirectionSnapCosineThreshold = directionSnapCosineThreshold;
        }

        public float MoveDistancePerStep { get; }
        public int MoveStepIntervalMilliseconds { get; }
        public float TurnRadiansPerStep { get; }
        public int TurnStepIntervalMilliseconds { get; }
        public float ArrivalDistance { get; }
        public float DirectionSnapCosineThreshold { get; }

        public bool IsValid =>
            MoveDistancePerStep > 0f &&
            MoveStepIntervalMilliseconds > 0 &&
            TurnRadiansPerStep > 0f &&
            TurnStepIntervalMilliseconds > 0;

        // Speed research rewrites the step intervals. The walk interval
        // factor only speeds up the walk clip, never the steps.
        public C3UnitLocomotion Resolve(float researchIntervalFactor)
        {
            if (!float.IsFinite(researchIntervalFactor) || researchIntervalFactor <= 0f)
            {
                throw new ArgumentOutOfRangeException(nameof(researchIntervalFactor));
            }

            int moveIntervalMilliseconds = (int)MathF.Floor(
                MoveStepIntervalMilliseconds * researchIntervalFactor);
            int turnIntervalMilliseconds = (int)MathF.Floor(
                TurnStepIntervalMilliseconds * researchIntervalFactor);
            if (moveIntervalMilliseconds <= 0 || turnIntervalMilliseconds <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(researchIntervalFactor));
            }

            return new C3UnitLocomotion
            {
                MoveSpeed = 1000f * MoveDistancePerStep /
                    moveIntervalMilliseconds,
                TurnSpeedRadians = 1000f * TurnRadiansPerStep /
                    turnIntervalMilliseconds,
                ArrivalDistance = ArrivalDistance,
                DirectionSnapCosineThreshold =
                    DirectionSnapCosineThreshold
            };
        }
    }

    [Serializable]
    [C3ScriptComponent(Writable = true)]
    public struct C3UnitLocomotion : IComponentData
    {
        public float MoveSpeed;
        public float TurnSpeedRadians;
        public float ArrivalDistance;
        public float DirectionSnapCosineThreshold;
        // A ship: it turns on the spot toward a waypoint inside its turning
        // circle instead of snapping to it.
        public byte TurnInPlace;
    }

    [Serializable]
    [C3ScriptComponent(Writable = true)]
    public struct C3UnitCollisionBody : IComponentData
    {
        public float BroadphaseRadius;
        public float Radius;
        public float Mass;
        public float MaximumSeparationStep;
        public float SeparationEpsilon;
        public float MaximumAvoidDistanceFactor;
        public float AvoidRotationStepRadians;
        public float StuckDirectionCosineThreshold;
        public float RetryDirectionCosineThreshold;
        public float StuckMovementEpsilon;
        public float ExternalPointDistanceEpsilon;
        public float AvoidPointCosineThreshold;
        public int MaximumCollideCounter;
        public byte Movable;
        public byte FastAvoidMovableObjects;

        public bool IsValid =>
            BroadphaseRadius > 0f && Radius > 0f && Mass > 0f;

        public bool CanMove => Movable != 0;

        public bool CanFastAvoidMovableObjects =>
            FastAvoidMovableObjects != 0;
    }

    public struct C3UnitAvoidanceState : IComponentData
    {
        public float2 PreviousPosition;
        public float2 PreviousDirection;
        public int CollideCounter;
        // A touching hull holds this path end; movement ends the move at
        // HeldDestinationTick, the tick after the collision pass found it.
        public float2 HeldDestination;
        public ulong HeldDestinationTick;
    }

    [C3ScriptComponent]
    public struct C3UnitCollisionDirty :
        IComponentData,
        IEnableableComponent
    {
    }

    [C3ScriptComponent]
    public struct C3UnitExternalWaypoint :
        IComponentData,
        IEnableableComponent
    {
        public float2 Position;
        public Entity Blocker;
    }
}
