// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using C3Gameplay;
using C3Lua;

namespace C3World
{
    // A projectile's graph: itself and every projectile it bursts into,
    // each named by its position in the gameplay data.
    internal sealed class C3ProjectileGraphBuilder
    {
        // Custom explosions are indexed by C3ExplosionMedium.
        private static readonly int ExplosionMediumCount =
            Enum.GetValues(typeof(C3ExplosionMedium)).Length;

        private readonly C3ProjectileDefinition[] projectiles;
        private readonly C3SoundCueDefinition[] soundCues;
        private readonly Dictionary<int, IReadOnlyList<C3ProjectileNodeDefinition>> graphs = new();

        public C3ProjectileGraphBuilder(C3ProjectileDefinition[] projectiles, C3SoundCueDefinition[] soundCues)
        {
            this.projectiles = projectiles;
            this.soundCues = soundCues;
        }

        public IReadOnlyList<C3ProjectileNodeDefinition> Build(int root)
        {
            if (graphs.TryGetValue(root, out IReadOnlyList<C3ProjectileNodeDefinition> existing)) return existing;
            IReadOnlyList<C3ProjectileNodeDefinition> result = BuildRoots(new[] { root });
            graphs.Add(root, result);
            return result;
        }

        public IReadOnlyList<C3ProjectileNodeDefinition> BuildRoots(IEnumerable<int> roots)
        {
            var ids = new List<int>();
            var indices = new Dictionary<int, int>();
            foreach (int id in roots)
                if (indices.TryAdd(id, ids.Count)) ids.Add(id);
            var nodes = new List<C3ProjectileNodeDefinition>();
            for (int index = 0; index < ids.Count; index++)
            {
                C3ProjectileDefinition source = projectiles[ids[index]];
                if (!Enum.IsDefined(typeof(C3ProjectilePropagation), source.Propagation) ||
                    source.Damage < 0 || source.Radius < 0 || source.Speed < 0 ||
                    !float.IsFinite(source.Time))
                    throw new InvalidDataException($"Projectile '{source.Id}' has invalid mechanics.");
                var custom = new C3ProjectileChildrenDefinition[ExplosionMediumCount];
                var media = new HashSet<int>();
                for (int medium = 0; medium < custom.Length; medium++)
                    custom[medium] = new C3ProjectileChildrenDefinition(0, 0, Array.Empty<int>());
                foreach (C3ProjectileBurst explosion in source.Explosions)
                {
                    if ((int)explosion.Medium >= custom.Length ||
                        !media.Add((int)explosion.Medium))
                        throw new InvalidDataException($"Projectile '{source.Id}' has invalid explosion media.");
                    custom[(int)explosion.Medium] = Children(explosion, source.Id, ids, indices);
                }
                nodes.Add(new C3ProjectileNodeDefinition(source.Id,
                    source.Propagation,
                    source.Damage, source.OwnerDamage, source.Radius,
                    C3CombatCatalogBuilder.ProjectileGravity(source),
                    C3AuthoredTime.ProjectileSpeedPerTick(source.Speed),
                    source.Angle, source.Time, source.Collides, source.OwnerPoints,
                    Children(source.Children, source.Id, ids, indices), custom,
                    References(source.Sync, ids, indices),
                    new C3ProjectilePresentationDefinition(source.Model ?? string.Empty,
                        source.Effect ?? string.Empty, source.Trail ?? string.Empty,
                        source.OwnerEffect, source.Rotates,
                        source.Sound.HasValue ? soundCues[source.Sound.Index].Id : string.Empty,
                        source.OffscreenSkipChance, source.ExplosionDecals)));
            }
            IReadOnlyList<C3ProjectileNodeDefinition> result = nodes.AsReadOnly();
            return result;
        }

        private static C3ProjectileChildrenDefinition Children(C3ProjectileBurst burst, string id,
            List<int> ids, Dictionary<int, int> indices)
        {
            int[] references = References(burst.Of, ids, indices);
            if (references.Length == 0)
            {
                return new C3ProjectileChildrenDefinition(0, 0, references);
            }

            if (burst.Minimum < 0 || burst.Maximum < burst.Minimum)
                throw new InvalidDataException($"Projectile '{id}' has invalid child counts.");
            return new C3ProjectileChildrenDefinition(burst.Minimum, burst.Maximum, references);
        }

        // In list order; a repeated projectile keeps its authored weighting.
        private static int[] References(C3Ref<C3ProjectileDefinition>[] source, List<int> ids, Dictionary<int, int> indices)
        {
            var result = new int[source.Length];
            for (int index = 0; index < result.Length; index++)
            {
                int id = source[index].Index;
                if (!indices.TryGetValue(id, out int nodeIndex))
                {
                    nodeIndex = ids.Count;
                    indices.Add(id, nodeIndex);
                    ids.Add(id);
                }
                result[index] = nodeIndex;
            }
            return result;
        }
    }
}
