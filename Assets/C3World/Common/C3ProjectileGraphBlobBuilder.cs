// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Entities;

namespace C3Gameplay
{
    internal static class C3ProjectileGraphBlobBuilder
    {
        // Blob node index by node SID. Replicated projectiles carry this
        // index, so the client resolves it the same way.
        public static Dictionary<string, int> NodeIndices(C3NationUnitCatalog catalog)
        {
            var indices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach ((C3ProjectileNodeDefinition node, _) in Nodes(catalog))
                indices.Add(node.Sid, indices.Count);
            return indices;
        }

        public static Dictionary<string, int> Write(BlobBuilder builder,
            ref BlobArray<C3ProjectileNodeBlob> output, C3NationUnitCatalog catalog)
        {
            var nodes = Nodes(catalog);
            var indices = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach ((C3ProjectileNodeDefinition node, _) in nodes)
                indices.Add(node.Sid, indices.Count);

            BlobBuilderArray<C3ProjectileNodeBlob> target = builder.Allocate(ref output, nodes.Count);
            for (int index = 0; index < nodes.Count; index++)
            {
                (C3ProjectileNodeDefinition node, IReadOnlyList<C3ProjectileNodeDefinition> graph) = nodes[index];
                ref C3ProjectileNodeBlob value = ref target[index];
                value = new C3ProjectileNodeBlob
                {
                    Propagation = node.Propagation,
                    Damage = node.Damage,
                    UseOwnerDamage = node.UseOwnerDamage ? (byte)1 : (byte)0,
                    Radius = node.Radius,
                    Gravity = node.Gravity,
                    Speed = node.Speed,
                    Angle = node.Angle,
                    LifetimeSeconds = node.LifetimeSeconds,
                    CollisionDetection = node.CollisionDetection ? (byte)1 : (byte)0,
                    UseOwnerCustomPoints = node.UseOwnerCustomPoints ? (byte)1 : (byte)0
                };
                WriteChildren(builder, ref value.Children, node.Children, graph, indices);
                BlobBuilderArray<C3ProjectileChildrenBlob> explosions =
                    builder.Allocate(ref value.CustomExplosions, node.CustomExplosions.Count);
                for (int material = 0; material < explosions.Length; material++)
                    WriteChildren(builder, ref explosions[material], node.CustomExplosions[material], graph, indices);
                WriteReferences(builder, ref value.SyncNodes, node.SyncNodes, graph, indices);
            }

            return indices;
        }

        private static List<(C3ProjectileNodeDefinition Node, IReadOnlyList<C3ProjectileNodeDefinition> Graph)>
            Nodes(C3NationUnitCatalog catalog)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var nodes = new List<(C3ProjectileNodeDefinition Node, IReadOnlyList<C3ProjectileNodeDefinition> Graph)>();
            for (int index = 0; index < catalog.Count; index++)
            {
                foreach (C3WeaponMountDefinition weapon in catalog.DefinitionAt(index).Definition.Combat.Weapons)
                {
                    foreach (C3ProjectileNodeDefinition node in weapon.ProjectileGraph)
                    {
                        if (seen.Add(node.Sid)) nodes.Add((node, weapon.ProjectileGraph));
                    }
                }
            }

            if (catalog.Explosions != null)
                foreach (C3ProjectileNodeDefinition node in catalog.Explosions.Graph)
                    if (seen.Add(node.Sid)) nodes.Add((node, catalog.Explosions.Graph));
            return nodes;
        }

        private static void WriteChildren(BlobBuilder builder, ref C3ProjectileChildrenBlob output,
            C3ProjectileChildrenDefinition source, IReadOnlyList<C3ProjectileNodeDefinition> graph,
            Dictionary<string, int> indices)
        {
            output.Minimum = source.Minimum;
            output.Maximum = source.Maximum;
            WriteReferences(builder, ref output.Nodes, source.Nodes, graph, indices);
        }

        private static void WriteReferences(BlobBuilder builder, ref BlobArray<int> output,
            IReadOnlyList<int> source, IReadOnlyList<C3ProjectileNodeDefinition> graph,
            Dictionary<string, int> indices)
        {
            BlobBuilderArray<int> nodes = builder.Allocate(ref output, source.Count);
            for (int index = 0; index < nodes.Length; index++)
                nodes[index] = indices[graph[source[index]].Sid];
        }
    }
}
