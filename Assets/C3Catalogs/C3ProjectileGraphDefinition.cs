// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;

namespace C3Gameplay
{
    // The original's weapon propagation ids, test-asserted against the
    // exported weapon_propagation domain. Debris is random1 and Simulated is
    // randomsimulate.
    public enum C3ProjectilePropagation : byte
    {
        Stand = 0,
        SlightUp = 1,
        Random = 2,
        Fly = 3,
        Immediate = 4,
        Angle = 5,
        Debris = 6,
        Simulated = 7
    }

    // The original's explosion medium ids: the custom explosion slot a
    // landing uses. Test-asserted against explosion_medium.
    public enum C3ExplosionMedium : byte
    {
        Default = 0,
        Water = 1,
        Building = 2,
        Ship = 3,
        Grass = 4,
        Wood = 5,
        Rock = 6
    }

    public readonly struct C3ProjectileChildrenDefinition
    {
        internal C3ProjectileChildrenDefinition(int minimum, int maximum, int[] nodes)
        {
            Minimum = minimum;
            Maximum = maximum;
            Nodes = Array.AsReadOnly(nodes);
        }

        public int Minimum { get; }
        public int Maximum { get; }
        public IReadOnlyList<int> Nodes { get; }
    }

    // The original's client-only presentation of one projectile node. Model is the
    // flying object's basename; "point" means nothing is drawn.
    public readonly struct C3ProjectilePresentationDefinition :
        IEquatable<C3ProjectilePresentationDefinition>
    {
        internal C3ProjectilePresentationDefinition(string model, string effect,
            string trailEffect, bool useOwnerEffect, bool rotateToTangent, string sound,
            float offscreenSkipChance, IReadOnlyList<string>? explosionDecals = null)
        {
            Model = model;
            Effect = effect;
            TrailEffect = trailEffect;
            UseOwnerEffect = useOwnerEffect;
            RotateToTangent = rotateToTangent;
            Sound = sound;
            OffscreenSkipChance = offscreenSkipChance;
            ExplosionDecals = explosionDecals ?? Array.Empty<string>();
        }

        public string Model { get; }
        public string Effect { get; }
        public string TrailEffect { get; }
        public bool UseOwnerEffect { get; }
        public bool RotateToTangent { get; }
        // The sound library cue it plays when it spawns; empty for none.
        public string Sound { get; }
        // volume_clipped_frequency: the chance an off-screen effect is skipped.
        public float OffscreenSkipChance { get; }
        // The scorch decals it leaves, one picked at random; none for none.
        public IReadOnlyList<string> ExplosionDecals { get; }
        public bool IsVisible => Model.Length != 0 &&
            !Model.Equals("point", StringComparison.OrdinalIgnoreCase);

        public bool Equals(C3ProjectilePresentationDefinition other) =>
            Model == other.Model && Effect == other.Effect &&
            TrailEffect == other.TrailEffect && UseOwnerEffect == other.UseOwnerEffect &&
            RotateToTangent == other.RotateToTangent && Sound == other.Sound &&
            OffscreenSkipChance == other.OffscreenSkipChance &&
            System.Linq.Enumerable.SequenceEqual(ExplosionDecals, other.ExplosionDecals);

        public override bool Equals(object? obj) =>
            obj is C3ProjectilePresentationDefinition other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(Model, Effect, TrailEffect, UseOwnerEffect, RotateToTangent, Sound,
                OffscreenSkipChance, ExplosionDecals.Count);
    }

    // Node indices are local to one immutable graph. Repeated indices in a
    // child list retain the authored probability weighting.
    public sealed class C3ProjectileNodeDefinition
    {
        internal C3ProjectileNodeDefinition(string sid, C3ProjectilePropagation propagation,
            int damage, bool useOwnerDamage, float radius,
            float gravity, float speed, float angle, float lifetimeSeconds,
            bool collisionDetection, bool useOwnerCustomPoints,
            C3ProjectileChildrenDefinition children,
            C3ProjectileChildrenDefinition[] customExplosions, int[] syncNodes,
            C3ProjectilePresentationDefinition presentation)
        {
            Sid = sid;
            Propagation = propagation;
            Damage = damage;
            UseOwnerDamage = useOwnerDamage;
            Radius = radius;
            Gravity = gravity;
            Speed = speed;
            Angle = angle;
            LifetimeSeconds = lifetimeSeconds;
            CollisionDetection = collisionDetection;
            UseOwnerCustomPoints = useOwnerCustomPoints;
            Children = children;
            CustomExplosions = Array.AsReadOnly(customExplosions);
            SyncNodes = Array.AsReadOnly(syncNodes);
            Presentation = presentation;
        }

        public string Sid { get; }
        public C3ProjectilePropagation Propagation { get; }
        public int Damage { get; }
        public bool UseOwnerDamage { get; }
        public float Radius { get; }
        public float Gravity { get; }
        public float Speed { get; }
        public float Angle { get; }
        public float LifetimeSeconds { get; }
        public bool CollisionDetection { get; }
        public bool UseOwnerCustomPoints { get; }
        public C3ProjectileChildrenDefinition Children { get; }
        public IReadOnlyList<C3ProjectileChildrenDefinition> CustomExplosions { get; }
        public IReadOnlyList<int> SyncNodes { get; }
        public C3ProjectilePresentationDefinition Presentation { get; }
    }
}
