// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Objects;
using C3Rendering;

namespace C3World
{
    // A world file: what a world source opens (blueprint,
    // genesis, the catalog keys, rules, territory and starting resources)
    // and the scene presentation draws it with. Importing a map file or
    // generating a map produces it once; a match archive, a save and our own
    // maps carry it, and C3MatchWorldSource opens it without the map reader
    // or the generator (C3MatchWorldCodec).
    internal sealed class C3MatchWorld
    {
        public C3MatchWorld(
            string name,
            NamedIdCatalog catalog,
            CanonicalWorldBlueprint blueprint,
            CanonicalWorldGenesis genesis,
            C3MatchRules rules,
            IReadOnlyList<C3StartingGrant> startingGrants,
            C3CombatTerritory territory,
            IReadOnlyList<C3StartingLedger> startingResources,
            bool elimination,
            C3MatchWorldScene scene,
            IReadOnlyList<C3StartingResearch>? startingResearch = null,
            C3MissionBlueprint? mission = null)
        {
            Name = name;
            Catalog = catalog;
            Blueprint = blueprint;
            Genesis = genesis;
            Rules = rules;
            StartingGrants = startingGrants;
            Territory = territory;
            StartingResources = startingResources;
            Elimination = elimination;
            Scene = scene;
            StartingResearch = startingResearch ?? C3StartingResearch.None;
            Mission = mission;
        }

        public string Name { get; }
        public NamedIdCatalog Catalog { get; }
        public CanonicalWorldBlueprint Blueprint { get; }
        public CanonicalWorldGenesis Genesis { get; }
        public C3MatchRules Rules { get; }
        public IReadOnlyList<C3StartingGrant> StartingGrants { get; }
        public C3CombatTerritory Territory { get; }
        public IReadOnlyList<C3StartingLedger> StartingResources { get; }
        public IReadOnlyList<C3StartingResearch> StartingResearch { get; }
        public bool Elimination { get; }
        public C3MatchWorldScene Scene { get; }
        public C3MissionBlueprint? Mission { get; }

        // The world an opened source produced. Live proofs stage their units
        // into the source's objects, so a staged world is captured as it is.
        public static C3MatchWorld Capture(IWorldSource source, WorldBootstrap bootstrap)
        {
            (string name, C3MatchWorldScene scene) = source switch
            {
                C3MatchWorldSource world => (world.World.Name, world.World.Scene),
                C3GeneratedWorldSource generated => (Path.GetFileNameWithoutExtension(generated.Generated.MaskName),
                    new C3MatchWorldScene(generated.Environment, generated.ObjectRecords, null,
                        generated.RenderSelection, generated.Generated.Season,
                        generated.Generated.DecalSeason)),
                _ => throw new ArgumentException($"{source.GetType().Name} has no world to capture.", nameof(source))
            };
            return new C3MatchWorld(name, bootstrap.Catalog, bootstrap.Blueprint, bootstrap.Baseline, bootstrap.StartRules,
                bootstrap.StartingGrants, bootstrap.Territory, bootstrap.StartingResources, bootstrap.Elimination,
                scene, bootstrap.StartingResearch, bootstrap.Mission);
        }

        public C3MatchWorld WithRules(C3MatchRules rules) =>
            new(Name, Catalog, Blueprint, Genesis, rules, StartingGrants, Territory, StartingResources, Elimination, Scene,
                StartingResearch, Mission);

        // This world with the editor server's catalog and participants: an
        // opened match file whose editor session appended scenery content IDs
        // (C3ObjectPalette) and free editor sides (C3EditorMap).
        public C3MatchWorld WithEditorCatalog(NamedIdCatalog catalog, IReadOnlyList<WorldParticipant> participants) =>
            new(Name, catalog, new CanonicalWorldBlueprint(Blueprint.Timing, Blueprint.Terrain, Blueprint.Environment,
                participants), Genesis, Rules, StartingGrants, Territory, StartingResources, Elimination, Scene,
                StartingResearch, Mission);

        // This world on other terrain: the editor's, as its brush left it.
        public C3MatchWorld WithTerrain(WorldTerrainBlueprint terrain) =>
            new(Name, Catalog, new CanonicalWorldBlueprint(Blueprint.Timing, terrain, Blueprint.Environment,
                Blueprint.Participants), Genesis, Rules, StartingGrants, Territory, StartingResources, Elimination, Scene,
                StartingResearch, Mission);

        public WorldBootstrap Bootstrap(C3WorldCatalogs catalogs) =>
            new(catalogs, Catalog, Blueprint, Genesis, Rules, StartingGrants, Territory, StartingResources,
                Elimination, startingResearch: StartingResearch, mission: Mission);
    }

    // What presentation draws a world with beyond the blueprint. Without a
    // camera block the world takes the game's default camera, as a
    // generated map does.
    internal sealed class C3MatchWorldScene
    {
        public C3MatchWorldScene(
            C3MapEnvironment environment,
            IReadOnlyList<C3MapObjectRecord> objects,
            C3MapCameraBlock? cameras,
            C3MapRenderSelection renderSelection,
            int season,
            int decalSeason,
            C3MapViews? views = null)
        {
            Environment = environment;
            Objects = objects;
            Cameras = cameras;
            RenderSelection = renderSelection;
            Season = season;
            DecalSeason = decalSeason;
            Views = views ?? new C3MapViews();
        }

        public C3MapEnvironment Environment { get; }
        public IReadOnlyList<C3MapObjectRecord> Objects { get; }
        public C3MapCameraBlock? Cameras { get; }
        public C3MapRenderSelection RenderSelection { get; }
        // The map generator's numbering: 0 summer, 1 autumn, 2 winter, 3 spring, 4 desert.
        public int Season { get; }
        public bool Winter => Season == 2;
        public bool Desert => Season == 4;
        public int DecalSeason { get; }
        public C3MapViews Views { get; }
    }

    // A map's own start views, each optional: the editor's last view, the
    // spectators' start (they have no start position) and each side's.
    // A side without one starts at its start position, a spectator
    // without one over the map's centre (C3UIHost).
    internal sealed class C3MapViews
    {
        public C3PlayerCamera? Edit;
        public C3PlayerCamera? Spectator;
        public readonly Dictionary<uint, C3PlayerCamera> Sides = new();

        public C3MapViews Clone()
        {
            var copy = new C3MapViews { Edit = Edit, Spectator = Spectator };
            foreach ((uint slot, C3PlayerCamera camera) in Sides) copy.Sides.Add(slot, camera);
            return copy;
        }

        // Where a match starts this client's camera: the editor's view in
        // the editor, its side's, or the spectators'.
        public C3PlayerCamera? Start(bool editing, PlayerSlotId side) =>
            editing ? Edit : side.IsValid ? Sides.TryGetValue(side.Value, out C3PlayerCamera camera) ? camera : null : Spectator;
    }

    // Opens a world file; catalogs and assets come from the
    // install.
    public sealed class C3MatchWorldSource : IWorldSource
    {
        // install: the installation whose addons the world's rules and
        // numbering name.
        internal C3MatchWorldSource(string gameRoot, C3Runtime.C3GameInstallation install, C3MatchWorld world,
            string[]? setup = null)
        {
            if (string.IsNullOrWhiteSpace(gameRoot))
            {
                throw new ArgumentException("The Cossacks installation path is empty.", nameof(gameRoot));
            }

            GameRoot = Path.GetFullPath(gameRoot.Trim());
            Install = install;
            World = world;
            Setup = setup ?? Array.Empty<string>();
        }

        public string GameRoot { get; }
        internal C3Runtime.C3GameInstallation Install { get; }
        // The generated match's public setup list, empty for a map file; a
        // match continued from the archive records it again.
        internal string[] Setup { get; }
        // The labels its server wrote for that setup (C3MatchMeta.mapLabels).
        internal string MapLabels { get; private set; } = string.Empty;
        internal string? ArchivePath { get; private set; }
        // The archive's numbering, which a match on its world keeps: its
        // snapshots and feed are stored in it.
        internal C3SidTable Sids { get; set; } = C3SidTable.Empty;
        public string Name => World.Name;
        internal string? SaveTitle { get; set; }
        internal Guid? ReportMatchId { get; private set; }

        // A map file's description and author (C3MatchMeta).
        internal string Description { get; set; } = string.Empty;
        internal string Author { get; set; } = string.Empty;
        internal C3MatchWorld World { get; }

        public async ValueTask<WorldBootstrap> OpenAsync(CancellationToken cancellationToken,
            C3Runtime.C3LoadProgress? progress = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            C3WorldCatalogs catalogs = await C3WorldCatalogLoader.LoadAsync(GameRoot, cancellationToken, World.Rules, Install, Editing,
                progress);
            WorldBootstrap bootstrap = World.Bootstrap(catalogs.Numbered(Sids));
            return Editing ? C3ObjectPalette.WithScenery(bootstrap) : bootstrap;
        }

        // An editing session's world, which names every scenery up front.
        internal bool Editing { get; set; }

        // The same world under a continued match's rules (C3MatchRules.Continued).
        internal C3MatchWorldSource WithRules(C3MatchRules rules) => rules.Equals(World.Rules)
            ? this
            : new C3MatchWorldSource(GameRoot, Install, World.WithRules(rules), Setup)
                { ArchivePath = ArchivePath, SaveTitle = SaveTitle, Sids = Sids, Description = Description, Author = Author,
                  ReportMatchId = ReportMatchId, MapLabels = MapLabels };

        internal static async Task<C3MatchWorldSource> OpenAsync(string gameRoot, C3Runtime.C3GameInstallation install,
            C3MatchContainerReader archive)
        {
#if C3_BUILD_PRODUCTION
            C3ReplayFeed.RequireOpenable(archive.Meta);
#endif
            if (!archive.Meta.Has(C3MatchWorldCodec.Section)) throw new InvalidDataException("The file has no world.");
            // The newest installed version of each recorded one's major loads
            // in place of the player's choice.
            C3Runtime.C3AddonNeeds.Pin(install, C3MatchAddons.Needs(archive.Meta.addons));
            C3MatchAddons.Require(install.Addons, archive.Meta.addons);
            // Its match loads exactly the addons the file recorded.
            C3MatchWorld world = await C3MatchWorldCodec.DecodeAsync(archive);
            world = world.WithRules(world.Rules.WithAddons(Array.ConvertAll(archive.Meta.addons, addon => addon.id)));

            return new C3MatchWorldSource(gameRoot, install, world, archive.Meta.setup)
                { ArchivePath = archive.Path, Sids = archive.Sids, Description = archive.Meta.description, Author = archive.Meta.author,
                  MapLabels = archive.Meta.mapLabels,
                  SaveTitle = archive.Meta.Has(C3WorldSnapshot.Section) ? C3SavedGame.NameOf(archive, archive.Path) : null,
                  ReportMatchId = Guid.TryParse(archive.Meta.reportMatchId, out Guid id) && id != Guid.Empty ? id : null };
        }
    }
}
