// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Runtime;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace C3Presentation
{
    // A render part the tree sway bends (C3ObjectRenderResources.Sways):
    // the shakes measure the map's tallest tree from them.
    internal struct C3SwayingTree : IComponentData
    {
    }

    // The tree sway enhancement's answer to cannon fire: a cannonball that
    // flies low past trees or lands near them pushes them away and leaves
    // them ringing back to rest (C3TreeSway.hlsl). Presentation only; a
    // ball's flight is a few straight stretches, each a shake that knows the
    // ball's height along it, so each tree sees the ball at the height it
    // passed it. The shaders hold a fixed number of shakes: those already
    // held keep their slots unless a newcomer clearly outweighs one, and
    // what counts most is near where the player looks.
    internal sealed class C3TreeShakes
    {
        // The shader's C3_TREE_SHAKE_CAPACITY.
        public const int Capacity = 16;

        // How fast a shake dies away, a second; below Rest of its start it
        // is gone.
        public const float Decay = 2.4f;
        private const float Rest = 0.02f;
        private const float Gone = 0.25f;

        // A tree's top travel, in model units at the shader's reference
        // height, from a ball landing beside it and from one flying past.
        public const float LandingStrength = 1.8f;
        public const float PassStrength = 1.0f;

        // The shader's full-grown tree height up a tree's trunk axis
        // (C3_TREE_HEIGHT), where its top stands.
        public const float TreeHeight = 8f;

        // A stretch of a ball's flight ends where the ball tops out, and
        // once it has climbed or dropped this far, metres, or half its
        // height at the stretch's start if more: the shaders read its height
        // straight along it.
        private const float HeightStep = 2f;
        // A stretch's neighbours in its ball's flight, as the shaders read them.
        private const int Before = 1;
        private const int After = 2;

        // Shells landing this close, metres, this soon after one another,
        // seconds, shake as one, harder with each (C3TreeShakeCombine).
        private const float JoinDistance = 6f;
        private const float JoinSeconds = 0.3f;
        // Metres from where the player looks at which a shake counts half.
        private const float ViewReach = 60f;
        // How much a newcomer must outweigh the least of the shakes held
        // to take its slot.
        private const float Margin = 1.25f;
        // Seconds a joining shell takes to add its strength, so a ringing
        // shake grows without a jump.
        private const float JoinRise = 0.08f;

        private static readonly int CountId = Shader.PropertyToID("_C3TreeShakeCount");
        private static readonly int DecayId = Shader.PropertyToID("_C3TreeShakeDecay");
        private static readonly int KneeId = Shader.PropertyToID("_C3TreeShakeKnee");
        private static readonly int PathsId = Shader.PropertyToID("_C3TreeShakePaths");
        private static readonly int TimesId = Shader.PropertyToID("_C3TreeShakeTimes");
        private static readonly int HeightsId = Shader.PropertyToID("_C3TreeShakeHeights");

        private readonly List<Shake> shakes = new(Capacity);
        // Shakes reported this frame without a slot yet.
        private readonly List<Shake> newcomers = new();
        private readonly Vector4[] paths = new Vector4[Capacity];
        private readonly Vector4[] times = new Vector4[Capacity];
        private readonly Vector4[] heights = new Vector4[Capacity];

        public int Count => shakes.Count;

        // The top of the map's tallest tree, metres over its foot. A ball
        // half as high again over the ground passes over every tree
        // (C3TreeShakeHeightReach) and takes no slot.
        public float TreeTops { get; set; } = float.PositiveInfinity;

        // Where the player looks, on the ground; none for anywhere alike.
        public float2? Focus { get; set; }

        // The shakes the settings call for: none while the tree sway
        // enhancement is off, and those in flight end with it.
        public static C3TreeShakes? Follow(C3TreeShakes? current, in C3SettingsValues settings)
        {
            bool enabled = settings.Enhancement(C3Enhancements.TreeSway);
            if (enabled == (current != null)) return current;
            current?.Clear();
            return enabled ? new C3TreeShakes() : null;
        }

        // A ball landed here: it joins a shell that just landed close by, or
        // waits for a slot of its own.
        public void Land(float3 position, float now)
        {
            if (Join(shakes, position.xz, now) || Join(newcomers, position.xz, now)) return;
            newcomers.Add(new Shake
            {
                Start = position.xz, End = position.xz, Shells = 1, Strength = LandingStrength, Started = now, Ended = now
            });
        }

        // A ball, by its key, is flying here, height metres over the ground:
        // its latest stretch follows it, and a new stretch starts where the
        // last ends once the ball tops out or has climbed or dropped too far
        // for one. Above every tree, the ball leaves its stretch behind.
        public void Pass(ulong ball, float3 position, float height, float now)
        {
            bool overTrees = height >= TreeTops * 1.5f;
            if (Follow(newcomers, ball, position, height, overTrees, now) ||
                Follow(shakes, ball, position, height, overTrees, now) || overTrees) return;
            newcomers.Add(new Shake
            {
                Ball = ball, Flight = ball, Start = position.xz, StartHeight = height, End = position.xz,
                EndHeight = height, Strength = PassStrength, Started = now, Ended = now
            });
        }

        // Moves the ball's latest stretch in the list on, if it has one.
        private bool Follow(List<Shake> list, ulong ball, float3 position, float height, bool overTrees, float now)
        {
            for (int index = list.Count - 1; index >= 0; index--)
            {
                Shake shake = list[index];
                // A ball unseen for a while is gone; a new one may reuse its key.
                if (shake.Ball != ball || now - shake.Ended > Gone) continue;
                shake.Ball = 0;
                if (overTrees)
                {
                    list[index] = shake;
                    return true;
                }

                float climb = math.sign(height - shake.EndHeight);
                bool topsOut = shake.Climb != 0f && climb != 0f && climb != shake.Climb;
                if (!topsOut && math.abs(height - shake.StartHeight) <= math.max(HeightStep, 0.5f * shake.StartHeight))
                {
                    shake.Ball = ball;
                    shake.End = position.xz;
                    shake.EndHeight = height;
                    shake.Ended = now;
                    if (climb != 0f) shake.Climb = climb;
                    list[index] = shake;
                    return true;
                }

                list[index] = shake;
                newcomers.Add(new Shake
                {
                    Ball = ball, Flight = ball, Start = shake.End, StartHeight = shake.EndHeight, End = position.xz,
                    EndHeight = height, Climb = climb, Neighbours = Before, Strength = PassStrength,
                    Started = shake.Ended, Ended = now
                });
                return true;
            }
            return false;
        }

        // The shakes as of now, for this frame's shaders, once this frame's
        // newcomers have their slots.
        public void Render(float now)
        {
            Settle(now);
            int count = 0;
            for (int index = shakes.Count - 1; index >= 0; index--)
            {
                Shake shake = shakes[index];
                float level = shake.Level(now);
                if (level < Rest * shake.Strength || now < shake.Started)
                {
                    shakes.RemoveAt(index);
                    continue;
                }

                paths[count] = new Vector4(shake.Start.x, shake.Start.y, shake.End.x, shake.End.y);
                times[count] = new Vector4(level, now - shake.Ended, shake.Ended - shake.Started, shake.Neighbours);
                heights[count] = new Vector4(shake.StartHeight, shake.EndHeight, 0f, 0f);
                count++;
            }

            Shader.SetGlobalVectorArray(PathsId, paths);
            Shader.SetGlobalVectorArray(TimesId, times);
            Shader.SetGlobalVectorArray(HeightsId, heights);
            Shader.SetGlobalFloat(DecayId, Decay);
            Shader.SetGlobalFloat(KneeId, LandingStrength);
            Shader.SetGlobalFloat(CountId, count);
        }

        public void Clear()
        {
            shakes.Clear();
            newcomers.Clear();
            Shader.SetGlobalFloat(CountId, 0f);
        }

        // Newcomers take free slots, then the slots of the least of the
        // shakes held that they clearly outweigh, the weightiest first and
        // equals by key, so the order balls report in never matters. A
        // landing that finds no slot joins a landing held within reach of
        // it; failing that it takes the slot of the least shake held that
        // is further from the view or weaker, and waits only for shakes
        // that are all nearer and stronger.
        private void Settle(float now)
        {
            if (newcomers.Count == 0) return;
            newcomers.Sort((a, b) =>
            {
                int weight = Weight(b, now).CompareTo(Weight(a, now));
                if (weight != 0) return weight;
                int flight = a.Flight.CompareTo(b.Flight);
                if (flight != 0) return flight;
                int x = a.End.x.CompareTo(b.End.x);
                return x != 0 ? x : a.End.y.CompareTo(b.End.y);
            });
            foreach (Shake newcomer in newcomers)
            {
                int slot = -1;
                if (shakes.Count < Capacity)
                {
                    shakes.Add(newcomer);
                    slot = shakes.Count - 1;
                }
                else
                {
                    int least = 0;
                    for (int index = 1; index < shakes.Count; index++)
                        if (Weight(shakes[index], now) < Weight(shakes[least], now)) least = index;
                    if (Weight(newcomer, now) > Weight(shakes[least], now) * Margin)
                    {
                        shakes[least] = newcomer;
                        slot = least;
                    }
                }

                if (slot < 0 && newcomer.Shells > 0) Overflow(newcomer, now);
            }
            newcomers.Clear();
            Link();
        }

        // A stretch is marked with its neighbours only while both hold a
        // slot, so the two together cover the trees between them once.
        private void Link()
        {
            for (int index = 0; index < shakes.Count; index++)
            {
                Shake shake = shakes[index];
                if (shake.Flight == 0) continue;
                shake.Neighbours = 0;
                for (int other = 0; other < shakes.Count; other++)
                {
                    if (other == index || shakes[other].Flight != shake.Flight) continue;
                    if (shakes[other].End.Equals(shake.Start) && shakes[other].Ended == shake.Started)
                        shake.Neighbours |= Before;
                    if (shakes[other].Start.Equals(shake.End) && shakes[other].Started == shake.Ended)
                        shake.Neighbours |= After;
                }
                shakes[index] = shake;
            }
        }

        private static bool Join(List<Shake> list, float2 place, float now)
        {
            for (int index = 0; index < list.Count; index++)
            {
                Shake shake = list[index];
                if (shake.Shells == 0 || now - shake.Started > JoinSeconds ||
                    math.distance(shake.End, place) > JoinDistance) continue;
                list[index] = shake.WithShells(1, now);
                return true;
            }
            return false;
        }

        private void Overflow(Shake landing, float now)
        {
            int nearest = -1;
            float nearestDistance = JoinDistance;
            for (int index = 0; index < shakes.Count; index++)
            {
                if (shakes[index].Shells == 0) continue;
                float distance = math.distance(shakes[index].End, landing.End);
                if (distance <= nearestDistance)
                {
                    nearest = index;
                    nearestDistance = distance;
                }
            }
            if (nearest >= 0)
            {
                shakes[nearest] = shakes[nearest].WithShells(landing.Shells, now);
                return;
            }

            float landingLevel = landing.Level(now);
            float landingView = Focus is { } focus ? math.distance(landing.End, focus) : 0f;
            int yielding = -1;
            for (int index = 0; index < shakes.Count; index++)
            {
                Shake held = shakes[index];
                bool further = Focus is { } view && math.distance(held.End, view) > landingView;
                if (!further && held.Level(now) >= landingLevel) continue;
                if (yielding < 0 || Weight(held, now) < Weight(shakes[yielding], now)) yielding = index;
            }
            if (yielding >= 0) shakes[yielding] = landing;
        }

        // What a shake is worth now: what is left of it, counting less the
        // further it is from where the player looks.
        private float Weight(in Shake shake, float now)
        {
            float level = shake.Level(now);
            if (Focus is not { } focus) return level;
            float distance = math.distance(shake.End, focus) / ViewReach;
            return level / (1f + distance * distance);
        }

        private struct Shake
        {
            // The ball still flying this stretch; 0 for a landing or a
            // stretch the ball has flown on from.
            public ulong Ball;
            // The ball whose flight this stretch is part of; 0 for a landing.
            public ulong Flight;
            public float2 Start;
            public float2 End;
            // The ball's height over the ground at each end; 0 for a landing.
            public float StartHeight;
            public float EndHeight;
            // Whether the ball was last climbing (1) or dropping (-1), 0 for
            // neither yet.
            public float Climb;
            // Before and After: the stretches of the same flight beside it.
            public int Neighbours;
            // The shells landed together in it; 0 for a flight.
            public int Shells;
            public float Strength;
            // The strength before the latest shell joined, and when it did:
            // the strength grows from one to the other.
            public float Prior;
            public float JoinedAt;
            public float Started;
            public float Ended;

            // What is left at the path's latest point.
            public float Level(float now) => Grown(now) * math.exp(-Decay * math.max(0f, now - Ended));

            private float Grown(float now) => Shells > 1
                ? math.lerp(Prior, Strength, 1f - math.exp(-math.max(0f, now - JoinedAt) / JoinRise))
                : Strength;

            // Shells more, as the shaders add shakes up. The ring keeps its
            // phase: only its strength grows, from where it stands now.
            public Shake WithShells(int count, float now)
            {
                Shake joined = this;
                joined.Prior = Grown(now);
                joined.JoinedAt = now;
                joined.Shells += count;
                joined.Strength = LandingStrength * (1f + math.log(joined.Shells));
                return joined;
            }
        }
    }
}
