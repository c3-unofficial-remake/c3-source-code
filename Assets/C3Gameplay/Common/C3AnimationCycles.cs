// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Gameplay
{
    // Where a unit is in its ACL: the state it is in and the step of the
    // cycle that plays.
    public struct C3AnimationCursor
    {
        public C3AnimationCycleState State;
        // -1 where the ACL has no cycle for the state.
        public short Cycle;
        public short Step;
        // Frames left of the clip step under way; 0 before it starts.
        public int FramesLeft;
        // The last track point lets the unit walk.
        public byte Moves;
        // A walk entered through a transition: its own cycle loops at the
        // actor's interval (C3AnimationCycles.LoopsUnfactored).
        public byte Unfactored;
    }

    // A unit's place in its ACL on the authority. Combat advances it through
    // an attack; C3AnimationStateSystem everywhere else.
    [C3Catalogs.C3ScriptComponent]
    public struct C3AnimationRuntime : IComponentData
    {
        public C3AnimationCursor Cursor;
        public uint FrameCreditMilliseconds32;
        // The callbacks this tick played, for the work and construction
        // they advance (C3SurfaceGatherDecisionSystem, C3ConstructionSystem).
        public C3AnimationEvents Events;
    }

    [Flags]
    public enum C3AnimationEvents : byte
    {
        None = 0,
        Attack = 1,
        AttackEnd = 2,
        Work = 4,
        Construct = 8,
        // A transition reached its state's own cycle, or that cycle repeated.
        CycleEnd = 16
    }

    // The original's ACL engine: a switch to a state plays the cycle listed
    // for the state playing, else the state's own cycle; a cycle's steps
    // play in order, and once they end the state's own cycle repeats.
    public static class C3AnimationCycles
    {
        public static int Find(ref C3AnimationCyclesBlob animationCycles, C3AnimationCycleState target, C3AnimationCycleState from)
        {
            int own = -1;
            for (int index = 0; index < animationCycles.Cycles.Length; index++)
            {
                ref C3AnimationCycleBlob cycle = ref animationCycles.Cycles[index];
                if (cycle.Name != target) continue;
                if (cycle.From == from) return index;
                if (cycle.From == target) own = index;
            }

            return own;
        }

        // The unit script switches to a state only where the model has its
        // clip: an ACL cycle whose clips the model lacks does not count.
        public static bool Has(ref C3AnimationCyclesBlob animationCycles, C3AnimationCycleState state)
        {
            int cycle = Find(ref animationCycles, state, state);
            if (cycle < 0) return false;
            ref C3AnimationCycleBlob row = ref animationCycles.Cycles[cycle];
            for (int index = 0; index < row.StepCount; index++)
                if (animationCycles.Steps[row.FirstStep + index].Kind == C3AnimationStepKind.Clip &&
                    animationCycles.Steps[row.FirstStep + index].Clip.y > 0)
                    return true;
            return false;
        }

        // The frames a switch to `state` plays before the state's own cycle;
        // 0 where the ACL lists no transition from `from`.
        public static int TransitionFrames(ref C3AnimationCyclesBlob animationCycles, C3AnimationCycleState state, C3AnimationCycleState from)
        {
            int cycle = Find(ref animationCycles, state, from);
            return cycle >= 0 && animationCycles.Cycles[cycle].From != animationCycles.Cycles[cycle].Name ? Frames(ref animationCycles, cycle) : 0;
        }

        public static bool IsDeath(C3AnimationCycleState state) =>
            state is >= C3AnimationCycleState.Death and <= C3AnimationCycleState.DeathWeapon3;

        public static bool IsWalk(C3AnimationCycleState state) => state is C3AnimationCycleState.Walk or C3AnimationCycleState.WalkWeapon1 or
            C3AnimationCycleState.WalkWeapon2 or C3AnimationCycleState.WalkWeapon3 or C3AnimationCycleState.WalkWood or C3AnimationCycleState.WalkStone or
            C3AnimationCycleState.WalkFood;

        private static bool IsWeaponState(C3AnimationCycleState state) => state is C3AnimationCycleState.WalkWeapon1 or C3AnimationCycleState.WalkWeapon2 or
            C3AnimationCycleState.WalkWeapon3 or C3AnimationCycleState.IdleWeapon1 or C3AnimationCycleState.IdleWeapon2 or C3AnimationCycleState.IdleWeapon3 || IsAttack(state);

        public static bool IsAttack(C3AnimationCycleState state) =>
            state is C3AnimationCycleState.AttackWeapon1 or C3AnimationCycleState.AttackWeapon2 or C3AnimationCycleState.AttackWeapon3;

        public static C3AnimationCycleState Attack(int slot) => (C3AnimationCycleState)((int)C3AnimationCycleState.AttackWeapon1 + math.clamp(slot, 0, 2));

        // The milliseconds a frame takes in a state: a walk plays at the
        // unit's walkintervalfactor, anything else at the actor's interval.
        public static int IntervalMilliseconds(ref C3AnimationCyclesBlob animationCycles, C3AnimationCycleState state, float walkAnimationRate) =>
            IsWalk(state) ? FactorInterval(animationCycles.IntervalMilliseconds, walkAnimationRate)
                : math.max(1, animationCycles.IntervalMilliseconds);

        // As above where the cursor plays: an unfactored walk's own cycle
        // plays at the actor's interval.
        public static int IntervalMilliseconds(ref C3AnimationCyclesBlob animationCycles, in C3AnimationCursor cursor, float walkAnimationRate) =>
            cursor.Unfactored != 0 && cursor.Cycle >= 0 && cursor.Cycle == Find(ref animationCycles, cursor.State, cursor.State)
                ? math.max(1, animationCycles.IntervalMilliseconds)
                : IntervalMilliseconds(ref animationCycles, cursor.State, walkAnimationRate);

        // The unit script takes the walkintervalfactor only on the switch
        // that starts the walk clip: a walk whose cycle opens with a
        // transition (prepare{N}, unprepare{N}, trans{NM}) plays those steps
        // at the factor, and the next tag switch, with the walk clip already
        // playing, resets it to 1 for the loop. Picking up a target to
        // approach sets the factor again. Measured in the original's editor.
        public static bool LoopsUnfactored(ref C3AnimationCyclesBlob animationCycles, C3AnimationCycleState state, int cycle, bool approaching) =>
            !approaching && IsWalk(state) && cycle >= 0 && animationCycles.Cycles[cycle].From != state;

        // The original plays a clip whose object has an interval factor at
        // Round(interval / factor) whole milliseconds per frame, rounding
        // half to even (33 ms: 26 at 1.25, 16 at 2).
        public static int FactorInterval(int intervalMilliseconds, float factor) =>
            factor > 0f ? math.max(1, (int)Math.Round(intervalMilliseconds / (double)factor, MidpointRounding.ToEven))
                : math.max(1, intervalMilliseconds);

        // Whether a combat phase walks the unit. An approach whose path came
        // back unreachable leaves the unit standing in place, its activity
        // idle, with the approach kept so that it plans again only when the
        // target moves: it stands, and walking there was a run, or on a
        // horse a gallop, in place.
        public static bool CombatWalks(C3CombatPhase phase, bool standing) =>
            phase == C3CombatPhase.Retreating || phase == C3CombatPhase.Approaching && !standing;

        // The state the unit script switches to for what the unit does: work
        // and construct, then the carried resource, then the drawn weapon's
        // idle{N} and walk{N} where the ACL has them, else idle and walk. A
        // unit that stands takes idle{N} only from a weapon's state: the
        // script picks the idle from the clip playing, and a plain walk or
        // idle maps to plain idle whatever weapon is drawn.
        public static C3AnimationCycleState Select(ref C3AnimationCyclesBlob animationCycles, bool moving, C3AnimationCycleState work, C3AnimationCycleState carrying,
            byte readySlot, C3AnimationCycleState playing)
        {
            if (work != C3AnimationCycleState.None && Has(ref animationCycles, work)) return work;
            if (carrying != C3AnimationCycleState.None)
            {
                C3AnimationCycleState cargo = moving ? (C3AnimationCycleState)((int)carrying - (int)C3AnimationCycleState.IdleWood + (int)C3AnimationCycleState.WalkWood) : carrying;
                if (Has(ref animationCycles, cargo)) return cargo;
            }

            if (readySlot > 0 && (moving || IsWeaponState(playing)))
            {
                C3AnimationCycleState stance = (C3AnimationCycleState)((int)(moving ? C3AnimationCycleState.WalkWeapon1 : C3AnimationCycleState.IdleWeapon1) + math.min(readySlot - 1, 2));
                if (Has(ref animationCycles, stance)) return stance;
            }

            return moving ? C3AnimationCycleState.Walk : C3AnimationCycleState.Idle;
        }

        // A unit in a walk the ACL holds still: a transition's clips before
        // its track point lets it walk on.
        public static bool Holds(in C3AnimationCursor cursor) => cursor.Moves == 0 && IsWalk(cursor.State);

        // Switches to `target` where it differs from the state playing.
        public static bool Switch(ref C3AnimationCyclesBlob animationCycles, ref C3AnimationRuntime runtime, C3AnimationCycleState target)
        {
            if (target == runtime.Cursor.State) return false;
            runtime.Cursor = Start(ref animationCycles, target, runtime.Cursor.State);
            int frames = 0;
            runtime.Events |= Play(ref animationCycles, ref runtime.Cursor, ref frames);
            return true;
        }

        // Advances through every callback on the way, and returns them.
        public static C3AnimationEvents Play(ref C3AnimationCyclesBlob animationCycles, ref C3AnimationCursor cursor, ref int frames)
        {
            C3AnimationEvents played = C3AnimationEvents.None;
            for (int guard = 0; guard < 16; guard++)
            {
                C3AnimationEvents events = Advance(ref animationCycles, ref cursor, ref frames);
                played |= events;
                if ((events & (C3AnimationEvents.Attack | C3AnimationEvents.AttackEnd | C3AnimationEvents.Work |
                        C3AnimationEvents.Construct)) == 0)
                    break;
            }

            return played;
        }

        public static C3AnimationCursor Start(ref C3AnimationCyclesBlob animationCycles, C3AnimationCycleState state, C3AnimationCycleState from)
        {
            int cycle = Find(ref animationCycles, state, from);
            return new C3AnimationCursor
            {
                State = state,
                Cycle = (short)cycle,
                Moves = cycle < 0 || animationCycles.Cycles[cycle].Moves != 0 ? (byte)1 : (byte)0,
                Unfactored = LoopsUnfactored(ref animationCycles, state, cycle, false) ? (byte)1 : (byte)0
            };
        }

        // Plays up to `frames` frames, and the callbacks and track points due
        // on the way. Stops after a callback, which the caller handles first:
        // the frames not played stay in `frames`.
        public static C3AnimationEvents Advance(ref C3AnimationCyclesBlob animationCycles, ref C3AnimationCursor cursor, ref int frames)
        {
            if (cursor.Cycle < 0) return C3AnimationEvents.None;
            C3AnimationEvents events = C3AnimationEvents.None;
            // A loop that plays no frames (callbacks alone, or clips the
            // model lacks) repeats at most once per call.
            bool looped = false;
            int framesAtLoop = -1;
            while (true)
            {
                ref C3AnimationCycleBlob cycle = ref animationCycles.Cycles[cursor.Cycle];
                if (cursor.Step >= cycle.StepCount)
                {
                    int own = Find(ref animationCycles, cursor.State, cursor.State);
                    if (own < 0 || looped && cursor.Cycle == own && (frames == 0 || frames == framesAtLoop))
                        return events;
                    if (cursor.Cycle == own)
                    {
                        looped = true;
                        framesAtLoop = frames;
                    }
                    cursor.Cycle = (short)own;
                    cursor.Step = 0;
                    cursor.FramesLeft = 0;
                    cursor.Moves = animationCycles.Cycles[own].Moves;
                    events |= C3AnimationEvents.CycleEnd;
                    continue;
                }

                ref C3AnimationStepBlob step = ref animationCycles.Steps[cycle.FirstStep + cursor.Step];
                switch (step.Kind)
                {
                    case C3AnimationStepKind.Clip:
                        if (step.Clip.y == 0)
                        {
                            cursor.Step++;
                            continue;
                        }

                        if (cursor.FramesLeft == 0) cursor.FramesLeft = step.Clip.y * step.Repeat;
                        int played = math.min(frames, cursor.FramesLeft);
                        cursor.FramesLeft -= played;
                        frames -= played;
                        if (cursor.FramesLeft > 0) return events;
                        cursor.Step++;
                        continue;
                    case C3AnimationStepKind.TrackPoint:
                        cursor.Moves = step.Moves;
                        cursor.Step++;
                        continue;
                    default:
                        cursor.Step++;
                        C3AnimationEvents callback = step.Callback switch
                        {
                            C3AnimationCallbackKind.Attack => C3AnimationEvents.Attack,
                            C3AnimationCallbackKind.AttackEnd => C3AnimationEvents.AttackEnd,
                            C3AnimationCallbackKind.Work => C3AnimationEvents.Work,
                            C3AnimationCallbackKind.Construct => C3AnimationEvents.Construct,
                            _ => C3AnimationEvents.None
                        };
                        if (callback == C3AnimationEvents.None) continue;
                        return events | callback;
                }
            }
        }

        // Frames a cycle's clips take before its first callback of `kind`, or
        // all of them; how long a transition holds the unit.
        public static int Frames(ref C3AnimationCyclesBlob animationCycles, int cycle, C3AnimationCallbackKind until = C3AnimationCallbackKind.None)
        {
            if (cycle < 0) return 0;
            ref C3AnimationCycleBlob row = ref animationCycles.Cycles[cycle];
            int frames = 0;
            for (int index = 0; index < row.StepCount; index++)
            {
                ref C3AnimationStepBlob step = ref animationCycles.Steps[row.FirstStep + index];
                if (step.Kind == C3AnimationStepKind.Callback && until != C3AnimationCallbackKind.None && step.Callback == until)
                    return frames;
                if (step.Kind == C3AnimationStepKind.Clip) frames += step.Clip.y * step.Repeat;
            }

            return frames;
        }

        // The clip playing `elapsed` frames after the switch into `cycle`
        // (its first frame and count), the frames from the switch to its
        // start, and to the next clip. `release` is the frame the attack
        // callback fired at, infinite until it has: the clip before it holds
        // its last frame until then, and the rest follow from it.
        public static int2 ClipAt(ref C3AnimationCyclesBlob animationCycles, int cycle, C3AnimationCycleState state, double elapsed, double release,
            out double clipStart, out double nextClip)
        {
            clipStart = 0;
            nextClip = double.PositiveInfinity;
            int2 clip = default;
            if (cycle < 0) return clip;
            int own = Find(ref animationCycles, state, state);
            double at = 0;
            while (true)
            {
                ref C3AnimationCycleBlob row = ref animationCycles.Cycles[cycle];
                bool isOwn = cycle == own;
                int loopFrames = isOwn ? Frames(ref animationCycles, cycle) : 0;
                // An attack plays its cycle once and holds its last frame
                // until the next attack restarts it, and a death holds its
                // corpse's last frame for good, however late a replica first
                // draws it; other loops repeat, and skip their whole loops
                // at once.
                bool once = isOwn && (IsDeath(state) || HasCallback(ref animationCycles, cycle));
                if (isOwn && !once && loopFrames > 0 && elapsed - at >= loopFrames)
                    at += math.floor((elapsed - at) / loopFrames) * loopFrames;
                for (int index = 0; index < row.StepCount; index++)
                {
                    ref C3AnimationStepBlob step = ref animationCycles.Steps[row.FirstStep + index];
                    if (step.Kind == C3AnimationStepKind.Callback && step.Callback == C3AnimationCallbackKind.Attack)
                    {
                        if (release > elapsed)
                            return clip;
                        at = math.max(at, release);
                        release = double.PositiveInfinity;
                        continue;
                    }

                    if (step.Kind != C3AnimationStepKind.Clip || step.Clip.y == 0) continue;
                    double end = at + step.Clip.y * step.Repeat;
                    clip = step.Clip;
                    clipStart = at;
                    if (elapsed < end)
                    {
                        // A loop of one clip repeats as the renderer loops it.
                        nextClip = isOwn && !once && loopFrames == step.Clip.y * step.Repeat
                            ? double.PositiveInfinity
                            : end;
                        return clip;
                    }

                    at = end;
                }

                if (own < 0 || isOwn && (once || loopFrames == 0)) return clip;
                cycle = own;
            }
        }

        private static bool HasCallback(ref C3AnimationCyclesBlob animationCycles, int cycle)
        {
            ref C3AnimationCycleBlob row = ref animationCycles.Cycles[cycle];
            for (int index = 0; index < row.StepCount; index++)
                if (animationCycles.Steps[row.FirstStep + index].Kind == C3AnimationStepKind.Callback &&
                    animationCycles.Steps[row.FirstStep + index].Callback == C3AnimationCallbackKind.Attack)
                    return true;
            return false;
        }
    }
}
