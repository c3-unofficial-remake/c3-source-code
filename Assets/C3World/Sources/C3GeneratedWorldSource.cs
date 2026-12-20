// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Gameplay;
using C3MapGenerator;
using C3Navigation;
using C3Objects;
using C3Rendering;
using C3Runtime;

namespace C3World
{
    /// <summary>
    /// Authority source for a map a generator produced (C3MapGeneration).
    /// It contains no Unity object lifetime or presentation code.
    /// </summary>
    public sealed class C3GeneratedWorldSource : IWorldSource
    {
        private readonly GeneratedMap generated;
        private readonly Func<int, int, float> heightSample;
        private readonly C3MatchSetup? setup;
        private readonly C3MatchRules? rules;
        private readonly C3GameInstallation install;
        private readonly Func<C3WorldCatalogs, IReadOnlyList<WorldParticipant>>? sides;
        private readonly int? startingResourceAmount;
        private readonly Func<IReadOnlyList<C3MapObjectRecord>, Func<float, float, float>, IReadOnlyList<C3MapObjectRecord>>? stage;
        private IReadOnlyList<C3MapObjectRecord>? objectRecords;

        // Without a match setup the map keeps its authored units and inferred
        // participants, as the editor map and synthetic benchmarks need.
        // stage rewrites the generated objects before genesis and
        // presentation read them; live proofs place their units with it.
        // sides are the participants of a map without units, by the
        // catalogs; without them it has one, of the first editor side's
        // nation. install: the installation whose addons the rules name.
        public C3GeneratedWorldSource(string gameRoot, C3GameInstallation install, GeneratedMap generated, C3MatchSetup? setup = null,
            Func<IReadOnlyList<C3MapObjectRecord>, Func<float, float, float>, IReadOnlyList<C3MapObjectRecord>>? stage = null, int? startingResourceAmount = null, C3MatchRules? rules = null,
            Func<C3WorldCatalogs, IReadOnlyList<WorldParticipant>>? sides = null)
        {
            this.sides = sides;
            this.install = install;
            if (startingResourceAmount < 0) throw new ArgumentOutOfRangeException(nameof(startingResourceAmount));
            this.stage = stage;
            this.startingResourceAmount = startingResourceAmount;
            if (string.IsNullOrWhiteSpace(gameRoot))
            {
                throw new ArgumentException("The Cossacks installation path is empty.", nameof(gameRoot));
            }

            GameRoot = Path.GetFullPath(gameRoot.Trim());
            this.generated = generated;
            heightSample = (x, z) => generated.Heights[x, z];
            this.setup = setup;
            this.rules = setup?.Rules ?? rules;
            if (setup != null && !setup.Map.Equals(generated.Parameters))
            {
                throw new ArgumentException(
                    "The generated map was not produced from the match setup.",
                    nameof(setup));
            }
            if (this.generated.Parameters == null)
            {
                throw new ArgumentException(
                    "Generated map parameters are missing.",
                    nameof(generated));
            }

            if (this.generated.EnvironmentObjects == null)
            {
                throw new ArgumentException(
                    "Generated environment objects are missing.",
                    nameof(generated));
            }

            if (this.generated.StartingUnits == null)
            {
                throw new ArgumentException(
                    "Generated starting units are missing.",
                    nameof(generated));
            }

            if (this.generated.WaterFields == null)
            {
                throw new ArgumentException(
                    "Generated water fields are missing.",
                    nameof(generated));
            }

            if (!Directory.Exists(GameRoot))
            {
                throw new DirectoryNotFoundException(GameRoot);
            }

            Environment = C3DefaultEnvironmentReader.Read(GameRoot);
            RenderSelection = C3MapRenderSelection.ForGenerated(
                this.generated.Season);
        }

        public string GameRoot { get; }

        internal C3GameInstallation Install => install;

        public GeneratedMap Generated => generated;

        public C3MatchSetup? Setup => setup;

        // The map records genesis imported; presentation must build the same set.
        public IReadOnlyList<C3MapObjectRecord> ObjectRecords => objectRecords ??
            throw new InvalidOperationException("The generated world source has not been opened.");

        public C3MapEnvironment Environment { get; }

        public C3MapRenderSelection RenderSelection { get; }

        public async ValueTask<WorldBootstrap> OpenAsync(
            CancellationToken cancellationToken,
            C3LoadProgress? progress = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            C3WorldCatalogs catalogs = await C3WorldCatalogLoader.LoadAsync(
                GameRoot,
                cancellationToken, rules ?? C3MatchRules.Default, install, editing: Editing, progress: progress);
            C3ObjectCatalog objectCatalog = (C3ObjectCatalog)catalogs.Objects;
            C3NationUnitCatalog gameplayCatalog =
                catalogs.NationUnits;
            cancellationToken.ThrowIfCancellationRequested();
            CanonicalGeneratedData data = Import(
                catalogs,
                objectCatalog,
                gameplayCatalog,
                cancellationToken,
                progress);
            CanonicalWorldBlueprint blueprint = new(
                SimulationTimingPolicy.Standard,
                data.Terrain,
                data.Environment,
                data.Participants);
            CanonicalWorldGenesis genesis = new(
                data.NextEntityId,
                data.Catalog,
                data.Entities);
            var bootstrap = new WorldBootstrap(
                catalogs,
                data.Catalog,
                blueprint,
                genesis,
                rules,
                data.StartingGrants,
                elimination: setup != null,
                preview: setup?.Preview ?? C3MapPreview.Full,
                territoryPoints: generated.PlayerSpawns.Select(spawn => new Unity.Mathematics.float2(spawn.X, -spawn.Z)).ToArray(),
                // Teammates that share a start claim that point's region, wherever their seats stand.
                territoryPointOf: setup is { SharesPoints: true }
                    ? setup.Countries.Select((_, index) => index).ToDictionary(index => C3MatchSetup.SlotOf(index).Value, setup.SpawnPoint)
                    : null,
                startingResources: startingResourceAmount is int amount
                    ? data.Participants.Select(player => new C3StartingLedger(player.SlotId,
                        amount, amount, amount, amount, amount, amount)).ToArray() : null,
                startingResearch: data.StartingResearch);
            return Editing || NamesScenery ? C3ObjectPalette.WithScenery(bootstrap) : bootstrap;
        }

        // An editing session's world, which names every scenery up front.
        internal bool Editing { get; set; }

        // A scenario's world, whose script may place scenery the generator
        // never chose, so it names every scenery up front too.
        internal bool NamesScenery { get; set; }

        private CanonicalGeneratedData Import(
            C3WorldCatalogs catalogs,
            C3ObjectCatalog objectCatalog,
            C3NationUnitCatalog gameplayCatalog,
            CancellationToken cancellationToken,
            C3LoadProgress? progress)
        {
            int width = generated.Width;
            int height = generated.Height;
            ValidateGridShapes(width, height);

            List<float> heights = new(checked((width + 1) * (height + 1)));
            for (int x = 0; x <= width; x++)
            {
                for (int y = 0; y <= height; y++)
                {
                    heights.Add(generated.Heights[x, y]);
                }
            }

            List<C3StartingGrant> grants = new();
            List<C3StartingResearch> research = new();
            IReadOnlyList<WorldParticipant>? declaredParticipants = null;
            // An editor's map starts bare: its start markers place the starting
            // units when a match starts from it.
            IReadOnlyList<GeneratedStartingUnit>? startingUnits = Editing ? Array.Empty<GeneratedStartingUnit>() : null;
            if (setup != null)
            {
                declaredParticipants = DeclareParticipants(setup);
                startingUnits = CreateStartingUnits(setup, gameplayCatalog, catalogs.NationRosters, catalogs.Presets, grants);
                research.AddRange(StartingResearch(setup, catalogs));
            }

            objectRecords = C3GeneratedMapObjectRecords.Create(generated, objectCatalog, startingUnits, catalogs.Construction);
            if (stage != null)
            {
                IReadOnlyList<C3MapObjectRecord> unstaged = objectRecords;
                objectRecords = stage(objectRecords, (x, z) => TerrainHeight(x, -z));
                // The generator cut the ground under each deposit; one staged
                // away gets it back, as presentation does under the others.
                var kept = new HashSet<int>(objectRecords.Select(record => record.SerializedIndex));
                C3MapObjectRecord[] dropped = unstaged.Where(record => !kept.Contains(record.SerializedIndex)).ToArray();
                if (dropped.Length > 0)
                    new C3Terrain.C3DepositTerrain(C3Assets.C3AssetSet.ForGameRoot(GameRoot, progress), generated.Snowy
                        ? C3Terrain.C3TerrainSeason.Winter : C3Terrain.C3TerrainSeason.Summer, objectCatalog.Scenery).RestoreGround(width, height,
                        (x, y) =>
                        {
                            TileRecord tile = generated.Tiles[x, y];
                            return C3Terrain.C3TerrainCell.Create((byte)tile.TopLeft, (byte)tile.BottomLeft, (byte)tile.TopRight, (byte)tile.BottomRight, 0);
                        },
                        (x, y, cell) => generated.Tiles[x, y] = new TileRecord(cell.Material0, cell.Material1, cell.Material2, cell.Material3),
                        dropped);
            }

            List<WorldTerrainCell> cells = new(checked(width * height));
            for (int x = 0; x < width; x++)
            {
                for (int y = 0; y < height; y++)
                {
                    TileRecord tile = generated.Tiles[x, y];
                    cells.Add(new WorldTerrainCell(
                        MaterialIndex(tile.TopLeft, x, y, "top-left"),
                        MaterialIndex(tile.BottomLeft, x, y, "bottom-left"),
                        MaterialIndex(tile.TopRight, x, y, "top-right"),
                        MaterialIndex(tile.BottomRight, x, y, "bottom-right"),
                        0, (C3CellSeason)(generated.Seasons?[x, y] ?? 0)));
                }
            }

            int navigationWidth = checked(width * 2);
            int navigationHeight = checked(height * 2);
            List<int> navigationTags = new(checked(navigationWidth * navigationHeight));
            for (int row = 0; row < navigationHeight; row++)
            {
                for (int column = 0; column < navigationWidth; column++)
                {
                    navigationTags.Add(generated.Collision[column, row]);
                }
            }

            WorldTerrainBlueprint terrain = new(
                width,
                height,
                heights,
                cells,
                navigationWidth,
                navigationHeight,
                0.5f,
                WorldNavigationRowDirection.NegativeZ,
                navigationTags,
                generated.WaterFields.Where(field => field.Width > 0 && field.Height > 0).Select(field =>
                    new WorldWaterField(new Unity.Mathematics.float4(
                        field.X - field.Width * 0.5f, -field.Z - field.Height * 0.5f,
                        field.X + field.Width * 0.5f, -field.Z + field.Height * 0.5f),
                        field.Y)).ToArray(),
                C3Water.C3WaterCatalog.SurfaceOffset(objectCatalog.Assets, -1));
            WorldEnvironmentBlueprint environment =
                C3CanonicalWorldImport.ImportEnvironment(Environment);

            C3CanonicalWorldImport.ImportedGenesis genesis =
                C3CanonicalWorldImport.ImportGenesis(
                    objectRecords,
                    objectCatalog,
                    gameplayCatalog,
                    catalogs.Construction,
                    catalogs.Rules,
                    cancellationToken,
                    declaredParticipants: declaredParticipants);

            return new CanonicalGeneratedData(
                genesis.Catalog,
                terrain,
                environment,
                // An empty editor map still needs a local player for commands,
                // economy and presentation, even before it contains any units.
                C3MercenaryPlayer.With(catalogs.Rules, genesis.Participants.Count == 0
                    ? sides?.Invoke(catalogs) ?? new[]
                    {
                        new WorldParticipant(
                            new PlayerSlotId(1),
                            "player0",
                            catalogs.Nations.EditorSides[0],
                            team: 0,
                            color: 0)
                    }
                    : genesis.Participants),
                genesis.Entities,
                genesis.NextEntityId,
                grants,
                research);
        }

        // Each player's research its start option gives it completed.
        private IEnumerable<C3StartingResearch> StartingResearch(C3MatchSetup setup, C3WorldCatalogs catalogs)
        {
            C3StartingSettings settings = C3StartingSettings.Load(GameRoot, install, setup.Rules);
            string option = catalogs.Presets.StartOptions[setup.Rules.StartingUnits].Id;
            for (int index = 0; index < setup.Countries.Count; index++)
            {
                string countrySid = setup.Countries[index].CountrySid;
                PlayerSlotId slot = new(checked((uint)index + 1));
                foreach (C3ResearchId id in C3StartingSet.Research(catalogs.Research, countrySid,
                             settings.Research(option, countrySid)))
                    yield return new C3StartingResearch(slot, id);
            }
        }

        // Generator player k is match player k; records name it "player{k}".
        private static IReadOnlyList<WorldParticipant> DeclareParticipants(C3MatchSetup setup)
        {
            WorldParticipant[] participants = new WorldParticipant[setup.Countries.Count];
            for (int index = 0; index < participants.Length; index++)
            {
                C3MatchCountry player = setup.Countries[index];
                participants[index] = new WorldParticipant(
                    new PlayerSlotId(checked((uint)index + 1)),
                    $"player{index}",
                    player.CountrySid,
                    checked((byte)player.Team),
                    checked((byte)player.Color));
            }

            return participants;
        }

        private IReadOnlyList<GeneratedStartingUnit> CreateStartingUnits(
            C3MatchSetup setup,
            C3NationUnitCatalog catalog,
            C3NationRosterCatalog rosters,
            C3MatchPresets presets,
            List<C3StartingGrant> grants)
        {
            List<GeneratedStartingUnit> units = new();
            // A generated map places nothing for its sides, so auto gives each its set (C3StartingSet.Adds).
            if (presets.StartOptions[setup.Rules.StartingUnits].Peasants)
            {
                // The generator placed them; each player gets the first peasant
                // member of their nation.
                foreach (GeneratedStartingUnit unit in generated.StartingUnits)
                {
                    int country = -1;
                    for (int index = 0; index < setup.Countries.Count; index++)
                        if (generated.SeatIndex(setup.SpawnPoint(index), setup.Seat(index)) == unit.PlayerIndex) { country = index; break; }
                    if (country < 0) continue;
                    string countrySid = setup.Countries[country].CountrySid;
                    if (!rosters.TryGetPeasant(countrySid, out C3NationUnitId peasantId) ||
                        !catalog.TryGet(peasantId, out C3NationUnit peasant))
                        throw new InvalidDataException($"Nation '{countrySid}' has no peasant.");
                    units.Add(new GeneratedStartingUnit(country,
                        peasant.Id.ObjectSid.ToString(), unit.X, unit.Y, unit.Z));
                }

                return units;
            }

            // The original's starting units, drawn after SetRandomKey(randkey1).
            C3StartingSettings settings = C3StartingSettings.Load(GameRoot, install, setup.Rules);
            GeneratorRandom random = new();
            random.SetRandomKey(setup.Map.Randkey1);
            for (int index = 0; index < setup.Countries.Count; index++)
            {
                GeneratorVector2 spawn = generated.SeatAt(setup.SpawnPoint(index), setup.Seat(index));
                PlayerSlotId slot = new(checked((uint)index + 1));
                C3StartingPlan plan = settings.Plan(setup.Rules.StartingUnits,
                    setup.Countries[index].CountrySid, spawn.X, spawn.Z);
                foreach ((C3ResourceKind kind, int amount) in plan.Resources)
                {
                    if (amount > 0) grants.Add(new C3StartingGrant(slot, kind, amount));
                }

                string countrySid = setup.Countries[index].CountrySid;
                foreach (C3StartingCell cell in plan.Cells)
                {
                    if (C3StartingSet.Member(catalog, rosters, cell) is not { } definition) continue;
                    (float x, float z) = C3StartingSet.Place(random, definition, cell);
                    string memberCountry = definition.Id.NationSid.ToString();
                    units.Add(new GeneratedStartingUnit(index, definition.Id.ObjectSid.ToString(), x,
                        TerrainHeight(x, z), z, memberCountry == countrySid ? string.Empty : memberCountry,
                        definition.Definition.Building));
                }
            }

            return units;
        }

        // The generator's run for a match, with its start layout: the seats of
        // teammates that share a point, and every start point's ground
        // reserved for its player's start option.
        public static async Task<GeneratedMap> GenerateAsync(string gameRoot, C3GameInstallation install, C3MatchSetup setup,
            CancellationToken cancellationToken, C3LoadProgress? progress = null)
        {
            bool peasants = await Task.Run(() => Peasants(install, setup.Rules, cancellationToken), cancellationToken);
            C3WorldCatalogs? catalogs = peasants
                ? null
                : await C3WorldCatalogLoader.LoadAsync(gameRoot, cancellationToken, setup.Rules, install, progress: progress);
            GeneratorStartLayout start = StartLayout(gameRoot, install, setup, catalogs);
            return await C3LoadProgress.Track(progress, Task.Run(
                () => C3MapGeneration.Generate(install, setup.Rules, setup.Map, start, null, cancellationToken), cancellationToken));
        }

        // Whether the parameters-only map is the match's: no start option
        // reserves ground, no teammates share a start, and no generator
        // can place by the teams.
        public static async Task<bool> PreviewIsMatchMapAsync(C3MatchSetup setup, C3GameInstallation install,
            CancellationToken cancellationToken) =>
            !setup.SharesPoints && setup.Countries.All(country => country.Team == 0) &&
            (await C3WorldCatalogLoader.PresetsAsync(install, setup.Rules, cancellationToken: cancellationToken))
                .StartOptions[setup.Rules.StartingUnits].Peasants;

        // Whether the start option is the generator's start-point peasants
        // rather than the gameplay data's starts.
        private static bool Peasants(C3GameInstallation install, C3MatchRules rules, CancellationToken cancellationToken) =>
            C3WorldCatalogLoader.Presets(install, rules, cancellationToken: cancellationToken).StartOptions[rules.StartingUnits].Peasants;

        private static GeneratorStartLayout StartLayout(string gameRoot, C3GameInstallation install, C3MatchSetup setup,
            C3WorldCatalogs? catalogs)
        {
            C3StartingSettings? settings = catalogs == null ? null : C3StartingSettings.Load(gameRoot, install, setup.Rules);
            // A point nobody takes still has its seat.
            int[] seated = setup.SharesPoints
                ? setup.Seated().Select(count => Math.Max(count, 1)).ToArray()
                : Array.Empty<int>();
            int SeatIndex(int country)
            {
                if (seated.Length == 0) return setup.SpawnPoint(country);
                int index = setup.Seat(country);
                for (int point = 0; point < setup.SpawnPoint(country); point++) index += seated[point];
                return index;
            }
            var reservations = new IReadOnlyList<GeneratorReservation>[seated.Length == 0 ? setup.Map.Players : seated.Sum()];
            for (int index = 0; index < reservations.Length; index++) reservations[index] = Array.Empty<GeneratorReservation>();
            for (int index = 0; index < setup.Countries.Count; index++)
            {
                List<GeneratorReservation> circles = new();
                if (settings != null)
                    foreach (C3StartingCell cell in settings.Plan(setup.Rules.StartingUnits,
                                 setup.Countries[index].CountrySid, 0f, 0f).Cells)
                        if (C3StartingSet.Member(catalogs!.NationUnits, catalogs.NationRosters, cell) is { } definition)
                            circles.Add(new GeneratorReservation(cell.X, cell.Z, definition.Definition.Building ? 5f : 1f));
                reservations[SeatIndex(index)] = circles;
            }

            // Teammates share a point, so a point's players have one team.
            var teams = new int[setup.Map.Players];
            for (int index = 0; index < setup.Countries.Count; index++)
                teams[setup.SpawnPoint(index)] = setup.Countries[index].Team;
            return new GeneratorStartLayout(reservations, assignedReservations: setup.SpawnPoints != null, seated, teams);
        }

        // Bilinear height at an original X/Z, matching the canonical terrain layout.
        private float TerrainHeight(float sourceX, float sourceZ) =>
            C3Terrain.C3Heightmap.SampleHeight(generated.Width, generated.Height,
                heightSample, sourceX, -sourceZ);

        private void ValidateGridShapes(int width, int height)
        {
            if (generated.Heights == null ||
                generated.Heights.GetLength(0) != width + 1 ||
                generated.Heights.GetLength(1) != height + 1)
            {
                throw new InvalidDataException(
                    "Generated heightmap must expose width+1 by height+1 samples.");
            }

            if (generated.Tiles == null ||
                generated.Tiles.GetLength(0) != width ||
                generated.Tiles.GetLength(1) != height)
            {
                throw new InvalidDataException(
                    "Generated tile map must expose width by height cells.");
            }

            if (generated.Collision == null ||
                generated.Collision.GetLength(0) != width * 2 ||
                generated.Collision.GetLength(1) != height * 2)
            {
                throw new InvalidDataException(
                    "Generated collision map must expose 2*width by 2*height cells.");
            }
        }

        private static byte MaterialIndex(
            int tile,
            int x,
            int y,
            string corner)
        {
            if ((uint)tile > byte.MaxValue)
            {
                throw new InvalidDataException(
                    $"Generated tile index {tile} at {x},{y} ({corner}) " +
                    "is outside the canonical cell range.");
            }

            return (byte)tile;
        }

        private sealed class CanonicalGeneratedData
        {
            public CanonicalGeneratedData(
                NamedIdCatalog catalog,
                WorldTerrainBlueprint terrain,
                WorldEnvironmentBlueprint environment,
                IReadOnlyList<WorldParticipant> participants,
                IReadOnlyList<GenesisEntityDeclaration> entities,
                WorldEntityId nextEntityId,
                IReadOnlyList<C3StartingGrant> startingGrants,
                IReadOnlyList<C3StartingResearch> startingResearch)
            {
                Catalog = catalog;
                Terrain = terrain;
                Environment = environment;
                Participants = participants;
                Entities = entities;
                NextEntityId = nextEntityId;
                StartingGrants = startingGrants;
                StartingResearch = startingResearch;
            }

            public NamedIdCatalog Catalog { get; }
            public WorldTerrainBlueprint Terrain { get; }
            public WorldEnvironmentBlueprint Environment { get; }
            public IReadOnlyList<WorldParticipant> Participants { get; }
            public IReadOnlyList<GenesisEntityDeclaration> Entities { get; }
            public WorldEntityId NextEntityId { get; }
            public IReadOnlyList<C3StartingGrant> StartingGrants { get; }
            public IReadOnlyList<C3StartingResearch> StartingResearch { get; }
        }
    }
}
