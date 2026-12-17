// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Gameplay
{
    // The states an original ACL names its cycles by, the animation names
    // the unit script switches to.
    public enum C3AnimationCycleState : byte
    {
        None,
        Idle, IdleWeapon1, IdleWeapon2, IdleWeapon3,
        Walk, WalkWeapon1, WalkWeapon2, WalkWeapon3,
        AttackWeapon1, AttackWeapon2, AttackWeapon3,
        Death, DeathWeapon1, DeathWeapon2, DeathWeapon3,
        WorkWood, WorkStone, WorkFood,
        WalkWood, WalkStone, WalkFood,
        IdleWood, IdleStone, IdleFood,
        Construct,
        Transform, Rope, Fly
    }

    [Flags]
    public enum C3AnimationCycleFlags : byte
    {
        None = 0,
        RandomFrame = 1,
        RandomCycle = 2,
        Smooth = 4,
        SkipActions = 8
    }

    public enum C3AnimationStepKind : byte
    {
        Clip,
        Callback,
        TrackPoint
    }

    // The script states an ACL step calls (OnAnimationReached*).
    public enum C3AnimationCallbackKind : byte
    {
        None,
        Attack,
        AttackEnd,
        Work,
        Construct,
        Other
    }

    public readonly struct C3AnimationStepDefinition
    {
        public C3AnimationStepDefinition(C3AnimationStepKind kind, int clipName, int2 clip, int repeat,
            C3AnimationCallbackKind callback, bool moves, C3AnimationCycleState trackIdle)
        {
            Kind = kind;
            ClipName = clipName;
            Clip = clip;
            Repeat = repeat;
            Callback = callback;
            Moves = moves;
            TrackIdle = trackIdle;
        }

        public C3AnimationStepKind Kind { get; }
        // Index into C3AnimationCyclesDefinition.ClipNames; -1 for other steps.
        public int ClipName { get; }
        // Start frame and frame count in the unit's own model; a zero count
        // where the model lacks the clip, which then never plays.
        public int2 Clip { get; }
        public int Repeat { get; }
        public C3AnimationCallbackKind Callback { get; }
        // A track point's move step lets the unit walk on.
        public bool Moves { get; }
        public C3AnimationCycleState TrackIdle { get; }
    }

    public readonly struct C3AnimationCycleDefinition
    {
        public C3AnimationCycleDefinition(C3AnimationCycleState name, C3AnimationCycleState from, C3AnimationCycleFlags flags,
            bool moves, C3AnimationCycleState trackIdle, int firstStep, int stepCount)
        {
            Name = name;
            From = from;
            Flags = flags;
            Moves = moves;
            TrackIdle = trackIdle;
            FirstStep = firstStep;
            StepCount = stepCount;
        }

        public C3AnimationCycleState Name { get; }
        public C3AnimationCycleState From { get; }
        public C3AnimationCycleFlags Flags { get; }
        // The cycle's global track point: whether the unit walks while it
        // plays and the state a finished track switches to.
        public bool Moves { get; }
        public C3AnimationCycleState TrackIdle { get; }
        public int FirstStep { get; }
        public int StepCount { get; }
    }

    // A unit's ACL (data/animations/acl), inherited cycles resolved.
    public sealed class C3AnimationCyclesDefinition
    {
        public C3AnimationCyclesDefinition(int intervalMilliseconds, IReadOnlyList<C3AnimationCycleDefinition> cycles,
            IReadOnlyList<C3AnimationStepDefinition> steps, IReadOnlyList<string> clipNames)
        {
            IntervalMilliseconds = intervalMilliseconds;
            Cycles = cycles;
            Steps = steps;
            ClipNames = clipNames;
        }

        // The actor's frame interval the clips play at, before the interval
        // factor the script sets.
        public int IntervalMilliseconds { get; }
        public IReadOnlyList<C3AnimationCycleDefinition> Cycles { get; }
        public IReadOnlyList<C3AnimationStepDefinition> Steps { get; }
        public IReadOnlyList<string> ClipNames { get; }

        public void Bake(BlobBuilder builder, ref C3AnimationCyclesBlob blob)
        {
            blob.IntervalMilliseconds = IntervalMilliseconds;
            BlobBuilderArray<C3AnimationCycleBlob> cycles = builder.Allocate(ref blob.Cycles, Cycles.Count);
            for (int index = 0; index < Cycles.Count; index++)
            {
                C3AnimationCycleDefinition cycle = Cycles[index];
                cycles[index] = new C3AnimationCycleBlob
                {
                    Name = cycle.Name, From = cycle.From, Flags = cycle.Flags,
                    Moves = cycle.Moves ? (byte)1 : (byte)0, TrackIdle = cycle.TrackIdle,
                    FirstStep = checked((short)cycle.FirstStep), StepCount = checked((short)cycle.StepCount)
                };
            }

            BlobBuilderArray<C3AnimationStepBlob> steps = builder.Allocate(ref blob.Steps, Steps.Count);
            for (int index = 0; index < Steps.Count; index++)
            {
                C3AnimationStepDefinition step = Steps[index];
                steps[index] = new C3AnimationStepBlob
                {
                    Kind = step.Kind, ClipName = checked((short)step.ClipName), Clip = step.Clip,
                    Repeat = checked((short)math.max(step.Repeat, 1)), Callback = step.Callback,
                    Moves = step.Moves ? (byte)1 : (byte)0, TrackIdle = step.TrackIdle
                };
            }

            BlobBuilderArray<FixedString32Bytes> names = builder.Allocate(ref blob.ClipNames, ClipNames.Count);
            for (int index = 0; index < ClipNames.Count; index++)
                names[index] = new FixedString32Bytes(ClipNames[index]);
        }
    }

    public struct C3AnimationCyclesBlob
    {
        public int IntervalMilliseconds;
        public BlobArray<C3AnimationCycleBlob> Cycles;
        public BlobArray<C3AnimationStepBlob> Steps;
        public BlobArray<FixedString32Bytes> ClipNames;
    }

    public struct C3AnimationCycleBlob
    {
        public C3AnimationCycleState Name;
        public C3AnimationCycleState From;
        public C3AnimationCycleFlags Flags;
        public byte Moves;
        public C3AnimationCycleState TrackIdle;
        public short FirstStep;
        public short StepCount;
    }

    public struct C3AnimationStepBlob
    {
        public C3AnimationStepKind Kind;
        public short ClipName;
        public int2 Clip;
        public short Repeat;
        public C3AnimationCallbackKind Callback;
        public byte Moves;
        public C3AnimationCycleState TrackIdle;
    }
}
