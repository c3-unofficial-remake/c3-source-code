// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3MapGenerator;
using C3Runtime;
using C3World;

namespace C3Presentation
{
    public static class C3EditorMap
    {
        // Sixteen sides, each its own team, with the most resources. The
        // balloon rule stays Custom Game's default: Edit mode sees the whole
        // map anyway, and the map plays under the rule its author sets.
        // A new map is edited with the common addons its author has turned
        // on: their objects are the ones the editor places,
        // and the map needs them.
        private static async Task<C3MatchRules> RulesAsync(C3GameInstallation install, C3SettingsValues values,
            CancellationToken cancellation)
        {
            C3MatchRules rules = new C3MatchRules("", cheats: true).WithAddons(
                C3WorldCatalogLoader.LocalRules(install.AddonsFor(values), values).Addons);
            C3MatchPresets presets = await C3WorldCatalogLoader.LocalPresetsAsync(install, values, cancellation).ConfigureAwait(false);
            return rules.WithResources(presets.Most.Id);
        }

        private static WorldParticipant[] Sides(C3WorldCatalogs catalogs) => catalogs.Nations.EditorSides.Select((nation, index) =>
            new WorldParticipant(new PlayerSlotId((uint)index + 1), $"player{index}", nation, team: (byte)index,
                color: (byte)index)).ToArray();

        public static C3GeneratedWorldSource CreateSource(C3Process process, string gameRoot, GeneratedMap? map = null)
        {
            C3GameInstallation install = process.Install.WithoutAddonPins();
            C3MatchRules rules = RulesAsync(install, process.Settings.Current, CancellationToken.None).GetAwaiter().GetResult();
            return new(gameRoot, install, map ?? Create(), rules: rules, sides: Sides) { Editing = true };
        }

        internal static async Task<C3GeneratedWorldSource> CreateSourceAsync(C3Process process, string gameRoot,
            GeneratedMap? map, CancellationToken cancellation)
        {
            C3GameInstallation install = process.Install.WithoutAddonPins();
            Task<C3MatchRules> rules = RulesAsync(install, process.Settings.Current, cancellation);
            if (!C3Assets.C3AssetSet.ContentReady(gameRoot, C3AddonSet.Empty))
                await Task.WhenAll(rules, Task.Run(() => C3Assets.C3AssetSet.ForGameRoot(gameRoot), cancellation));
            C3MatchRules chosen = await rules;
            await UnityEngine.Awaitable.MainThreadAsync();
            cancellation.ThrowIfCancellationRequested();
            return new(gameRoot, install, map ?? Create(), rules: chosen, sides: Sides) { Editing = true };
        }

        // A new map from the generator, under the editor's sides; its start
        // points become the editor's starts once it runs (C3UIHost). No
        // side has a team: a match team is one of eight, and sixteen sides
        // would not fit.
        public static Task<GeneratedMap> GenerateAsync(C3Process process, string gameRoot,
            MapParameters parameters, CancellationToken cancellationToken) =>
            GenerateAsync(process.Install.WithoutAddonPins(), process.Settings.Current, gameRoot, parameters, cancellationToken);

        internal static async Task<GeneratedMap> GenerateAsync(C3GameInstallation install, C3SettingsValues values, string gameRoot,
            MapParameters parameters, CancellationToken cancellationToken)
        {
            C3MatchRules rules = await RulesAsync(install, values, cancellationToken);
            return await C3GeneratedWorldSource.GenerateAsync(gameRoot, install, new C3MatchSetup(parameters,
                Enumerable.Range(0, parameters.Players).Select(index =>
                    new C3MatchCountry(index, new C3Nation(C3VanillaNations.Austria), 0, index)).ToArray(),
                rules), cancellationToken);
        }


        // A playable map or a save to edit: its world under the rules the
        // world file holds (the editor's, or a save's at its start), cheats
        // on, with the editor's sides on the slots its players leave free,
        // and the snapshot that continues its state: a match file's
        // checkpoint at tick, else its latest. A match keeps neither its
        // custom rules nor its outcome here: the map is edited under its own.
        internal static async Task<(C3MatchWorldSource Source, C3WorldSnapshot Snapshot)> OpenAsync(C3Process process,
            string gameRoot, string path, ulong? tick = null)
        {
            (C3MatchWorldSource opened, C3WorldSnapshot snapshot) = await C3WorldSnapshot.OpenAsync(gameRoot, process.Install, path,
                CancellationToken.None, tick, worldRules: true);
            C3MatchWorld map = opened.World;
            C3MatchRules rules = map.Rules.Continued(new Dictionary<string, string> { ["cheats"] = "on" }, fromMap: false);
            snapshot.Continue(rules);
            CanonicalWorldBlueprint blueprint = map.Blueprint;
            List<WorldParticipant> players = blueprint.Participants.Where(player => !C3MercenaryPlayer.Is(player)).ToList();
            C3WorldCatalogs catalogs = await C3WorldCatalogLoader.LoadAsync(gameRoot, CancellationToken.None, rules,
                process.Install, editing: true);
            players.AddRange(Sides(catalogs).Where(side => players.All(player => player.SlotId != side.SlotId)));
            var editing = new CanonicalWorldBlueprint(blueprint.Timing, blueprint.Terrain, blueprint.Environment,
                C3MercenaryPlayer.With(catalogs.Rules, players));
            return (new C3MatchWorldSource(gameRoot, process.Install, new C3MatchWorld(map.Name, map.Catalog, editing, map.Genesis, rules,
                map.StartingGrants, map.Territory, map.StartingResources, elimination: false, map.Scene, map.StartingResearch))
                { Editing = true, Sids = opened.Sids, Description = opened.Description, Author = opened.Author },
                snapshot);
        }

        public static GeneratedMap Create()
        {
            const int width = 256, height = 256;
            // Canonical centered terrain: X/Z horizontal, Y = 0. Navigation rows
            // run toward -Z, with two traversable half-unit cells per terrain unit.
            return new GeneratedMap
            {
                Parameters = new MapParameters(MapParameters.DefaultSeed, 1),
                Width = width,
                Height = height,
                MaskName = "editor",
                PlayerSpawns = new[] { new GeneratorVector2(0, 0) },
                Heights = new float[width + 1, height + 1],
                Tiles = new TileRecord[width, height],
                Collision = new byte[width * 2, height * 2]
            };
        }
    }
}
