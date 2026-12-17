// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3Objects;
using C3World;
using UnityEngine;

namespace C3Presentation
{
    // A match's nations are public. Preparing their whole catalogs also covers
    // research unlocks without consulting hidden authority entities.
    internal sealed class C3MatchVisualPlan
    {
        public readonly List<C3MapObjectRecord> Records = new();
        public readonly List<Entry> Entries = new();

        public static C3MatchVisualPlan Build(C3WorldCatalogs catalogs, NamedIdCatalog ids,
            IReadOnlyList<WorldParticipant> participants, C3ObjectVisualResolver resolver, bool allNations = false)
        {
            var plan = new C3MatchVisualPlan();
            var reachableByOwner = ReachableDefinitions(catalogs, participants);
            var seen = new HashSet<(ContentId, uint)>();
            for (int index = 0; index < catalogs.NationUnits.Count; index++)
            {
                C3NationUnit definition = catalogs.NationUnits.DefinitionAt(index);
                if (definition.Definition.Wall || definition.Definition.Gate || allNations && !C3ObjectPalette.Contains(catalogs, definition)) continue;
                string sid = definition.Id.ObjectSid.ToString();
                if (definition.Definition.Usage == C3ObjectUsage.Field) continue; // Field stages are prepared by the render catalog.
                string race = definition.Definition.Building ? "buildings" : "units";
                // A definition the world never named, such as content installed
                // after a replay was recorded, has nothing in it to draw.
                if (!ids.TryResolve(new ContentKey($"c3.object:{definition.Id.NationSid}/{sid}"), out ContentId named))
                    continue;
                var contents = new HashSet<ContentId> { named };
                if (ids.TryResolve(new ContentKey($"c3.object:{race}/{sid}"), out ContentId alias)) contents.Add(alias);
                foreach (WorldParticipant owner in participants)
                {
                    if (!allNations && !reachableByOwner[owner.SlotId].Contains(definition.Id)) continue;
                    if (definition.Definition.Medium == C3ObjectMedium.Water && resolver.Ships.Children(sid).Count != 0)
                    {
                        C3ObjectModelsRow models = resolver.Models(C3MapObjectKind.Unit, sid);
                        C3StageModelRow[] shipStages = models.Stages ?? Array.Empty<C3StageModelRow>();
                        for (int stage = 0; stage < Math.Min(2, shipStages.Length); stage++)
                        {
                            Add(sid, race, owner.DisplayName, shipStages[stage].Model, selectable: false);
                            if (models.AttachmentObject is { Length: > 0 } scaffold)
                                Add(scaffold, race, owner.DisplayName, shipStages[stage].Attachment, selectable: false);
                        }
                    }
                    foreach (ContentId content in contents)
                    {
                        if (!seen.Add((content, owner.SlotId.Value))) continue;
                        int root = Add(sid, race, owner.DisplayName, null);
                        int[] stages = Array.Empty<int>();
                        if (definition.Definition.Building && !definition.Definition.Wall && !definition.Definition.Gate)
                        {
                            stages = new int[4];
                            for (int stage = 0; stage < stages.Length; stage++)
                                stages[stage] = Add(sid, race, owner.DisplayName,
                                    resolver.ResolveBuildingConstructionMeshName(sid, stage));
                        }
                        foreach (bool selectable in new[] { false, true })
                        {
                            plan.Entries.Add(new Entry(new(content.Value, owner.SlotId.Value, selectable, false),
                                root, Array.Empty<int>(), sid, false));
                            if (stages.Length != 0)
                                plan.Entries.Add(new Entry(new(content.Value, owner.SlotId.Value, selectable, true),
                                    root, stages, sid, true));
                        }
                        for (byte stage = 1; stage <= 2; stage++)
                        {
                            // No alternate mesh means the living mesh is retained.
                            int dead = resolver.TryResolveDeathMeshName(race, sid, stage, out string mesh)
                                ? Add(sid, race, owner.DisplayName, mesh) : root;
                            foreach (bool selectable in new[] { false, true })
                            {
                                plan.Entries.Add(new Entry(new(content.Value, owner.SlotId.Value, selectable, false, stage),
                                    dead, Array.Empty<int>(), null, false));
                                if (stages.Length != 0)
                                    plan.Entries.Add(new Entry(new(content.Value, owner.SlotId.Value, selectable, true, stage),
                                        dead, Array.Empty<int>(), null, true));
                            }
                        }
                        if (definition.Definition.Combat.CorpseProfile == C3CorpseProfile.Artillery)
                        {
                            int wreck = Add(resolver.Models(C3MapObjectKind.Unit, sid).Wreck, race, owner.DisplayName, null);
                            plan.Entries.Add(new Entry(new(content.Value, owner.SlotId.Value, false, false, wreck: true),
                                wreck, Array.Empty<int>(), null, false));
                        }
                    }
                }
            }
            string buoy = ((C3ObjectCatalog)catalogs.Objects).Assets.NamedValue("buoy");
            string balloonContent = catalogs.Rules.Balloon.Content;
            // The balloon's content key is c3.object:<kind>/<name>.
            string[] balloonObject = balloonContent.Substring(balloonContent.IndexOf(':') + 1).Split('/');
            foreach (WorldParticipant owner in participants)
            {
                Add(buoy, "misc", owner.DisplayName, null);
                ContentId balloon = ids.Resolve(new ContentKey(balloonContent));
                int root = Add(balloonObject[1], balloonObject[0], owner.DisplayName, null);
                plan.Entries.Add(new Entry(new(balloon.Value, owner.SlotId.Value, false, false), root,
                    Array.Empty<int>(), null, false));
            }
            // Wall/gate piece content uses building keys rather than gameplay IDs.
            foreach (C3ConstructionDefinition definition in catalogs.Construction.Definitions)
            {
                if (definition.Wall == null) continue;
                foreach (C3WallPieceDefinition piece in definition.Wall.Pieces)
                foreach (WorldParticipant owner in participants)
                {
                    if (!allNations && !reachableByOwner[owner.SlotId].Contains(definition.Id)) continue;
                    ContentId content = ids.Resolve(piece.ContentKey);
                    if (!seen.Add((content, owner.SlotId.Value))) continue;
                    int root = Add(piece.ObjectSid, "buildings", owner.DisplayName, null);
                    foreach (bool selectable in new[] { false, true })
                        plan.Entries.Add(new Entry(new(content.Value, owner.SlotId.Value, selectable, false),
                            root, Array.Empty<int>(), null, false));
                }
            }
            return plan;

            int Add(string sid, string race, string player, string? mesh, bool selectable = true)
            {
                int index = plan.Records.Count;
                plan.Records.Add(C3MapObjectRecord.Create(-index - 1, Vector3.zero, Vector3.one,
                    Vector2.up, false, null, sid, race, player, selectable, null, meshNameOverride: mesh));
                return index;
            }
        }

        internal static Dictionary<PlayerSlotId, HashSet<C3NationUnitId>> ReachableDefinitions(
            C3WorldCatalogs catalogs, IReadOnlyList<WorldParticipant> participants)
        {
            var reachableByOwner = new Dictionary<PlayerSlotId, HashSet<C3NationUnitId>>();
            foreach (WorldParticipant owner in participants)
            {
                var nation = new List<C3NationUnitId>();
                for (int index = 0; index < catalogs.NationUnits.Count; index++)
                {
                    C3NationUnitId id = catalogs.NationUnits.DefinitionAt(index).Id;
                    if (id.NationSid.ToString() == owner.CountrySid) nation.Add(id);
                }
                reachableByOwner.Add(owner.SlotId, Produced(catalogs, nation));
            }
            return reachableByOwner;
        }

        // The roots and everything their production menus reach.
        internal static HashSet<C3NationUnitId> Produced(C3WorldCatalogs catalogs,
            IEnumerable<C3NationUnitId> roots)
        {
            var reachable = new HashSet<C3NationUnitId>();
            var pending = new Queue<C3NationUnitId>();
            foreach (C3NationUnitId root in roots)
                if (reachable.Add(root)) pending.Enqueue(root);
            while (pending.Count != 0)
            {
                if (!catalogs.Production.TryGetMenu(pending.Dequeue(), out var products)) continue;
                foreach (C3ProductionOption product in products)
                    if (reachable.Add(product.Product)) pending.Enqueue(product.Product);
            }
            return reachable;
        }

        internal sealed class Entry
        {
            public Entry(C3ReplicaRenderCatalog.DynamicTemplateKey key, int record, int[] stages,
                string? decal, bool rollsPose)
            {
                Key = key;
                Record = record;
                Stages = stages;
                Decal = decal;
                RollsPose = rollsPose;
            }
            public C3ReplicaRenderCatalog.DynamicTemplateKey Key { get; }
            public int Record { get; }
            public int[] Stages { get; }
            public string? Decal { get; }
            public bool RollsPose { get; }
        }
    }
}
