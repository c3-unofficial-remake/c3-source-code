// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Catalogs;
using C3World;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Gameplay
{

    public enum C3LifeKind : byte
    {
        Alive,
        Corpse
    }

    [C3ScriptComponent(Client = true)]
    public struct C3LifeState : IComponentData
    {
        public C3LifeKind Kind;
        public ulong DeathTick;
        public ulong DespawnTick;
        public uint CorpseSeed;
        // The weapon drawn at death, source slot + 1 (0 for none): the
        // original's weapon state tag that picks death{slot}.
        public byte DeathWeapon;

        public readonly bool IsAlive => Kind == C3LifeKind.Alive;
    }

    public static class C3CorpseYaw
    {
        // The original rotates only infantry on death. The replicated seed
        // makes the visual pose identical on clients and after a seek.
        public static float Radians(ref C3GameplayDefinitionBlob definition, in C3LifeState life)
        {
            // The original's default infantry classification, restricted to
            // unit usages; peasants and weak units are infantry there too.
            bool infantry = definition.MovementClassification == C3GameplayMovementClassification.Mover &&
                definition.Usage is C3ObjectUsage.None or C3ObjectUsage.Weak or C3ObjectUsage.Peasant or
                    C3ObjectUsage.LightInfantry or C3ObjectUsage.Shooter or C3ObjectUsage.Grenadier or C3ObjectUsage.Archer;
            if (life.IsAlive || !infantry || (definition.Capabilities & C3GameplayCapabilityFlags.Artillery) != 0)
                return 0f;
            return math.radians(Unity.Mathematics.Random.CreateFromIndex(life.CorpseSeed).NextFloat(-55f, 55f));
        }
    }

    // A corpse's death stages in seconds after death. A land corpse lies
    // still, fades from alpha 1 to 0.4, sinks at 0.4 (the sink runs on to the
    // end), fades to 0 and is removed; C3MapObject.shader draws the fades.
    // Ships skip both fades; ships and artillery skip the dispersion. Server
    // and replica derive the same stages from the corpse seed. The stage
    // times are the gameplay data's (C3DeathRules); the dispersion and the
    // sink path are the stage scripts' own.
    public readonly struct C3CorpseStages
    {
        private C3CorpseStages(float fadeStart, float sinkStart, float finalFadeStart, float end,
            float sinkSpeed, float sinkDepth, bool fades)
        {
            FadeStart = fadeStart;
            SinkStart = sinkStart;
            FinalFadeStart = finalFadeStart;
            End = end;
            SinkSpeed = sinkSpeed;
            SinkDepth = sinkDepth;
            Fades = fades;
        }

        public float FadeStart { get; }
        public float SinkStart { get; }
        public float FinalFadeStart { get; }
        public float End { get; }
        // The original moves the corpse down a path of nine steps.
        public float SinkSpeed { get; }
        public float SinkDepth { get; }
        public bool Fades { get; }

        public ulong LifetimeTicks => (ulong)math.round(End * C3AuthoredTime.AuthoredFramesPerSecond);

        public static C3CorpseStages Of(C3CorpseProfile profile, uint seed, in C3DeathRules times)
        {
            switch (profile)
            {
                case C3CorpseProfile.NormalLand:
                {
                    Random random = Random.CreateFromIndex(seed);
                    float first = 2f + times.UnitFade - random.NextFloat() * times.UnitFade;
                    float second = times.UnitSink - random.NextFloat() * (times.UnitSink / 1.2f);
                    float third = 2f + times.UnitFinalFade - random.NextFloat() * times.UnitFinalFade;
                    return Land(times.UnitSettle, first, second, third, 0.011f / (second / times.UnitSink), 9 * 0.05f);
                }
                case C3CorpseProfile.Artillery:
                    return Land(times.UnitSettle, times.UnitFade, times.ArtillerySink, times.UnitFinalFade, 0.022f, 9 * 0.125f);
                case C3CorpseProfile.Ship:
                {
                    float sink = times.ShipSettle + times.ShipFade, finalFade = sink + times.ShipSink;
                    return new C3CorpseStages(times.ShipSettle, sink, finalFade, finalFade + times.ShipFinalFade,
                        0.022f * 2.5f, 9 * 0.625f, fades: false);
                }
                case C3CorpseProfile.Building:
                {
                    float end = times.BuildingFirst + times.BuildingSecond;
                    return new C3CorpseStages(end, end, end, end, 0f, 0f, fades: false);
                }
                default:
                    throw new System.ArgumentOutOfRangeException(nameof(profile));
            }
        }

        private static C3CorpseStages Land(float settle, float first, float second, float third, float sinkSpeed,
            float sinkDepth) =>
            new(settle, settle + first, settle + first + second,
                settle + first + second + third, sinkSpeed, sinkDepth, fades: true);

        public float Sink(float seconds) => math.min(math.max(seconds - SinkStart, 0f) * SinkSpeed, SinkDepth);
    }

    // A building or ship died on the replica: the debris its explosion
    // throws.
    public struct C3ReplicaExplosiveDeath : IBufferElementData
    {
        public Entity Value;
    }

    public enum C3LifeRequestKind : byte
    {
        Kill = 1
    }

    // Rarely filled: the unit's chunk keeps only the buffer header, and
    // the few units with requests hold them on the heap.
    [InternalBufferCapacity(0)]
    public struct C3LifeRequest : IBufferElementData
    {
        public C3LifeRequestKind Kind;
        public ulong Tick;
        public ulong SourceEntityId;
        public ulong DespawnTick;
        public uint CorpseSeed;
        public C3UnitActivityKind Activity;
        // Removed rather than killed: no loss, no destruction log and no
        // death effects (the wall pieces a gate replaces).
        public bool Silent;
    }

}
