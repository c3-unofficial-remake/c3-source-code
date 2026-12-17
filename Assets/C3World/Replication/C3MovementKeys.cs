// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3Navigation;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace C3World
{
    [Flags]
    public enum C3MovementKeyFlags : byte
    {
        None = 0,
        // The unit walks its path, or turns to the final direction.
        Moving = 1,
        // The unit sidesteps to DetourPosition, which the key carries.
        Detour = 2,
        SquadCell = 4,
        // The key carries a path; otherwise it keeps the previous key's.
        NewPath = 8,
        NoTargetDirection = 16,
        // Full-precision pose and an explicit tick: a spawn, or a catch-up
        // that must match the server's evaluation exactly.
        Exact = 32,
        // Move and turn speeds change at this key; later keys inherit them.
        Speeds = 64,
        // Authority does not hold the unit's steps to the terrain: it walks
        // an authored corridor or moves inside a building.
        Unclamped = 128
    }

    // Where a unit's movement is evaluated from:
    // its pose at Tick, its place on the path and the path's inputs. The
    // server sends a key when its movement leaves the evaluation of the last
    // one; server and replica evaluate keys with C3UnitKinematics.
    //
    // On the wire, in movement frames and spawn records: a quantized key's
    // tick is its frame's and its height the replica's, and a key with a new
    // path carries the path, each waypoint after the one before.
    [C3WireRows(MaximumPathLength, Element = typeof(float2), Name = "Path")]
    [C3WireGroup(nameof(Flags), (ulong)C3MovementKeyFlags.NewPath)]
    [C3WireQuantized(C3WireQuantization.Position), C3WireDelta(C3WireDeltaAttribute.Previous)]
    public partial struct C3MovementKey
    {
        public const int MaximumPathLength = 4096;

        public C3MovementKeyFlags Flags;
        [C3WireGroup(nameof(Flags), (ulong)C3MovementKeyFlags.Speeds)]
        public float MoveSpeed;
        [C3WireGroup(nameof(Flags), (ulong)C3MovementKeyFlags.Speeds)]
        public float TurnSpeedRadians;
        [C3WireGroup(nameof(Flags), (ulong)C3MovementKeyFlags.Exact), C3WireDelta(C3WireDeltaAttribute.Frame)]
        public ulong Tick;
        [C3WireQuantized(C3WireQuantization.Planar, Exact = nameof(Flags), ExactBits = (ulong)C3MovementKeyFlags.Exact,
            Members = new[] { nameof(C3MovementState.Position) })]
        [C3WireQuantized(C3WireQuantization.Yaw, Exact = nameof(Flags), ExactBits = (ulong)C3MovementKeyFlags.Exact,
            Members = new[] { nameof(C3MovementState.Rotation) })]
        [C3Wire(C3WireEncoding.Var, Members = new[] { nameof(C3MovementState.Cursor) })]
        [C3WireGroup(nameof(Flags), (ulong)C3MovementKeyFlags.Detour, Members = new[] { nameof(C3MovementState.Detour) })]
        [C3WireGroup(nameof(Flags), (ulong)C3MovementKeyFlags.Moving, Members = new[] { nameof(C3MovementState.Moving) })]
        [C3Wire(C3WireEncoding.Packed, Members = new[] { nameof(C3MovementState.Detour), nameof(C3MovementState.Moving) })]
        public C3MovementState State;
        [C3WireGroup(nameof(Flags), (ulong)C3MovementKeyFlags.Detour), C3WireQuantized(C3WireQuantization.Position)]
        public float2 DetourPosition;
        [C3WireGroup(nameof(Flags), (ulong)C3MovementKeyFlags.NewPath)]
        [C3WireGroup(nameof(Flags), C3WireWhen.NoBit, (ulong)C3MovementKeyFlags.NoTargetDirection)]
        [C3WireQuantized(C3WireQuantization.Angle)]
        public float2 TargetDirection;

        public readonly bool Has(C3MovementKeyFlags flag) => (Flags & flag) != 0;

        partial void Unmarshalled()
        {
            if (Has(C3MovementKeyFlags.Speeds) && (!math.isfinite(MoveSpeed) || MoveSpeed <= 0f ||
                    !math.isfinite(TurnSpeedRadians) || TurnSpeedRadians <= 0f))
                throw new C3WireFormatException("The movement key speeds are invalid.");
            if (Has(C3MovementKeyFlags.Exact) && (!math.all(math.isfinite(State.Position)) ||
                    !math.all(math.isfinite(State.Rotation.value)) || math.lengthsq(State.Rotation.value) < 0.000001f))
                throw new C3WireFormatException("The movement key pose is invalid.");
            if (State.Cursor > MaximumPathLength) throw new C3WireFormatException("The movement key cursor is invalid.");
        }
    }

    // An evaluated moment of a key.
    public struct C3MovementState
    {
        public float3 Position;
        public quaternion Rotation;
        public int Cursor;
        public bool Detour;
        public bool Moving;
    }

    // The static map a key's steps are held to and the unit's way across it.
    // Without a map, as in a bare test world, the steps go unclamped.
    public struct C3MovementTerrain
    {
        public BlobAssetReference<C3NavigationMapBlob> Map;
        public C3NavigationTraversalProfile Profile;
    }

    public static class C3MovementEvaluation
    {
        // A replica may be this far from the server before a correction
        // key.
        public const float PositionTolerance = 0.1f;
        public const float YawTolerance = 5f * math.PI / 180f;

        // One tick of the key's movement; path is the key's path.
        public static void Advance<TPath>(
            ref C3MovementState state,
            ref TPath path,
            in C3MovementKey key,
            in C3UnitLocomotion locomotion,
            in C3MovementTerrain terrain,
            float deltaTime)
            where TPath : struct, IC3UnitPath
        {
            if (!state.Moving)
            {
                return;
            }

            bool squadCell = key.Has(C3MovementKeyFlags.SquadCell);
            C3UnitStep step = terrain.Map.IsCreated
                ? C3UnitTerrainStep.Step(
                    ref state.Position,
                    ref state.Rotation,
                    ref path,
                    ref state.Cursor,
                    ref state.Detour,
                    key.DetourPosition,
                    key.TargetDirection,
                    squadCell,
                    locomotion,
                    deltaTime,
                    !key.Has(C3MovementKeyFlags.Unclamped),
                    terrain.Map,
                    default,
                    terrain.Profile)
                : C3UnitKinematics.Step(
                    ref state.Position,
                    ref state.Rotation,
                    ref path,
                    ref state.Cursor,
                    ref state.Detour,
                    key.DetourPosition,
                    key.TargetDirection,
                    squadCell,
                    locomotion,
                    deltaTime);
            if (step.Outcome == C3UnitStepOutcome.Arrived)
            {
                state.Moving = false;
            }
        }
    }

    // Positions go on the wire in 1/256 m, directions in 1/65536 of a turn.
    // The server snaps what it sends, so both sides evaluate the same values.
    public static class C3MovementQuantization
    {
        private const float Scale = 256f;
        private const float Turn = 2f * math.PI;

        public static int Quantize(float value) => (int)math.round(value * Scale);

        public static float Dequantize(int value) => value / Scale;

        public static float2 Snap(float2 value) =>
            new(Dequantize(Quantize(value.x)), Dequantize(Quantize(value.y)));

        public static ushort Angle(float2 direction) =>
            unchecked((ushort)(int)math.round(math.atan2(direction.x, direction.y) / Turn * 65536f));

        public static float2 Direction(ushort angle)
        {
            math.sincos(angle * (Turn / 65536f), out float sine, out float cosine);
            return new float2(sine, cosine);
        }

        public static quaternion Rotation(ushort angle) => quaternion.RotateY(angle * (Turn / 65536f));

        public static ushort Yaw(quaternion rotation) =>
            Angle(C3UnitKinematics.Facing(rotation, new float2(0f, 1f)));

        public static float2 SnapDirection(float2 direction) =>
            math.lengthsq(direction) < 0.000001f ? float2.zero : Direction(Angle(direction));
    }

    // A replica's movement keys, oldest first, on the server's timeline.
    [InternalBufferCapacity(2)]
    public struct C3MovementKeyElement : IBufferElementData
    {
        public C3MovementKey Key;
        public int PathStart;
        public int PathCount;
    }

    // The waypoints the keys of C3MovementKeyElement refer to.
    [InternalBufferCapacity(8)]
    public struct C3MovementPathPoint : IBufferElementData
    {
        public float2 Position;
    }

    // A replica's evaluation of its current key at the view tick: the state
    // at Tick and at Tick + 1, and the offset that blends a key switch.
    public struct C3MovementSample : IComponentData
    {
        public ulong KeyTick;
        public ulong Tick;
        public C3MovementState Current;
        public C3MovementState Next;
        public float3 Offset;
        public quaternion RotationOffset;
        public bool Valid;
    }

    // Enabled while the replica moves, turns, blends or has keys to reach.
    public struct C3MovementSamplingActive : IComponentData, IEnableableComponent
    {
    }
}
