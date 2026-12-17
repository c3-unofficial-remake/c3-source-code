// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Globalization;
using System.IO;
using C3Gameplay;
using C3Assets;
using UnityEngine;

namespace C3Objects
{
    internal readonly struct C3ResolvedUnitMotion
    {
        public C3ResolvedUnitMotion(
            C3UnitMotionDefinition definition,
            string animationName)
        {
            Definition = definition;
            AnimationName = animationName;
        }

        public C3UnitMotionDefinition Definition { get; }
        public string AnimationName { get; }

        public static C3ResolvedUnitMotion None => new(default, "walk");
    }

    internal readonly struct C3ObjectAnimationRange
    {
        public C3ObjectAnimationRange(int startFrame, int endFrame)
        {
            StartFrame = startFrame;
            EndFrame = endFrame;
        }

        public int StartFrame { get; }
        public int EndFrame { get; }

        public static C3ObjectAnimationRange None => new(0, 0);
    }

    internal readonly struct C3NamedObjectAnimationRange
    {
        public C3NamedObjectAnimationRange(
            string name,
            C3ObjectAnimationRange range)
        {
            Name = name;
            Range = range;
        }

        public string Name { get; }
        public C3ObjectAnimationRange Range { get; }
    }

    internal sealed class C3ObjectAnimationLibrary
    {
        [C3Runtime.C3ProcessShared("the empty library, never changed")]
        private static readonly C3ObjectAnimationLibrary Empty = new(
            Array.Empty<C3NamedObjectAnimationRange>());
        private readonly Dictionary<string, C3ObjectAnimationRange> byName;
        private readonly string? defaultName;

        public C3ObjectAnimationLibrary(
            IReadOnlyList<C3NamedObjectAnimationRange> clips,
            string? defaultName = null)
        {
            this.defaultName = defaultName;
            Clips = Array.AsReadOnly(clips.ToArray());
            byName = new Dictionary<string, C3ObjectAnimationRange>(
                clips.Count,
                StringComparer.OrdinalIgnoreCase);
            System.Text.StringBuilder key = new();
            foreach (C3NamedObjectAnimationRange clip in clips)
            {
                if (string.IsNullOrWhiteSpace(clip.Name))
                {
                    throw new InvalidDataException("Animation name is empty.");
                }

                if (!byName.TryAdd(clip.Name, clip.Range))
                {
                    throw new InvalidDataException(
                        $"Animation '{clip.Name}' is defined more than once.");
                }

                key.Append(clip.Name);
                key.Append(':');
                key.Append(clip.Range.StartFrame);
                key.Append('-');
                key.Append(clip.Range.EndFrame);
                key.Append('|');
            }

            if (defaultName != null) key.Append("default:").Append(defaultName);
            CacheKey = key.ToString();
            ByName = new ReadOnlyDictionary<string, C3ObjectAnimationRange>(byName);
        }

        public IReadOnlyList<C3NamedObjectAnimationRange> Clips { get; }

        public IReadOnlyDictionary<string, C3ObjectAnimationRange> ByName { get; }

        public string CacheKey { get; }

        public C3ObjectAnimationRange Default =>
            defaultName != null && byName.TryGetValue(defaultName, out C3ObjectAnimationRange named) ? named :
            Resolve("idle", Clips.Count == 0 ? C3ObjectAnimationRange.None :
                Clips[0].Range);

        // The library playing this clip, where it has it, by default.
        public C3ObjectAnimationLibrary WithDefault(string name) =>
            byName.ContainsKey(name) ? new C3ObjectAnimationLibrary(Clips, name) : this;

        public C3ObjectAnimationRange Movement(string requestedName) =>
            Resolve(requestedName, Resolve("walk", Default));

        public C3ObjectAnimationRange Resolve(
            string name,
            C3ObjectAnimationRange fallback) =>
            byName.TryGetValue(name, out C3ObjectAnimationRange clip)
                ? clip
                : fallback;

        public static C3ObjectAnimationLibrary None => Empty;
    }

    internal readonly struct C3ObjectAnimationClip
    {
        public C3ObjectAnimationClip(int startFrame, int frameCount)
        {
            StartFrame = startFrame;
            FrameCount = frameCount;
        }

        public int StartFrame { get; }
        public int FrameCount { get; }

        public static C3ObjectAnimationClip SingleFrame => new(0, 1);
    }

    internal sealed class C3ObjectAnimationClipLibrary
    {
        [C3Runtime.C3ProcessShared("the empty library, never changed")]
        private static readonly C3ObjectAnimationClipLibrary Empty = new(
            Array.Empty<C3NamedObjectAnimationClip>(),
            C3ObjectAnimationClip.SingleFrame,
            C3ObjectAnimationClip.SingleFrame);
        private readonly Dictionary<string, C3ObjectAnimationClip> byName;

        public C3ObjectAnimationClipLibrary(
            IReadOnlyList<C3NamedObjectAnimationClip> clips,
            C3ObjectAnimationClip defaultClip,
            C3ObjectAnimationClip movementClip)
        {
            Clips = clips;
            Default = defaultClip;
            Movement = movementClip;
            byName = new Dictionary<string, C3ObjectAnimationClip>(
                clips.Count,
                StringComparer.OrdinalIgnoreCase);
            foreach (C3NamedObjectAnimationClip clip in clips)
            {
                byName.Add(clip.Name, clip.Clip);
            }
        }

        public IReadOnlyList<C3NamedObjectAnimationClip> Clips { get; }
        public C3ObjectAnimationClip Default { get; }
        public C3ObjectAnimationClip Movement { get; }

        public C3ObjectAnimationClip Resolve(
            string name,
            C3ObjectAnimationClip fallback) =>
            byName.TryGetValue(name, out C3ObjectAnimationClip clip)
                ? clip
                : fallback;

        public C3ObjectAnimationClip ResolvePrefix(
            string prefix,
            C3ObjectAnimationClip fallback)
        {
            foreach (C3NamedObjectAnimationClip clip in Clips)
            {
                if (clip.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return clip.Clip;
                }
            }

            return fallback;
        }

        public static C3ObjectAnimationClipLibrary None => Empty;
    }

    internal readonly struct C3NamedObjectAnimationClip
    {
        public C3NamedObjectAnimationClip(
            string name,
            C3ObjectAnimationClip clip)
        {
            Name = name;
            Clip = clip;
        }

        public string Name { get; }
        public C3ObjectAnimationClip Clip { get; }
    }

    internal readonly struct C3CombatPresentationMetadata
    {
        public C3CombatPresentationMetadata(
            int animationIntervalMilliseconds,
            bool keepsReadyStance = true,
            int chargeIntervalMilliseconds = 0)
        {
            AnimationIntervalMilliseconds = animationIntervalMilliseconds;
            KeepsReadyStance = keepsReadyStance;
            ChargeIntervalMilliseconds = chargeIntervalMilliseconds;
        }

        public int AnimationIntervalMilliseconds { get; }
        public bool KeepsReadyStance { get; }
        public int ChargeIntervalMilliseconds { get; }
    }

    internal sealed class C3ObjectAnimationCatalog
    {
        private readonly C3AssetSet assets;
        private readonly Dictionary<string, C3AnimationCycleLibraryRow> animationCycleLibraries =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, C3ResolvedUnitMotion> unitMotion;
        private readonly Dictionary<string, C3ObjectAnimationLibrary>
            animationLibraries;
        private readonly object sync = new();
        // The clip and state names the original's scripts use; empty for a
        // catalog that only resolves actors' clips.
        private readonly C3World.C3AnimationNames names;
        private readonly IReadOnlyCollection<string> readyStanceClips;

        public C3ObjectAnimationCatalog(C3AssetSet assets, C3World.C3AnimationNames names = default)
        {
            this.assets = assets;
            this.names = names;
            // Enumerable.Contains keeps the set's lookup and comparer.
            readyStanceClips = new HashSet<string>(names.ReadyStance ?? Array.Empty<string>(),
                StringComparer.OrdinalIgnoreCase);
            foreach (C3AnimationCycleLibraryRow library in assets.Of("objects").CycleLibraries)
                animationCycleLibraries[library.Name] = library;
            unitMotion = new Dictionary<string, C3ResolvedUnitMotion>(
                StringComparer.OrdinalIgnoreCase);
            animationLibraries = new Dictionary<string, C3ObjectAnimationLibrary>(
                StringComparer.OrdinalIgnoreCase);
        }

        public C3ResolvedUnitMotion ResolveUnitMotion(string propertyPath)
        {
            if (string.IsNullOrWhiteSpace(propertyPath))
            {
                throw new ArgumentException("Object property path is empty", nameof(propertyPath));
            }

            lock (sync)
            {
                if (unitMotion.TryGetValue(propertyPath, out C3ResolvedUnitMotion cached))
                {
                    return cached;
                }

                C3MovePropertyRow moveProperty = assets.Object(propertyPath).MoveProperty;
                C3RotatePropertyRow rotateProperty = assets.Object(propertyPath).RotateProperty;
                float moveStep = moveProperty.MoveStep;
                int moveIntervalMilliseconds = moveProperty.MoveStepInterval;
                float arrivalDistance = moveProperty.EpsilonDistance;
                float turnStepDegrees = rotateProperty.TurnStep;
                int turnIntervalMilliseconds = rotateProperty.TurnStepInterval;
                // Stationary aiming and docking use the authored angular tolerance.
                float directionSnapCosineThreshold = Mathf.Cos(rotateProperty.EpsilonAngle * Mathf.Deg2Rad);
                string walk = names.Walk ?? throw new InvalidOperationException("The catalog has no animation names.");
                string animationName = walk;

                C3FrameAnimationPropertyRow frameAnimationProperty = assets.Object(propertyPath).FrameAnimationProperty;
                string cycleLibraryName = frameAnimationProperty.FrameAnimationCyclesLibName;
                if (!string.IsNullOrEmpty(cycleLibraryName) &&
                    animationCycleLibraries.TryGetValue(
                        cycleLibraryName,
                        out C3AnimationCycleLibraryRow cycleReference))
                {
                    C3AnimationCycleLibraryRow library = cycleReference.Checked();
                    C3AnimationCycleRow? cycle = FindSteadyWalkCycle(library.Cycles, walk);
                    C3AnimationCycleActionRow? trackPoint = FindAction(
                        cycle,
                        C3AnimationCycleActionType.TrackPoint);
                    if (trackPoint.HasValue)
                    {
                        float activeMoveStep = trackPoint.Value.TrackPointMoveStep;
                        float activeTurnStep = trackPoint.Value.TrackPointTurnStep;
                        if (activeMoveStep > 0f)
                        {
                            moveStep = activeMoveStep;
                        }

                        if (activeTurnStep > 0f)
                        {
                            turnStepDegrees = activeTurnStep;
                        }
                    }

                    C3AnimationCycleActionRow? animation = FindAction(
                        cycle,
                        C3AnimationCycleActionType.Animation);
                    if (animation.HasValue &&
                        !string.IsNullOrEmpty(animation.Value.AnimationName))
                    {
                        animationName = animation.Value.AnimationName;
                    }
                }

                C3ResolvedUnitMotion resolved =
                    moveStep > 0f &&
                    moveIntervalMilliseconds > 0 &&
                    turnStepDegrees > 0f &&
                    turnIntervalMilliseconds > 0
                        ? new C3ResolvedUnitMotion(
                            new C3UnitMotionDefinition(
                                moveStep,
                                moveIntervalMilliseconds,
                                turnStepDegrees * Mathf.Deg2Rad,
                                turnIntervalMilliseconds,
                                arrivalDistance,
                                directionSnapCosineThreshold),
                            animationName)
                        : C3ResolvedUnitMotion.None;
                unitMotion.Add(propertyPath, resolved);
                return resolved;
            }
        }

        // An actor's clips: the row's own where it says them, else its
        // animation table's. Actors that say the same clips share one
        // library, as actors of one table do.
        public C3ObjectAnimationLibrary ResolveAnimations(in C3ActorRow actor)
        {
            if (actor.Clips is not { Count: > 0 } rows) return ResolveAnimations(actor.Animations);
            var clips = new List<C3NamedObjectAnimationRange>(rows.Count);
            var key = new System.Text.StringBuilder("clips");
            foreach (C3AnimationClipRow row in rows)
            {
                if (string.IsNullOrWhiteSpace(row.Name) || row.First < 0 || row.Last < row.First)
                    throw new InvalidDataException($"Actor {actor.LODActorName} has an invalid clip '{row.Name}'.");
                clips.Add(new C3NamedObjectAnimationRange(row.Name, new C3ObjectAnimationRange(row.First, row.Last)));
                key.Append('\n').Append(row.Name).Append(' ').Append(row.First).Append(' ').Append(row.Last);
            }
            lock (sync)
            {
                string cacheKey = key.ToString();
                if (!animationLibraries.TryGetValue(cacheKey, out C3ObjectAnimationLibrary library))
                    animationLibraries.Add(cacheKey, library = new C3ObjectAnimationLibrary(clips));
                return library;
            }
        }

        private C3ObjectAnimationLibrary ResolveAnimations(
            C3AssetRef<C3AnimationTableAsset> animationTable)
        {
            if (!animationTable.IsValid)
            {
                return C3ObjectAnimationLibrary.None;
            }

            string cacheKey = animationTable.Path.Value ??
                throw new InvalidDataException("animation table path is missing");
            lock (sync)
            {
                if (animationLibraries.TryGetValue(
                        cacheKey,
                        out C3ObjectAnimationLibrary cached))
                {
                    return cached;
                }

                string path = assets.File(animationTable.Path);
                C3ObjectAnimationLibrary resolved = ParseAnimationTable(
                    animationTable.Path, File.ReadAllLines(path), assets.Of("objects").AnimationFixes);
                animationLibraries.Add(cacheKey, resolved);
                return resolved;
            }
        }

        // A weapon's attack timing beyond its ACL (ResolveAnimationCycles): the frame
        // interval an attack plays at (the script's 0.8 interval factor), the
        // walk interval a charge raises it in, and whether it keeps the
        // weapon drawn after.
        public C3CombatPresentationMetadata ResolveCombatPresentation(
            string objectSid,
            string propertyPath,
            in C3ActorRow actor,
            int sourceSlot,
            float walkAnimationRate = 1f)
        {
            int actorIntervalMilliseconds = actor.Interval;
            if (sourceSlot is < 0 or > 3 || actorIntervalMilliseconds <= 0 ||
                !actor.HasAnimations)
            {
                throw new InvalidDataException(
                    $"Combat presentation for '{objectSid}' slot {sourceSlot} " +
                    "has invalid actor data.");
            }

            C3FrameAnimationPropertyRow frameAnimation = assets.Object(propertyPath).FrameAnimationProperty;
            if (string.IsNullOrWhiteSpace(
                    frameAnimation.FrameAnimationCyclesLibName) ||
                !animationCycleLibraries.TryGetValue(
                    frameAnimation.FrameAnimationCyclesLibName,
                    out C3AnimationCycleLibraryRow cycleReference))
            {
                throw new InvalidDataException(
                    $"Combat object '{objectSid}' has no animation cycle library.");
            }

            string[] attacks = names.Attacks ?? Array.Empty<string>();
            string cycleName = sourceSlot < attacks.Length ? attacks[sourceSlot] : $"weapon {sourceSlot}";
            C3AnimationCycleRow? steady = null;
            // Inherited cycles come first; the last match is the one played.
            foreach (C3AnimationCycleRow cycle in cycleReference.Checked().Cycles)
                if (cycle.Name.Equals(cycleName, StringComparison.OrdinalIgnoreCase) &&
                    cycle.From.Equals(cycleName, StringComparison.OrdinalIgnoreCase))
                    steady = cycle;
            if (steady?.Items.Values is not { } actions)
                throw new InvalidDataException(
                    $"Combat object '{objectSid}' has no steady '{cycleName}' cycle.");
            int releaseIndex = -1;
            int endIndex = -1;
            for (int index = 0; index < actions.Count; index++)
            {
                if (actions[index].Action != C3AnimationCycleActionType.ExecuteState) continue;
                if (actions[index].ExecuteStateName.Equals(names.AttackCallback,
                        StringComparison.OrdinalIgnoreCase))
                    releaseIndex = releaseIndex < 0 ? index : throw new InvalidDataException(
                        $"Combat cycle '{objectSid}/{cycleName}' repeats its release callback.");
                else if (actions[index].ExecuteStateName.Equals(names.AttackEndCallback,
                             StringComparison.OrdinalIgnoreCase))
                    endIndex = endIndex < 0 ? index : throw new InvalidDataException(
                        $"Combat cycle '{objectSid}/{cycleName}' repeats its end callback.");
            }

            if (releaseIndex < 0 || endIndex <= releaseIndex || endIndex != actions.Count - 1)
                throw new InvalidDataException(
                    $"Combat cycle '{objectSid}/{cycleName}' has invalid callback ordering.");
            int interval = checked((int)Math.Round(actorIntervalMilliseconds * 1.25, MidpointRounding.AwayFromZero));
            return new C3CombatPresentationMetadata(interval,
                KeepsReadyStance(actions, endIndex, ResolveAnimations(actor).ByName),
                C3AnimationCycles.FactorInterval(actorIntervalMilliseconds, walkAnimationRate > 0f ? walkAnimationRate : 1f));
        }

        // The end callback's attack attempt leaves move_idle, and the
        // original picks idle{N} only when the clip playing is one of the
        // ready-stance clips; any other clip (an archer's attack{N}after,
        // the officer's attackpause0) falls back to plain idle, which lowers
        // the weapon. A clip the model lacks never plays, so the one before
        // it counts.
        private bool KeepsReadyStance(
            IReadOnlyList<C3AnimationCycleActionRow> actions,
            int endIndex,
            IReadOnlyDictionary<string, C3ObjectAnimationRange> ranges)
        {
            for (int index = endIndex - 1; index >= 0; index--)
            {
                C3AnimationCycleActionRow action = actions[index];
                if (action.Action == C3AnimationCycleActionType.Animation &&
                    ranges.ContainsKey(action.AnimationName))
                    return readyStanceClips.Contains(action.AnimationName);
            }

            return true;
        }

        // The unit's ACL as data: each cycle a state plays coming from
        // another, its options and steps, clips resolved in the unit's model.
        // A later cycle with the same state and source replaces an earlier
        // one, as inherited cycles come first. Cycles of states the script
        // never switches to are left out.
        public C3AnimationCyclesDefinition? ResolveAnimationCycles(string propertyPath, in C3ActorRow actor)
        {
            string libraryName = assets.Object(propertyPath).FrameAnimationProperty.FrameAnimationCyclesLibName;
            if (string.IsNullOrWhiteSpace(libraryName) ||
                !animationCycleLibraries.TryGetValue(libraryName, out C3AnimationCycleLibraryRow reference))
                return null;
            IReadOnlyDictionary<string, C3ObjectAnimationRange> ranges = ResolveAnimations(actor).ByName;
            var latest = new Dictionary<(C3AnimationCycleState, C3AnimationCycleState), C3AnimationCycleRow>();
            var order = new List<(C3AnimationCycleState, C3AnimationCycleState)>();
            foreach (C3AnimationCycleRow cycle in reference.Checked().Cycles)
            {
                if (!TryState(cycle.Name, out C3AnimationCycleState name) || !TryState(cycle.From, out C3AnimationCycleState from))
                    continue;
                if (!latest.ContainsKey((name, from))) order.Add((name, from));
                latest[(name, from)] = cycle;
            }

            var cycles = new List<C3AnimationCycleDefinition>(order.Count);
            var steps = new List<C3AnimationStepDefinition>();
            var clipNames = new List<string>();
            var clipIndices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach ((C3AnimationCycleState name, C3AnimationCycleState from) in order)
            {
                C3AnimationCycleRow cycle = latest[(name, from)];
                int first = steps.Count;
                foreach (C3AnimationCycleActionRow action in cycle.Items.Values ?? Array.Empty<C3AnimationCycleActionRow>())
                {
                    switch (action.Action)
                    {
                        case C3AnimationCycleActionType.Animation:
                            if (!clipIndices.TryGetValue(action.AnimationName, out int clipName))
                            {
                                clipName = clipNames.Count;
                                clipIndices.Add(action.AnimationName, clipName);
                                clipNames.Add(action.AnimationName);
                            }

                            steps.Add(new C3AnimationStepDefinition(C3AnimationStepKind.Clip, clipName,
                                ranges.TryGetValue(action.AnimationName, out C3ObjectAnimationRange range)
                                    ? new Unity.Mathematics.int2(range.StartFrame, range.EndFrame - range.StartFrame + 1)
                                    : default,
                                action.NumberCycle, C3AnimationCallbackKind.None, false, C3AnimationCycleState.None));
                            break;
                        case C3AnimationCycleActionType.ExecuteState:
                            steps.Add(new C3AnimationStepDefinition(C3AnimationStepKind.Callback, -1, default, 1,
                                Callback(names, action.ExecuteStateName), false, C3AnimationCycleState.None));
                            break;
                        case C3AnimationCycleActionType.TrackPoint:
                            steps.Add(new C3AnimationStepDefinition(C3AnimationStepKind.TrackPoint, -1, default, 1,
                                C3AnimationCallbackKind.None, action.TrackPointMoveStep > 0f, TrackIdle(action)));
                            break;
                    }
                }

                C3AnimationCycleFlags flags = (cycle.RandomFrame ? C3AnimationCycleFlags.RandomFrame : 0) |
                    (cycle.RandomCycle ? C3AnimationCycleFlags.RandomCycle : 0) |
                    (cycle.Smooth ? C3AnimationCycleFlags.Smooth : 0) |
                    (cycle.SkipActions ? C3AnimationCycleFlags.SkipActions : 0);
                cycles.Add(new C3AnimationCycleDefinition(name, from, flags, cycle.Global.TrackPointMoveStep > 0f,
                    TrackIdle(cycle.Global), first, steps.Count - first));
            }

            return new C3AnimationCyclesDefinition(Math.Max(actor.Interval, 1), cycles, steps, clipNames);
        }

        // The original names a weapon stance with the weapon's index from 0
        // (idle0, walk2); ours count from 1 (IdleWeapon1, WalkWeapon3).
        private static bool TryState(string? name, out C3AnimationCycleState state)
        {
            state = C3AnimationCycleState.None;
            if (name == null) return false;
            int last = name.Length - 1;
            if (last > 0 && name[last] is >= '0' and <= '2' && char.IsLetter(name[last - 1]))
                name = name.Substring(0, last) + "Weapon" + (char)(name[last] + 1);
            return Enum.TryParse(name, true, out state) && state != C3AnimationCycleState.None &&
                !int.TryParse(name, out _);
        }

        private static C3AnimationCycleState TrackIdle(in C3AnimationCycleActionRow action) =>
            TryState(action.TrackPointIdleName, out C3AnimationCycleState state) ? state : C3AnimationCycleState.None;

        private static C3AnimationCallbackKind Callback(in C3World.C3AnimationNames names, string state) => state switch
        {
            _ when state.Equals(names.AttackCallback, StringComparison.OrdinalIgnoreCase) => C3AnimationCallbackKind.Attack,
            _ when state.Equals(names.AttackEndCallback, StringComparison.OrdinalIgnoreCase) => C3AnimationCallbackKind.AttackEnd,
            _ when state.Equals(names.WorkCallback, StringComparison.OrdinalIgnoreCase) => C3AnimationCallbackKind.Work,
            _ when state.Equals(names.ConstructCallback, StringComparison.OrdinalIgnoreCase) => C3AnimationCallbackKind.Construct,
            _ => C3AnimationCallbackKind.Other
        };

        private static C3AnimationCycleRow? FindSteadyWalkCycle(
            IReadOnlyList<C3AnimationCycleRow> cycles, string walk)
        {
            if (cycles == null)
            {
                throw new InvalidDataException(
                    "Cossacks animation cycle library is not an array");
            }

            C3AnimationCycleRow? firstSteadyWalk = null;
            C3AnimationCycleRow? firstMovingWalk = null;
            foreach (C3AnimationCycleRow cycle in cycles)
            {
                if (!cycle.Name.StartsWith(walk, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                C3AnimationCycleActionRow? trackPoint = FindAction(
                    cycle,
                    C3AnimationCycleActionType.TrackPoint);
                if (!trackPoint.HasValue || trackPoint.Value.TrackPointMoveStep <= 0f)
                {
                    continue;
                }

                bool steady = cycle.Name.Equals(
                    cycle.From,
                    StringComparison.OrdinalIgnoreCase);
                if (steady && cycle.Name.Equals(
                        walk,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return cycle;
                }

                if (steady)
                {
                    firstSteadyWalk ??= cycle;
                }

                firstMovingWalk ??= cycle;
            }

            return firstSteadyWalk ?? firstMovingWalk;
        }

        private static C3AnimationCycleActionRow? FindAction(
            C3AnimationCycleRow? cycle,
            C3AnimationCycleActionType action)
        {
            if (!cycle.HasValue)
            {
                return null;
            }

            C3AnimationCycleActionRow global = cycle.Value.Global;
            if (global.Action == action)
            {
                return global;
            }

            IReadOnlyList<C3AnimationCycleActionRow> items =
                cycle.Value.Items.Values;
            if (items == null)
            {
                return null;
            }

            foreach (C3AnimationCycleActionRow item in items)
            {
                if (item.Action == action)
                {
                    return item;
                }
            }

            return null;
        }

        internal static C3ObjectAnimationLibrary ParseAnimationTable(
            C3AssetPath assetPath,
            IReadOnlyList<string> lines,
            IReadOnlyList<C3AnimationFixRow> fixes)
        {
            if (lines.Count < 2 ||
                !lines[0].Trim().Equals("AAF", StringComparison.Ordinal) ||
                !int.TryParse(
                    lines[1].Trim(),
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out int declaredCount) ||
                declaredCount < 0)
            {
                throw new InvalidDataException("Invalid Cossacks AAF header.");
            }

            List<C3NamedObjectAnimationRange> clips = new();
            // The declared entries are the table; a mod's notes may follow them.
            for (int index = 2; index < lines.Count && clips.Count < declaredCount; index++)
            {
                string line = lines[index].Trim();
                if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal))
                {
                    continue;
                }

                string[] fields = ParseCsvLine(line);
                if (fields.Length != 4 ||
                    !int.TryParse(
                        fields[1],
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out int startFrame) ||
                    !int.TryParse(
                        fields[2],
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out int endFrame) ||
                    startFrame < 0 ||
                    endFrame < startFrame)
                {
                    throw new InvalidDataException($"Invalid Cossacks AAF entry: {line}");
                }

                if (string.IsNullOrWhiteSpace(fields[0]))
                {
                    throw new InvalidDataException(
                        $"Cossacks AAF entry has no animation name: {line}");
                }

                foreach (C3AnimationFixRow fix in fixes)
                {
                    if (fix.Table.Equals(assetPath) && fields[0].Equals(fix.Name, StringComparison.OrdinalIgnoreCase) &&
                        startFrame == fix.StartFrame && endFrame == fix.EndFrame)
                        endFrame = fix.FixedEndFrame;
                }

                clips.Add(new C3NamedObjectAnimationRange(
                    fields[0],
                    new C3ObjectAnimationRange(startFrame, endFrame)));
            }

            if (clips.Count != declaredCount)
            {
                throw new InvalidDataException(
                    $"Cossacks AAF declares {declaredCount} entries but contains " +
                    $"{clips.Count}.");
            }

            return clips.Count == 0
                ? C3ObjectAnimationLibrary.None
                : new C3ObjectAnimationLibrary(clips);
        }

        private static string[] ParseCsvLine(string line)
        {
            List<string> fields = new();
            System.Text.StringBuilder current = new();
            bool quoted = false;
            for (int index = 0; index < line.Length; index++)
            {
                char value = line[index];
                if (value == '"')
                {
                    if (quoted && index + 1 < line.Length && line[index + 1] == '"')
                    {
                        current.Append('"');
                        index++;
                    }
                    else
                    {
                        quoted = !quoted;
                    }
                }
                else if (value == ',' && !quoted)
                {
                    fields.Add(current.ToString());
                    current.Clear();
                }
                else
                {
                    current.Append(value);
                }
            }

            fields.Add(current.ToString());
            return fields.ToArray();
        }
    }
}
