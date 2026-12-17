// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using C3Objects;
using Unity.Mathematics;

namespace C3World
{
    public static class C3ObjectPalette
    {
        internal static C3NationUnitId Balloon(C3WorldCatalogs catalogs)
        {
            string content = catalogs.Rules.Balloon.Content;
            int kind = content.IndexOf(':') + 1;
            int slash = content.IndexOf('/', kind);
            return slash > kind && slash + 1 < content.Length
                ? new C3NationUnitId(content[kind..slash], content[(slash + 1)..]) : default;
        }

        // The palettes hide what the gameplay data's scenery names hide.
        public static bool Contains(C3WorldCatalogs catalogs, C3NationUnit definition) =>
            !catalogs.Construction.Scenery.Hidden(definition.Id.ObjectSid.ToString()) && !definition.Definition.Wall && !definition.Definition.Gate && definition.Definition.Usage != C3ObjectUsage.Field &&
            (definition.Definition.Building || definition.Definition.CanSpawnUnit) &&
            ((C3ObjectCatalog)catalogs.Objects).HasObject(
                definition.Definition.Building ? C3MapObjectKind.Building : C3MapObjectKind.Unit,
                definition.Id.ObjectSid.ToString());

        // Walls are laid as lines with the wall tool, never placed as one object.
        public static bool IsWall(C3WorldCatalogs catalogs, C3NationUnit definition) =>
            definition.Definition.Wall && catalogs.Construction.TryGetDefinition(definition.Id, out var construction) &&
            construction.Wall != null;

        // A building outside every build menu (tat, lit) has no construction
        // site, so it is drawn in its own pose, as a map building: its yaw in
        // degrees is the object's default roll, the way a map record carries
        // it. Null for a building drawn through its construction stages.
        public static float? DefaultYaw(C3WorldCatalogs catalogs, C3NationUnit definition)
        {
            if (!definition.Definition.Building || catalogs.Construction.TryGetDefinition(definition.Id, out _)) return null;
            float roll = math.radians(-((C3ObjectCatalog)catalogs.Objects)
                .Basis(C3MapObjectKind.Building, definition.Id.ObjectSid.ToString()).RollAngle);
            return math.degrees(-math.atan2(math.cos(roll), math.sin(roll)));
        }

        // Whether the editor turns a building by quarter turns (C3BuildingTurn):
        // one drawn through its construction stages, but a wall or a gate,
        // which turn by their sprites.
        public static bool Turns(C3WorldCatalogs catalogs, C3NationUnit definition) =>
            definition.Definition.Building && !definition.Definition.Wall && !definition.Definition.Gate &&
            catalogs.Construction.TryGetDefinition(definition.Id, out _);

        // A placement's yaw: a building's by quarter turns.
        public static float Facing(C3WorldCatalogs catalogs, C3NationUnit definition, float facing) =>
            DefaultYaw(catalogs, definition) ?? (definition.Definition.Building ? C3BuildingTurn.Nearest(facing) * 90f : facing);

        // The scenery the editor may place: every environment object of the
        // catalog but what the palettes hide, by name.
        public static IEnumerable<string> Scenery(C3WorldCatalogs catalogs)
        {
            var names = new SortedSet<string>(StringComparer.Ordinal);
            foreach (string name in ((C3ObjectCatalog)catalogs.Objects).ObjectNames("env"))
                if (name.ToLowerInvariant() is var sid && !catalogs.Construction.Scenery.Hidden(sid)) names.Add(sid);
            return names;
        }

        // The scenery palette's objects: an object and its variants (burch,
        // burch1..6, desert1.2) are one, named by the variants' common stem,
        // with those that grow in the season (C3Scenery): none winter drops
        // in winter, desert objects only in the desert.
        public static IReadOnlyList<(string Name, string[] Variants)> SceneryObjects(C3WorldCatalogs catalogs, bool winter,
            bool desert)
        {
            var objects = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
            C3Scenery scenery = catalogs.Construction.Scenery;
            foreach (string sid in Scenery(catalogs))
            {
                if (winter && scenery.WinterDrops(sid) || !desert && scenery.DesertOnly(sid)) continue;
                // A deposit shows its desert look in the desert, named as its summer one.
                bool deposit = scenery.TryDeposit(sid, out C3DepositModel look);
                if (deposit && look.Desert != desert) continue;
                string stem = deposit ? look.SummerModel : sid.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9', '.');
                if (stem.Length == 0) stem = sid;
                if (!objects.TryGetValue(stem, out List<string>? variants)) objects.Add(stem, variants = new List<string>());
                variants.Add(sid);
            }
            var listed = new List<(string, string[])>(objects.Count);
            foreach ((string stem, List<string> variants) in objects) listed.Add((stem, variants.ToArray()));
            return listed;
        }

        // An editing session's world names every scenery content up front,
        // after the content its map holds, so any of it may be placed.
        internal static WorldBootstrap WithScenery(WorldBootstrap bootstrap)
        {
            NamedIdCatalog catalog = bootstrap.Catalog;
            var definitions = new List<DefinitionKey>(catalog.DefinitionCount);
            for (int index = 1; index <= catalog.DefinitionCount; index++)
                definitions.Add(catalog.Definition(new DefinitionId((uint)index)));
            var content = new List<ContentKey>(catalog.ContentCount);
            for (int index = 1; index <= catalog.ContentCount; index++)
                content.Add(catalog.Content(new ContentId((uint)index)));
            C3BridgeRules bridge = bootstrap.Catalogs.Rules.Bridge;
            foreach (string sid in Scenery(bootstrap.Catalogs).Concat(bridge.Pieces))
            {
                var key = new ContentKey(bridge.ContentKey(sid));
                if (!catalog.TryResolve(key, out _)) content.Add(key);
            }
            return new WorldBootstrap(bootstrap.Catalogs, new NamedIdCatalog(definitions, content), bootstrap.Blueprint,
                bootstrap.Baseline, bootstrap.StartRules, bootstrap.StartingGrants, bootstrap.Territory,
                bootstrap.StartingResources, bootstrap.Elimination, bootstrap.Preview,
                startingResearch: bootstrap.StartingResearch);
        }

        public static IEnumerable<C3NationUnit> Definitions(C3WorldCatalogs catalogs)
        {
            for (int index = 0; index < catalogs.NationUnits.Count; index++)
            {
                var definition = catalogs.NationUnits.DefinitionAt(index);
                if (Contains(catalogs, definition) || IsWall(catalogs, definition)) yield return definition;
            }
        }
    }
}
