// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using C3Decals;
using C3Objects;
using C3Rendering;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;
using UnityEngine;

namespace C3World
{
    // The world file format (C3MatchWorld): named tables of rows, a column
    // per field of each row's generated layout (C3SnapshotLayouts), under a
    // prefix.
    //
    //   manifest.bin  magic "C3WORLD\0", version, the string table's size,
    //                 every table's name, row type, row count and fields by
    //                 name, then the column table
    //   strings.bin, string-lengths.bin    every name, by index
    //   <table>/<field>.bin                one column per field
    //   terrain/<hash>.bin, terrain.bin    the terrain (C3TerrainChunks): its
    //                                      chunks, then the record naming them
    //
    // A reader takes each field by name: one the file lacks reads as zero,
    // one this build dropped is skipped, and a table the file lacks has no
    // rows. A field keeps its kind; a retyped field takes a new name.
    //
    // Files come from other machines: every column must be the size its
    // table's count makes it before it is inflated, every index is checked.
    internal static partial class C3MatchWorldCodec
    {
        public const uint Version = 6;
        public const uint OldestVersion = 6;
        public const string Section = "world";
        public const string Prefix = "world/";
        public const string ManifestEntry = Prefix + "manifest.bin";
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("C3WORLD\0");
        public const string TerrainEntry = Prefix + "terrain.bin";
        private const string ChunkPrefix = Prefix + "terrain/";
        private const int MaximumCells = C3TerrainChunks.MaximumCells;
        private const int MaximumNavigationCells = C3TerrainChunks.MaximumNavigationCells;
        // Above 50,000 units and whatever does not grow with the map.
        public const int MaximumCount = 500_000;
        // Scenery, its records, decals and water fields grow with the map:
        // a map holds fewer than this per cell on top of MaximumCount.
        private const int MaximumPerCell = 4;
        private const int MaximumTables = 64;
        // Bounded by the map's declared size (Scaled); every other table by
        // MaximumCount.
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly string[] ScaledTables = { "objects", "records", "eulers", "decals" };

        private enum Declaration : byte
        {
            Unit,
            Building,
            Scenery
        }

        // Any thread. Refuses a world beyond the decoder's limits, so it never
        // writes a file that cannot be opened.
        public static IReadOnlyList<(string Entry, byte[] Bytes)> Encode(C3MatchWorld world)
        {
            WorldTerrainBlueprint terrain = world.Blueprint.Terrain;
            if (terrain.Width > MaximumCells || terrain.Height > MaximumCells ||
                terrain.NavigationWidth > MaximumNavigationCells || terrain.NavigationHeight > MaximumNavigationCells ||
                world.Genesis.Entities.Count > Scaled(terrain.Width, terrain.Height) ||
                world.Scene.Objects.Count > Scaled(terrain.Width, terrain.Height) ||
                terrain.WaterFields.Count > Scaled(terrain.Width, terrain.Height))
            {
                throw new InvalidDataException(
                    $"The world ({terrain.Width}x{terrain.Height}, {world.Genesis.Entities.Count} entities) is beyond the format's limits.");
            }

            C3SnapshotStrings strings = new();
            List<C3SnapshotTable> rows = new();
            C3SnapshotWriter tables = new("", default, strings, rows);
            NamedIdCatalog catalog = world.Catalog;
            WorldEnvironmentBlueprint environment = world.Blueprint.Environment;
            tables.Row("header", new HeaderRow
            {
                TicksPerSecond = world.Blueprint.Timing.SimulationTicksPerSecond,
                SnapshotsPerSecond = world.Blueprint.Timing.SnapshotsPerSecond,
                Start = environment.InitialDateTime.Ticks, ClockEnabled = environment.ClockEnabled,
                ClockRate = environment.ClockRate, Sun = Orbit(environment.Sun), Moon = Orbit(environment.Moon),
                Width = terrain.Width, Height = terrain.Height, NavigationWidth = terrain.NavigationWidth,
                NavigationHeight = terrain.NavigationHeight, NavigationCellSize = terrain.NavigationCellSize,
                NavigationRowDirection = (byte)terrain.NavigationRowDirection,
                NextEntityId = world.Genesis.NextEntityId.Value,
                HasHour = environment.Hour.HasValue, Hour = environment.Hour ?? 0f
            });
            tables.Rows("definitions", Enumerable.Range(1, catalog.DefinitionCount)
                .Select(index => new NameRow { Value = tables.Text(catalog.Definition(new DefinitionId((uint)index)).Value) })
                .ToArray());
            tables.Rows("contents", Enumerable.Range(1, catalog.ContentCount)
                .Select(index => new NameRow { Value = tables.Text(catalog.Content(new ContentId((uint)index)).Value) })
                .ToArray());
            tables.Rows("players", world.Blueprint.Participants.Select(participant => new PlayerRow
            {
                Slot = participant.SlotId.Value, Name = tables.Text(participant.DisplayName),
                Country = tables.Text(participant.CountrySid), Team = participant.Team, Color = participant.Color,
                Friends = participant.Friends
            }).ToArray());
            WriteGenesis(tables, world.Genesis);
            WriteRecords(tables, world.Scene.Objects);
            WriteEnvironment(tables, world.Scene.Environment);
            C3MapCameraBlock? cameras = world.Scene.Cameras;
            tables.Row("scene", new SceneRow
            {
                HasCameras = cameras != null,
                Target = cameras?.MainCamera.Target ?? Vector3.zero,
                Position = cameras?.MainCamera.Position ?? Vector3.zero, Up = cameras?.MainCamera.Up ?? Vector3.zero,
                FocalLength = cameras?.MainCamera.FocalLength ?? 0f, DepthOfView = cameras?.MainCamera.DepthOfView ?? 0f,
                ColorTableIndex = world.Scene.RenderSelection.ColorTableIndex,
                PostEffectIndex = world.Scene.RenderSelection.PostEffectIndex,
                DecalSeason = world.Scene.DecalSeason, Season = world.Scene.Season
            });
            C3MapViews views = world.Scene.Views;
            var viewRows = new List<ViewRow>();
            if (views.Edit is { } edit) viewRows.Add(new ViewRow { Kind = EditView, Camera = edit });
            if (views.Spectator is { } spectator) viewRows.Add(new ViewRow { Kind = SpectatorView, Camera = spectator });
            foreach ((uint slot, C3PlayerCamera camera) in views.Sides)
                viewRows.Add(new ViewRow { Kind = SideView, Slot = slot, Camera = camera });
            tables.Rows("views", viewRows.ToArray());
            tables.Row("start", new StartRow
            {
                Rules = tables.Text(world.Rules.ToText()), TerritoryWidth = world.Territory.MapWidth,
                TerritoryHeight = world.Territory.MapHeight, Elimination = world.Elimination
            });
            tables.Rows("grants", world.StartingGrants.Select(grant => new GrantRow
            {
                Player = grant.Player.Value, Kind = (int)grant.Kind, Amount = grant.Amount
            }).ToArray());
            tables.Rows("research", world.StartingResearch.Select(granted => new ResearchRow
            {
                Player = granted.Player.Value, Nation = tables.Text(granted.Research.NationSid.ToString()),
                Research = tables.Text(granted.Research.ResearchSid.ToString())
            }).ToArray());
            // A start point of the map is a row with no owner.
            tables.Rows("territory", world.Territory.Starts.Select(start => new TerritoryRow
            {
                Owner = start.Owner.Value, Position = start.Position, StartingSet = (byte)start.StartingSet, Point = start.Point + 1
            }).Concat(world.Territory.Points.Select(point => new TerritoryRow { Position = point })).ToArray());
            tables.Rows("ledgers", world.StartingResources.Select(ledger => new LedgerRow
            {
                Player = ledger.Player.Value, Food = ledger.Food, Wood = ledger.Wood, Stone = ledger.Stone,
                Gold = ledger.Gold, Iron = ledger.Iron, Coal = ledger.Coal
            }).ToArray());
            WriteMission(tables, world.Mission);
            List<(string Entry, byte[] Bytes)> entries = new(Encode(strings, rows));
            (byte[] record, IReadOnlyList<(byte[] Hash, byte[] Bytes)> chunks) = C3TerrainChunks.Encode(terrain);
            foreach ((byte[] hash, byte[] bytes) in chunks) entries.Add((ChunkEntry(hash), bytes));
            entries.Add((TerrainEntry, record));
            return entries;
        }

        // A terrain chunk's entry, by its hash.
        public static string ChunkEntry(byte[] hash) =>
            ChunkPrefix + BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant() + ".bin";

        public static bool TryChunk(string entry, out byte[] hash)
        {
            hash = Array.Empty<byte>();
            if (!entry.StartsWith(ChunkPrefix, StringComparison.Ordinal) || !entry.EndsWith(".bin", StringComparison.Ordinal))
                return false;
            string hex = entry[ChunkPrefix.Length..^4];
            if (hex.Length != 2 * C3TerrainChunks.HashBytes) throw new InvalidDataException("A terrain chunk's name is not a hash.");
            hash = new byte[C3TerrainChunks.HashBytes];
            for (int index = 0; index < hash.Length; index++)
                if (!byte.TryParse(hex.AsSpan(index * 2, 2), System.Globalization.NumberStyles.AllowHexSpecifier,
                        System.Globalization.CultureInfo.InvariantCulture, out hash[index]))
                    throw new InvalidDataException("A terrain chunk's name is not a hash.");
            return true;
        }

        private static IReadOnlyList<(string Entry, byte[] Bytes)> Encode(C3SnapshotStrings strings,
            List<C3SnapshotTable> tables)
        {
            C3ColumnWriter columns = new();
            int stringBytes = columns.Strings(strings.All);
            using MemoryStream manifest = new();
            using BinaryWriter writer = new(manifest);
            writer.Write(Magic);
            writer.Write(Version);
            writer.Write(strings.All.Count);
            writer.Write(stringBytes);
            C3RowTables.Write(writer, columns, tables, C3SnapshotFormat.Build.Current, "");
            C3EnumTable.Write(writer, C3SnapshotLayouts.Enums);
            List<(string Entry, byte[] Bytes)> entries = new(columns.Encode(Prefix, writer));
            writer.Flush();
            entries.Insert(0, (ManifestEntry, manifest.ToArray()));
            return entries;
        }

        // The file's tables, rows joined from their field columns by name.
        private static async Task<C3SnapshotReader> ReadTables(C3MatchContainerReader archive, BinaryReader manifest)
        {
            if (!manifest.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic))
                throw new InvalidDataException("The file's world manifest is not one.");
            C3ReplayFeed.RequireVersion(manifest.ReadUInt32(), OldestVersion, Version);
            int stringCount = Bounded(manifest.ReadInt32(), 0, Scaled(MaximumCells, MaximumCells));
            int stringBytes = Bounded(manifest.ReadInt32(), 0, (int)C3Columns.MaximumTotalBytes);
            C3SnapshotTable[] tables = C3RowTables.Read(manifest, C3SnapshotFormat.Build.Current, (_, name) =>
                Array.IndexOf(ScaledTables, name) >= 0 ? Scaled(MaximumCells, MaximumCells) : MaximumCount, MaximumTables);
            Dictionary<string, C3EnumRemap> remaps = C3EnumTable.Remaps(C3EnumTable.Read(manifest), C3SnapshotLayouts.Enums);
            C3ColumnReader columns = new(manifest);
            C3RowTables.Expect(columns, tables, "");
            columns.ExpectStrings(stringCount, stringBytes);
            await columns.LoadAsync(archive, Prefix);
            string[] strings = columns.Strings(stringBytes);
            C3RowTables.Load(columns, tables, "", remaps);
            C3SnapshotReader reader = new("", tables, strings, null, null);
            HeaderRow header = One<HeaderRow>(reader, "header");
            long scaled = Scaled(Bounded(header.Width, 1, MaximumCells), Bounded(header.Height, 1, MaximumCells));
            foreach (C3SnapshotTable table in tables)
            {
                if (Array.IndexOf(ScaledTables, table.Name) >= 0)
                    C3SnapshotTables.Bounded(table.Count, 0, scaled, $"{table.Name} rows");
            }

            return reader;
        }

        internal static int Scaled(long width, long height) => (int)(MaximumCount + width * height * MaximumPerCell);

        // The table's one row: a file without it is torn.
        private static T One<T>(C3SnapshotReader tables, string name) where T : unmanaged => tables.Rows<T>(name, 1)[0];

        // Off the main thread throughout. Every failure of a file is an
        // InvalidDataException.
        public static Task<C3MatchWorld> DecodeAsync(C3MatchContainerReader archive) => Task.Run(async () =>
        {
            try
            {
                return await Decode(archive);
            }
            catch (Exception exception) when (exception is not (InvalidDataException or OperationCanceledException))
            {
                throw new InvalidDataException($"The world in the file is corrupt: {exception.Message}", exception);
            }
        });

        // The world's terrain alone: what a replay's bootstrap leaves out
        // (C3ReplicaBootstrap.WithTerrain).
        public static WorldTerrainBlueprint DecodeTerrain(C3MatchContainerReader archive)
        {
            try
            {
                return archive.Terrain(null) ?? throw new InvalidDataException("The file has no terrain.");
            }
            catch (Exception exception) when (exception is not InvalidDataException)
            {
                throw new InvalidDataException($"The world in the file is corrupt: {exception.Message}", exception);
            }
        }

        private static async Task<C3MatchWorld> Decode(C3MatchContainerReader archive)
        {
            archive.ValidateDecodeBudget(archive.Names.Where(name => name.StartsWith(Prefix, StringComparison.Ordinal)));
            if (!archive.Contains(ManifestEntry)) throw new InvalidDataException("The file has no world.");
            using BinaryReader manifest = new(new MemoryStream(archive.Read(ManifestEntry), writable: false));
            C3SnapshotReader tables = await ReadTables(archive, manifest);
            HeaderRow header = One<HeaderRow>(tables, "header");
            WorldTerrainBlueprint terrain = DecodeTerrain(archive);
            if (terrain.Width != header.Width || terrain.Height != header.Height)
                throw new InvalidDataException("The world's terrain is not the size its header says.");

            NamedIdCatalog catalog = new(
                Array.ConvertAll(tables.Rows<NameRow>("definitions"), row => new DefinitionKey(tables.Text(row.Value))),
                Array.ConvertAll(tables.Rows<NameRow>("contents"), row => new ContentKey(tables.Text(row.Value))));
            WorldParticipant[] participants = Array.ConvertAll(tables.Rows<PlayerRow>("players"), row =>
                new WorldParticipant(new PlayerSlotId(row.Slot), tables.Text(row.Name), tables.Text(row.Country), row.Team,
                    row.Color, row.Friends));
            WorldEnvironmentBlueprint environment = new(new DateTime(header.Start, DateTimeKind.Unspecified),
                header.ClockEnabled, header.ClockRate, Orbit(header.Sun), Orbit(header.Moon),
                header.HasHour ? header.Hour : null);
            SimulationTimingPolicy timing = new(header.TicksPerSecond, header.SnapshotsPerSecond);
            CanonicalWorldBlueprint blueprint = new(timing, terrain, environment, participants);
            CanonicalWorldGenesis genesis = ReadGenesis(tables, catalog, new WorldEntityId(header.NextEntityId));
            C3MapObjectRecord[] objects = ReadRecords(tables);
            SceneRow scene = One<SceneRow>(tables, "scene");
            C3MapCameraBlock cameras = new(
                new C3MapMainCamera(scene.Target, scene.Position, scene.Up, scene.FocalLength, scene.DepthOfView));
            var views = new C3MapViews();
            foreach (ViewRow row in tables.Rows<ViewRow>("views"))
            {
                if (!row.Camera.Valid) throw new InvalidDataException("The world's start view is invalid.");
                switch (row.Kind)
                {
                    case EditView: views.Edit = row.Camera; break;
                    case SpectatorView: views.Spectator = row.Camera; break;
                    case SideView: views.Sides[row.Slot] = row.Camera; break;
                    default: throw new InvalidDataException($"The world has a start view of kind {row.Kind}.");
                }
            }
            C3MatchWorldScene worldScene = new(ReadEnvironment(tables), objects, scene.HasCameras ? cameras : null,
                new C3MapRenderSelection(scene.ColorTableIndex, scene.PostEffectIndex),
                scene.Season, scene.DecalSeason,
                views);
            StartRow start = One<StartRow>(tables, "start");
            C3StartingGrant[] grants = Array.ConvertAll(tables.Rows<GrantRow>("grants"),
                row => new C3StartingGrant(new PlayerSlotId(row.Player), (C3ResourceKind)row.Kind, row.Amount));
            C3StartingResearch[] research = Array.ConvertAll(tables.Rows<ResearchRow>("research"),
                row => new C3StartingResearch(new PlayerSlotId(row.Player),
                    new C3Gameplay.C3ResearchId(tables.Text(row.Nation), tables.Text(row.Research))));
            TerritoryRow[] territory = tables.Rows<TerritoryRow>("territory");
            C3TerritoryStart[] starts = territory.Where(row => row.Owner != 0).Select(row =>
                new C3TerritoryStart(new PlayerSlotId(row.Owner), row.Position, (C3StartingSetMode)row.StartingSet, row.Point - 1)).ToArray();
            float2[] points = territory.Where(row => row.Owner == 0).Select(row => row.Position).ToArray();
            C3StartingLedger[] ledgers = Array.ConvertAll(tables.Rows<LedgerRow>("ledgers"),
                row => new C3StartingLedger(new PlayerSlotId(row.Player), row.Food, row.Wood, row.Stone, row.Gold,
                    row.Iron, row.Coal));
            Validate(participants, genesis, objects, grants, research, starts, ledgers, views.Sides.Keys);
            // The name is the file's metadata's: a map's own, a match's map's.
            C3MatchMeta meta = archive.Meta;
            return new C3MatchWorld(meta.kind == C3MapFiles.Kind ? meta.name : meta.map.name, catalog, blueprint, genesis,
                C3MatchRules.FromText(tables.Text(start.Rules)), grants,
                new C3CombatTerritory(start.TerritoryWidth, start.TerritoryHeight, starts,
                    C3TerritoryLand.Of(blueprint.Terrain), points), ledgers, start.Elimination,
                worldScene, research, ReadMission(tables));
        }

        // What constructors do not check: every player a slot names is one
        // of the world's, and each object record pairs with a genesis entity.
        private static void Validate(IReadOnlyList<WorldParticipant> participants, CanonicalWorldGenesis genesis,
            IReadOnlyList<C3MapObjectRecord> objects, IEnumerable<C3StartingGrant> grants, IEnumerable<C3StartingResearch> research,
            IEnumerable<C3TerritoryStart> starts, IEnumerable<C3StartingLedger> ledgers, IEnumerable<uint> views)
        {
            HashSet<uint> slots = new();
            foreach (WorldParticipant participant in participants) slots.Add(participant.SlotId.Value);
            void Require(uint slot, string what)
            {
                if (!slots.Contains(slot))
                {
                    throw new InvalidDataException($"The world's {what} names player slot {slot}, which it does not have.");
                }
            }

            foreach (GenesisEntityDeclaration entity in genesis.Entities)
            {
                if (entity is OwnedGenesisEntityDeclaration owned) Require(owned.Owner.Value, $"entity {entity.EntityId.Value}");
            }

            foreach (C3StartingGrant grant in grants)
            {
                Require(grant.Player.Value, "grant");
                if (!Enum.IsDefined(typeof(C3ResourceKind), grant.Kind))
                {
                    throw new InvalidDataException($"The world grants resource kind {(int)grant.Kind}.");
                }
            }

            foreach (C3TerritoryStart start in starts) Require(start.Owner.Value, "territory");
            foreach (C3StartingLedger ledger in ledgers) Require(ledger.Player.Value, "starting ledger");
            foreach (C3StartingResearch granted in research) Require(granted.Player.Value, "starting research");
            foreach (uint side in views) Require(side, "start view");
            int persistent = 0;
            foreach (C3MapObjectRecord record in objects)
            {
                if (record.TryGetKind(out C3MapObjectKind kind) && C3CanonicalWorldImport.IsPersistentMapObject(record, kind))
                {
                    persistent++;
                }
            }

            if (persistent != genesis.Entities.Count)
            {
                throw new InvalidDataException(
                    $"The world has {persistent} persistent object records for {genesis.Entities.Count} entities.");
            }
        }

        private static void WriteGenesis(C3SnapshotWriter tables, CanonicalWorldGenesis genesis)
        {
            IReadOnlyList<GenesisEntityDeclaration> entities = genesis.Entities;
            Dictionary<LocomotionRow, int> locomotion = new();
            Dictionary<CollisionRow, int> collision = new();
            Dictionary<string, int> obstacleKeys = new(StringComparer.Ordinal);
            List<ObstacleRow> obstacles = new();
            List<ObstacleCellRow> cells = new();
            int Index<T>(Dictionary<T, int> palette, T row) where T : struct
            {
                if (!palette.TryGetValue(row, out int index)) palette.Add(row, index = palette.Count);
                return index;
            }

            ObjectRow[] rows = new ObjectRow[entities.Count];
            for (int index = 0; index < rows.Length; index++)
            {
                GenesisEntityDeclaration entity = entities[index];
                ObjectRow row = new()
                {
                    Id = entity.EntityId.Value, Kind = (byte)entity.Kind, Content = entity.ContentId.Value,
                    Position = entity.Pose.Position, Rotation = entity.Pose.Rotation, Locomotion = -1, Collision = -1,
                    Obstacle = -1, Surface = byte.MaxValue
                };
                if (entity is OwnedGenesisEntityDeclaration owned)
                {
                    row.Owner = owned.Owner.Value;
                    row.Definition = owned.DefinitionId.Value;
                    row.Flags = owned.Selectable ? (byte)1 : (byte)0;
                    row.HitPoints = owned.HitPoints;
                    row.HostLevel = owned.HostLevel;
                }

                switch (entity)
                {
                    case UnitGenesisEntity unit:
                        row.Declaration = (byte)Declaration.Unit;
                        row.Traversal = (byte)unit.Traversal;
                        if (unit.Locomotion is { } moves) row.Locomotion = Index(locomotion, Locomotion(moves));
                        if (unit.Collision is { } body) row.Collision = Index(collision, Collision(body));
                        WorldSquadMembership squad = unit.Squad;
                        if (squad.SearchVictim) row.Flags |= 4;
                        if (unit.HoldGround) row.Flags |= 16;
                        row.SquadId = squad.SquadId;
                        row.FormationId = squad.FormationId;
                        row.SlotIndex = squad.SlotIndex;
                        row.SquadWidth = squad.Width;
                        row.SquadHeight = squad.Height;
                        row.RosterIndex = squad.RosterIndex;
                        row.Damage = squad.Bonuses.Damage;
                        row.Shield = squad.Bonuses.Shield;
                        row.HoldDamage = squad.Bonuses.HoldDamage;
                        row.HoldShield = squad.Bonuses.HoldShield;
                        row.Facing = squad.Facing;
                        row.Host = unit.Host.Value;
                        break;
                    case BuildingGenesisEntity building:
                        row.Declaration = (byte)Declaration.Building;
                        if (building.GateOpen) row.Flags |= 8;
                        row.Progress = building.BuildProgress;
                        if (building.NavigationObstacle is { } obstacle)
                        {
                            string key = obstacle.Priority + "," + BitConverter.SingleToInt32Bits(obstacle.CellSize) + "," +
                                string.Join(",", obstacle.CellOffsets.Select(offset => offset.x + ":" + offset.y));
                            if (!obstacleKeys.TryGetValue(key, out int at))
                            {
                                obstacleKeys.Add(key, at = obstacles.Count);
                                obstacles.Add(new ObstacleRow
                                {
                                    Priority = obstacle.Priority, CellSize = obstacle.CellSize, FirstCell = cells.Count,
                                    Cells = obstacle.CellOffsets.Count
                                });
                                foreach (int2 offset in obstacle.CellOffsets) cells.Add(new ObstacleCellRow { Offset = offset });
                            }

                            row.Obstacle = at;
                        }

                        break;
                    case SceneryGenesisEntity scenery:
                        row.Declaration = (byte)Declaration.Scenery;
                        if (scenery.IsResource) row.Flags |= 2;
                        if (scenery.SurfaceResourceKind is { } kind) row.Surface = (byte)kind;
                        row.Stump = scenery.StumpVariant;
                        break;
                    default:
                        throw new ArgumentException($"{entity.GetType().Name} has no world file form.");
                }

                rows[index] = row;
            }

            tables.Rows("objects", rows, nameof(ObjectRow.Id));
            tables.Rows("locomotion", locomotion.OrderBy(pair => pair.Value).Select(pair => pair.Key).ToArray());
            tables.Rows("collision", collision.OrderBy(pair => pair.Value).Select(pair => pair.Key).ToArray());
            tables.Rows("obstacles", obstacles.ToArray());
            tables.Rows("obstacle-cells", cells.ToArray());
        }

        private static CanonicalWorldGenesis ReadGenesis(C3SnapshotReader tables, NamedIdCatalog catalog, WorldEntityId next)
        {
            WorldUnitLocomotion[] locomotion = Array.ConvertAll(tables.Rows<LocomotionRow>("locomotion"), row =>
                new WorldUnitLocomotion(row.MoveDistancePerStep, row.MoveStepIntervalMilliseconds, row.TurnRadiansPerStep,
                    row.TurnStepIntervalMilliseconds, row.ArrivalDistance, row.DirectionSnapCosineThreshold));
            WorldUnitCollision[] collision = Array.ConvertAll(tables.Rows<CollisionRow>("collision"), row =>
                new WorldUnitCollision(row.Movable, row.Mass, row.BroadphaseRadius, row.Radius, row.MaximumSeparationStep,
                    row.SeparationEpsilon, row.MaximumAvoidDistanceFactor, row.AvoidRotationStepRadians,
                    row.StuckDirectionCosineThreshold, row.RetryDirectionCosineThreshold, row.StuckMovementEpsilon,
                    row.ExternalPointDistanceEpsilon, row.AvoidPointCosineThreshold, row.MaximumCollideCounter));
            ObstacleCellRow[] cells = tables.Rows<ObstacleCellRow>("obstacle-cells");
            WorldNavigationObstacle[] obstacles = Array.ConvertAll(tables.Rows<ObstacleRow>("obstacles"), row =>
            {
                if (row.FirstCell < 0 || row.Cells < 0 || (long)row.FirstCell + row.Cells > cells.Length)
                {
                    throw new InvalidDataException("The world's obstacle names cells it does not have.");
                }

                int2[] offsets = new int2[row.Cells];
                for (int cell = 0; cell < offsets.Length; cell++) offsets[cell] = cells[row.FirstCell + cell].Offset;
                return new WorldNavigationObstacle(row.Priority, row.CellSize, offsets);
            });
            ObjectRow[] rows = tables.Rows<ObjectRow>("objects");
            GenesisEntityDeclaration[] entities = new GenesisEntityDeclaration[rows.Length];
            for (int index = 0; index < rows.Length; index++)
            {
                ObjectRow row = rows[index];
                WorldEntityId id = new(row.Id);
                if (row.Content == 0 || row.Content > catalog.ContentCount)
                {
                    throw new InvalidDataException($"The world's entity {row.Id} names unknown content.");
                }

                ContentId content = new(row.Content);
                WorldPose pose = new(row.Position, row.Rotation);
                bool selectable = (row.Flags & 1) != 0;
                switch ((Declaration)row.Declaration)
                {
                    case Declaration.Unit:
                        WorldSquadMembership squad = row.SquadId == 0
                            ? default
                            : new WorldSquadMembership(row.SquadId, row.FormationId, row.SlotIndex, row.Facing,
                                (row.Flags & 4) != 0, row.SquadWidth, row.SquadHeight, row.RosterIndex,
                                new WorldSquadBonuses(row.Damage, row.Shield, row.HoldDamage, row.HoldShield));
                        entities[index] = new UnitGenesisEntity(id, content, pose, new PlayerSlotId(row.Owner),
                            Definition(catalog, row.Definition), selectable, (WorldUnitTraversal)row.Traversal,
                            Pick(locomotion, row.Locomotion), Pick(collision, row.Collision), squad, row.HitPoints,
                            (row.Flags & 16) != 0, row.HostLevel,
                            row.Host == 0 ? default : new WorldEntityId(row.Host));
                        break;
                    case Declaration.Building:
                        entities[index] = new BuildingGenesisEntity(id, content, pose, new PlayerSlotId(row.Owner),
                            Definition(catalog, row.Definition), selectable, Pick(obstacles, row.Obstacle),
                            (row.Flags & 8) != 0, row.HitPoints, row.Progress, row.HostLevel);
                        break;
                    case Declaration.Scenery:
                        entities[index] = new SceneryGenesisEntity(id, content, (WorldObjectKind)row.Kind, pose,
                            (row.Flags & 2) != 0, row.Surface == byte.MaxValue ? null : (C3ResourceKind)row.Surface,
                            row.Stump);
                        break;
                    default:
                        throw new InvalidDataException($"The world declares entity kind {row.Declaration}.");
                }
            }

            return new CanonicalWorldGenesis(next, catalog, entities);
        }

        private static void WriteRecords(C3SnapshotWriter tables, IReadOnlyList<C3MapObjectRecord> records)
        {
            List<EulerRow> eulers = new();
            List<DecalRow> decals = new();
            RecordRow[] rows = new RecordRow[records.Count];
            for (int index = 0; index < rows.Length; index++)
            {
                C3MapObjectRecord record = records[index];
                string?[] names =
                {
                    record.BaseName, record.RaceName, record.PlayerName, record.CustomName, record.MeshNameOverride,
                    record.MaterialNameOverride, record.CountrySid
                };
                byte absent = 0;
                for (int name = 0; name < names.Length; name++)
                {
                    if (names[name] == null) absent |= (byte)(1 << name);
                }

                C3SnapshotText Name(int name) => tables.Text(names[name] ?? string.Empty);
                rows[index] = new RecordRow
                {
                    SerializedIndex = record.SerializedIndex, ImportedUid = record.ImportedUid, Position = record.Position,
                    Scale = record.Scale, Orientation = record.Orientation, BaseName = Name(0), RaceName = Name(1),
                    PlayerName = Name(2), CustomName = Name(3), MeshNameOverride = Name(4), MaterialNameOverride = Name(5),
                    CountrySid = Name(6), Absent = absent,
                    Flags = (byte)((record.HasSerializedTransform ? 1 : 0) | (record.IsPlayable ? 2 : 0) |
                        (record.EulerTransform.HasValue ? 4 : 0) | (record.Decal.HasValue ? 8 : 0))
                };
                if (record.EulerTransform is { } euler)
                    eulers.Add(new EulerRow { Pitch = euler.Pitch, Roll = euler.Roll, Turn = euler.Turn });
                if (record.Decal is { } decal)
                {
                    decals.Add(new DecalRow
                    {
                        Name = tables.Text(decal.Name), Width = decal.Width, Height = decal.Height, Position = decal.Position,
                        TextureOffset = decal.TextureOffset, ScaleFactor = decal.ScaleFactor,
                        TextureScale = decal.TextureScale, TextureRollAngle = decal.TextureRollAngle,
                        Epsilon = decal.Epsilon,
                        Flags = (byte)((decal.TextureRotateEnabled ? 1 : 0) | (decal.TextureScaleEnabled ? 2 : 0) |
                            (decal.TextureOffsetEnabled ? 4 : 0) | (decal.TextureOffsetByRotate ? 8 : 0) |
                            (decal.TextureFlipVertical ? 16 : 0))
                    });
                }
            }

            tables.Rows("records", rows);
            tables.Rows("eulers", eulers.ToArray());
            tables.Rows("decals", decals.ToArray());
        }

        private static C3MapObjectRecord[] ReadRecords(C3SnapshotReader tables)
        {
            RecordRow[] rows = tables.Rows<RecordRow>("records");
            EulerRow[] eulers = tables.Rows<EulerRow>("eulers");
            DecalRow[] decals = tables.Rows<DecalRow>("decals");
            C3MapObjectRecord[] records = new C3MapObjectRecord[rows.Length];
            int euler = 0;
            int decal = 0;
            for (int index = 0; index < rows.Length; index++)
            {
                RecordRow row = rows[index];
                string? Name(int name, C3SnapshotText text) => (row.Absent & (1 << name)) != 0 ? null : tables.Text(text);
                C3MapObjectEulerTransform? eulerTransform = null;
                if ((row.Flags & 4) != 0)
                {
                    if (euler >= eulers.Length) throw new InvalidDataException("The world has too few euler angles.");
                    eulerTransform = new C3MapObjectEulerTransform(eulers[euler].Pitch, eulers[euler].Roll, eulers[euler].Turn);
                    euler++;
                }

                C3MapDecalRecord? decalRecord = null;
                if ((row.Flags & 8) != 0)
                {
                    if (decal >= decals.Length) throw new InvalidDataException("The world has too few decals.");
                    DecalRow d = decals[decal++];
                    decalRecord = new C3MapDecalRecord(tables.Text(d.Name), d.Width, d.Height, d.Position, d.TextureOffset,
                        d.ScaleFactor, d.TextureScale, d.TextureRollAngle, d.Epsilon, (d.Flags & 1) != 0, (d.Flags & 2) != 0,
                        (d.Flags & 4) != 0, (d.Flags & 8) != 0, (d.Flags & 16) != 0);
                }

                records[index] = C3MapObjectRecord.Create(row.SerializedIndex, row.Position, row.Scale, row.Orientation,
                    (row.Flags & 1) != 0, Name(3, row.CustomName), Name(0, row.BaseName) ?? string.Empty,
                    Name(1, row.RaceName) ?? string.Empty, Name(2, row.PlayerName) ?? string.Empty, (row.Flags & 2) != 0,
                    decalRecord, eulerTransform, Name(4, row.MeshNameOverride), Name(5, row.MaterialNameOverride),
                    row.ImportedUid, Name(6, row.CountrySid));
            }

            if (euler != eulers.Length || decal != decals.Length)
            {
                throw new InvalidDataException("The world's records do not use all their angles and decals.");
            }

            return records;
        }

        private static void WriteEnvironment(C3SnapshotWriter tables, C3MapEnvironment environment)
        {
            C3MapDateTime date = environment.DateTime;
            C3MapSkydome sky = environment.Skydome;
            C3MapStars stars = sky.Stars;
            C3MapClouds clouds = environment.Clouds;
            C3MapLensFlare flare = environment.LensFlare;
            C3MapMoonLensFlare moon = environment.MoonLensFlare;
            int main = -1;
            for (int index = 0; index < environment.Lights.Count; index++)
            {
                if (ReferenceEquals(environment.Lights[index], environment.MainLight)) main = index;
            }

            if (environment.MainLight != null && main < 0)
            {
                throw new ArgumentException("The environment's main light is not one of its lights.");
            }

            tables.Row("environment", new EnvironmentRow
            {
                Visible = environment.Core.Visible, Active = environment.Core.Active,
                Sun = Orbit(environment.Core.Sun), Moon = Orbit(environment.Core.Moon),
                Year = date.Year, Month = date.Month, Day = date.Day, Hour = date.Hour, Minute = date.Minute,
                Second = date.Second, DateSpeedFactor = date.SpeedFactor, DateNormalSpeedFactor = date.NormalSpeedFactor,
                DateEnabled = date.Enabled, SkyVisible = sky.Visible, SkyActive = sky.Active, UpperBand = Band(sky.UpperBand),
                LowerBand = Band(sky.LowerBand), StarsVisible = stars.Visible, StarsActive = stars.Active,
                StarsTwinkle = stars.Twinkle, StarsRadius = stars.Radius, StarsMaximumCount = stars.MaximumCount,
                StarsStartHour = stars.StartHour, StarsEndHour = stars.EndHour, SkyMaterial = tables.Text(sky.MaterialName),
                AirActive = environment.Air.Active, Weather = environment.Air.Weather, Wind = environment.Air.Wind,
                Precipitation = environment.Air.Precipitation,
                CloudsVisible = clouds.Visible, CloudsActive = clouds.Active, CloudsHorizon = clouds.Horizon,
                CloudsHeight = clouds.Height, CloudsSpeedFactor = clouds.SpeedFactor, FlareAutoDepthTest = flare.AutoDepthTest,
                FlareIsNotOccluded = flare.FlareIsNotOccluded, FlareProceduralVisible = flare.ProceduralVisible,
                FlareTexturedSize = flare.TexturedSize, FlareTexturedSeed = flare.TexturedSeed,
                FlareTexturedSecondaryCount = flare.TexturedSecondaryCount,
                FlareTexturedAutoDepthTest = flare.TexturedAutoDepthTest, FlareTexturedVisible = flare.TexturedVisible,
                GlowScale = flare.GlowScale, GlowSecondaryScale = flare.GlowSecondaryScale, RaysScale = flare.RaysScale,
                RingScale = flare.RingScale, RingMultiplier = flare.RingMultiplier, SecondariesScale = flare.SecondariesScale,
                FlareTextured = flare.Textured, FlareInterpolationTime = flare.InterpolationTime,
                MoonTexturedSize = moon.TexturedSize, MoonTexturedSeed = moon.TexturedSeed,
                MoonTexturedSecondaryCount = moon.TexturedSecondaryCount, MoonTexturedAutoDepthTest = moon.TexturedAutoDepthTest,
                MoonTexturedVisible = moon.TexturedVisible, MainLight = main,
                LensFlareConfiguration = tables.Text(environment.LensFlareConfiguration),
                SpawnProceduralCloudsAtStartup = environment.SpawnProceduralCloudsAtStartup
            });
            tables.Rows("stars", stars.Stars.Select(star => new StarRow
            {
                Color = star.Color, Phi = star.Phi, Theta = star.Theta, Magnitude = star.Magnitude
            }).ToArray());
            tables.Rows("clouds", clouds.Clouds.Select(cloud => new CloudRow
            {
                Visible = cloud.Visible, Active = cloud.Active, HeightDispersion = cloud.HeightDispersion,
                BillboardFactor = cloud.BillboardFactor, AlphaLerpDistance = cloud.AlphaLerpDistance,
                SpeedFactor = cloud.SpeedFactor, Height = cloud.Height, Width = cloud.Width, PitchAngle = cloud.PitchAngle,
                Coordinates = cloud.Coordinates, Material = tables.Text(cloud.MaterialName)
            }).ToArray());
            tables.Rows("flare-secondaries", flare.Secondaries.Select(secondary => new FlareSecondaryRow
            {
                Scale = secondary.Scale, Multiplier = secondary.Multiplier
            }).ToArray());
            tables.Rows("lights", environment.Lights.Select(light => new LightRow
            {
                Ambient = light.Ambient, ConstantAttenuation = light.ConstantAttenuation, Diffuse = light.Diffuse,
                LinearAttenuation = light.LinearAttenuation, QuadraticAttenuation = light.QuadraticAttenuation,
                LightStyle = light.LightStyle, Shining = light.Shining, Specular = light.Specular,
                SpotCutoff = light.SpotCutoff, Position = light.Position, SpotDirection = light.SpotDirection,
                SpotExponent = light.SpotExponent, Name = tables.Text(light.Name)
            }).ToArray());
        }

        private static C3MapEnvironment ReadEnvironment(C3SnapshotReader tables)
        {
            EnvironmentRow row = One<EnvironmentRow>(tables, "environment");
            C3MapStar[] stars = Array.ConvertAll(tables.Rows<StarRow>("stars"),
                star => new C3MapStar(star.Color, star.Phi, star.Theta, star.Magnitude));
            C3MapCloud[] clouds = Array.ConvertAll(tables.Rows<CloudRow>("clouds"), cloud => new C3MapCloud(cloud.Visible,
                cloud.Active, cloud.HeightDispersion, cloud.BillboardFactor, cloud.AlphaLerpDistance, cloud.SpeedFactor,
                cloud.Height, cloud.Width, cloud.PitchAngle, cloud.Coordinates, tables.Text(cloud.Material)));
            C3MapLensFlareSecondary[] secondaries = Array.ConvertAll(tables.Rows<FlareSecondaryRow>("flare-secondaries"),
                secondary => new C3MapLensFlareSecondary(secondary.Scale, secondary.Multiplier));
            C3EnvironmentLight[] lights = Array.ConvertAll(tables.Rows<LightRow>("lights"), light =>
                new C3EnvironmentLight(light.Ambient, light.ConstantAttenuation, light.Diffuse, light.LinearAttenuation,
                    light.QuadraticAttenuation, light.LightStyle, light.Shining, light.Specular, light.SpotCutoff,
                    light.Position, light.SpotDirection, light.SpotExponent, tables.Text(light.Name)));
            int main = Bounded(row.MainLight, -1, lights.Length - 1);
            C3MapSkydome sky = new(row.SkyVisible, row.SkyActive, Band(row.UpperBand), Band(row.LowerBand),
                new C3MapStars(row.StarsVisible, row.StarsActive, row.StarsTwinkle, row.StarsRadius, row.StarsMaximumCount,
                    row.StarsStartHour, row.StarsEndHour, stars), tables.Text(row.SkyMaterial));
            C3MapLensFlare flare = new(row.FlareAutoDepthTest, row.FlareIsNotOccluded, row.FlareProceduralVisible,
                row.FlareTexturedSize, row.FlareTexturedSeed, row.FlareTexturedSecondaryCount, row.FlareTexturedAutoDepthTest,
                row.FlareTexturedVisible, row.GlowScale, row.GlowSecondaryScale, row.RaysScale, row.RingScale,
                row.RingMultiplier, row.SecondariesScale, secondaries, row.FlareTextured, row.FlareInterpolationTime);
            return new C3MapEnvironment(new C3MapEnvironmentCore(row.Visible, row.Active, MapOrbit(row.Sun), MapOrbit(row.Moon)),
                new C3MapDateTime(row.Year, row.Month, row.Day, row.Hour, row.Minute, row.Second, row.DateSpeedFactor,
                    row.DateNormalSpeedFactor, row.DateEnabled), sky,
                new C3MapAir(row.AirActive, row.Weather, row.Wind, row.Precipitation),
                new C3MapClouds(row.CloudsVisible, row.CloudsActive, row.CloudsHorizon, row.CloudsHeight,
                    row.CloudsSpeedFactor, clouds), flare,
                new C3MapMoonLensFlare(row.MoonTexturedSize, row.MoonTexturedSeed, row.MoonTexturedSecondaryCount,
                    row.MoonTexturedAutoDepthTest, row.MoonTexturedVisible), lights, main < 0 ? null : lights[main],
                tables.Text(row.LensFlareConfiguration), row.SpawnProceduralCloudsAtStartup);
        }

        private static BlueprintOrbitRow Orbit(CelestialOrbitBlueprint orbit) => new()
        {
            SunriseHour = orbit.SunriseHour, DawnHour = orbit.DawnHour, Radius = orbit.Radius, ZOffset = orbit.ZOffset,
            Angle = orbit.Angle
        };

        private static CelestialOrbitBlueprint Orbit(BlueprintOrbitRow orbit) =>
            new(orbit.SunriseHour, orbit.DawnHour, orbit.Radius, orbit.ZOffset, orbit.Angle);

        private static MapOrbitRow Orbit(C3MapCelestialOrbit orbit) => new()
        {
            SunriseHour = orbit.SunriseHour, DawnHour = orbit.DawnHour, Radius = orbit.Radius, ZOffset = orbit.ZOffset,
            Angle = orbit.Angle
        };

        private static C3MapCelestialOrbit MapOrbit(MapOrbitRow orbit) =>
            new(orbit.SunriseHour, orbit.DawnHour, orbit.Radius, orbit.ZOffset, orbit.Angle);

        private static BandRow Band(C3MapSkydomeBand band) => new()
        {
            StartAngle = band.StartAngle, StopAngle = band.StopAngle, ColorRgb = band.ColorRgb, Slices = band.Slices,
            Stacks = band.Stacks
        };

        private static C3MapSkydomeBand Band(BandRow band) =>
            new(band.StartAngle, band.StopAngle, band.ColorRgb, band.Slices, band.Stacks);

        private static LocomotionRow Locomotion(WorldUnitLocomotion value) => new()
        {
            MoveDistancePerStep = value.MoveDistancePerStep, MoveStepIntervalMilliseconds = value.MoveStepIntervalMilliseconds,
            TurnRadiansPerStep = value.TurnRadiansPerStep, TurnStepIntervalMilliseconds = value.TurnStepIntervalMilliseconds,
            ArrivalDistance = value.ArrivalDistance, DirectionSnapCosineThreshold = value.DirectionSnapCosineThreshold
        };

        private static CollisionRow Collision(WorldUnitCollision value) => new()
        {
            Movable = value.Movable, Mass = value.Mass, BroadphaseRadius = value.BroadphaseRadius, Radius = value.Radius,
            MaximumSeparationStep = value.MaximumSeparationStep, SeparationEpsilon = value.SeparationEpsilon,
            MaximumAvoidDistanceFactor = value.MaximumAvoidDistanceFactor,
            AvoidRotationStepRadians = value.AvoidRotationStepRadians,
            StuckDirectionCosineThreshold = value.StuckDirectionCosineThreshold,
            RetryDirectionCosineThreshold = value.RetryDirectionCosineThreshold,
            StuckMovementEpsilon = value.StuckMovementEpsilon,
            ExternalPointDistanceEpsilon = value.ExternalPointDistanceEpsilon,
            AvoidPointCosineThreshold = value.AvoidPointCosineThreshold, MaximumCollideCounter = value.MaximumCollideCounter
        };

        private static T? Pick<T>(T[] palette, int index) where T : class =>
            index == -1 ? null
            : index >= 0 && index < palette.Length ? palette[index]
            : throw new InvalidDataException($"The world names palette entry {index} of {palette.Length}.");

        private static DefinitionId Definition(NamedIdCatalog catalog, uint value) =>
            value != 0 && value <= catalog.DefinitionCount
                ? new DefinitionId(value)
                : throw new InvalidDataException($"The world names definition {value} of {catalog.DefinitionCount}.");

        private static int Bounded(int value, int minimum, int maximum) =>
            C3SnapshotTables.Bounded(value, minimum, maximum, "values");

        [C3SnapshotRow("world-header")]
        private struct HeaderRow
        {
            public ushort TicksPerSecond;
            public ushort SnapshotsPerSecond;
            public long Start;
            public bool ClockEnabled;
            public float ClockRate;
            public BlueprintOrbitRow Sun;
            public BlueprintOrbitRow Moon;
            public int Width;
            public int Height;
            public int NavigationWidth;
            public int NavigationHeight;
            public float NavigationCellSize;
            public byte NavigationRowDirection;
            public ulong NextEntityId;
            public bool HasHour;
            public float Hour;
        }

        private struct BlueprintOrbitRow
        {
            public byte SunriseHour;
            public byte DawnHour;
            public float Radius;
            public float ZOffset;
            public float Angle;
        }

        [C3SnapshotRow("world-name")]
        private struct NameRow
        {
            public C3SnapshotText Value;
        }

        [C3SnapshotRow("world-player")]
        private struct PlayerRow
        {
            public uint Slot;
            public C3SnapshotText Name;
            public C3SnapshotText Country;
            public byte Team;
            public byte Color;
            public ulong Friends;
        }

        [C3SnapshotRow("world-object")]
        private struct ObjectRow
        {
            public ulong Id;
            public byte Declaration;
            public byte Kind;
            public uint Content;
            public float3 Position;
            public quaternion Rotation;
            public uint Owner;
            public uint Definition;
            // 1 selectable, 2 a resource, 4 a squad that searches victims, 8 an open gate,
            // 16 a unit holding its ground.
            public byte Flags;
            // A surface resource kind, or byte.MaxValue for none.
            public byte Surface;
            public byte Stump;
            public byte Traversal;
            // Palette rows, or -1 for none.
            public int Locomotion;
            public int Collision;
            public int Obstacle;
            public ulong SquadId;
            public int FormationId;
            public int SlotIndex;
            public int SquadWidth;
            public int SquadHeight;
            public int RosterIndex;
            public int Damage;
            public int Shield;
            public int HoldDamage;
            public int HoldShield;
            public float2 Facing;
            // The hit points it starts with, 0 for whole.
            public int HitPoints;
            // A building's construction progress, 1 when built.
            public float Progress;
            // The levels of its own upgrades.
            public int HostLevel;
            // The ferry or mine a unit starts inside, 0 for none.
            public ulong Host;
        }

        [C3SnapshotRow("world-locomotion")]
        private struct LocomotionRow
        {
            public float MoveDistancePerStep;
            public int MoveStepIntervalMilliseconds;
            public float TurnRadiansPerStep;
            public int TurnStepIntervalMilliseconds;
            public float ArrivalDistance;
            public float DirectionSnapCosineThreshold;
        }

        [C3SnapshotRow("world-collision")]
        private struct CollisionRow
        {
            public bool Movable;
            public float Mass;
            public float BroadphaseRadius;
            public float Radius;
            public float MaximumSeparationStep;
            public float SeparationEpsilon;
            public float MaximumAvoidDistanceFactor;
            public float AvoidRotationStepRadians;
            public float StuckDirectionCosineThreshold;
            public float RetryDirectionCosineThreshold;
            public float StuckMovementEpsilon;
            public float ExternalPointDistanceEpsilon;
            public float AvoidPointCosineThreshold;
            public int MaximumCollideCounter;
        }

        // Its run of obstacle-cell rows.
        [C3SnapshotRow("world-obstacle")]
        private struct ObstacleRow
        {
            public int Priority;
            public float CellSize;
            public int FirstCell;
            public int Cells;
        }

        [C3SnapshotRow("world-obstacle-cell")]
        private struct ObstacleCellRow
        {
            public int2 Offset;
        }

        // A name the record leaves out has its bit in Absent, by field order:
        // base, race, player, custom, mesh, material, country.
        [C3SnapshotRow("world-record")]
        private struct RecordRow
        {
            public int SerializedIndex;
            public int ImportedUid;
            public Vector3 Position;
            public Vector3 Scale;
            public Vector2 Orientation;
            public C3SnapshotText BaseName;
            public C3SnapshotText RaceName;
            public C3SnapshotText PlayerName;
            public C3SnapshotText CustomName;
            public C3SnapshotText MeshNameOverride;
            public C3SnapshotText MaterialNameOverride;
            public C3SnapshotText CountrySid;
            public byte Absent;
            // 1 a serialized transform, 2 playable, 4 an euler row, 8 a decal row.
            public byte Flags;
        }

        [C3SnapshotRow("world-euler")]
        private struct EulerRow
        {
            public float Pitch;
            public float Roll;
            public float Turn;
        }

        [C3SnapshotRow("world-decal")]
        private struct DecalRow
        {
            public C3SnapshotText Name;
            public float Width;
            public float Height;
            public Vector2 Position;
            public Vector2 TextureOffset;
            public Vector2 ScaleFactor;
            public Vector2 TextureScale;
            public float TextureRollAngle;
            public float Epsilon;
            // 1 rotate, 2 scale, 4 offset, 8 offset by rotate, 16 flip vertical.
            public byte Flags;
        }

        [C3SnapshotRow("world-environment")]
        private struct EnvironmentRow
        {
            public bool Visible;
            public bool Active;
            public MapOrbitRow Sun;
            public MapOrbitRow Moon;
            public int Year;
            public int Month;
            public int Day;
            public int Hour;
            public int Minute;
            public int Second;
            public float DateSpeedFactor;
            public float DateNormalSpeedFactor;
            public bool DateEnabled;
            public bool SkyVisible;
            public bool SkyActive;
            public BandRow UpperBand;
            public BandRow LowerBand;
            public bool StarsVisible;
            public bool StarsActive;
            public bool StarsTwinkle;
            public float StarsRadius;
            public int StarsMaximumCount;
            public int StarsStartHour;
            public int StarsEndHour;
            public C3SnapshotText SkyMaterial;
            public bool AirActive;
            public int Weather;
            public Vector4 Wind;
            public int Precipitation;
            public bool CloudsVisible;
            public bool CloudsActive;
            public float CloudsHorizon;
            public float CloudsHeight;
            public float CloudsSpeedFactor;
            public bool FlareAutoDepthTest;
            public bool FlareIsNotOccluded;
            public bool FlareProceduralVisible;
            public int FlareTexturedSize;
            public int FlareTexturedSeed;
            public int FlareTexturedSecondaryCount;
            public bool FlareTexturedAutoDepthTest;
            public bool FlareTexturedVisible;
            public Vector2 GlowScale;
            public Vector2 GlowSecondaryScale;
            public Vector2 RaysScale;
            public Vector2 RingScale;
            public Vector2 RingMultiplier;
            public Vector2 SecondariesScale;
            public bool FlareTextured;
            public int FlareInterpolationTime;
            public int MoonTexturedSize;
            public int MoonTexturedSeed;
            public int MoonTexturedSecondaryCount;
            public bool MoonTexturedAutoDepthTest;
            public bool MoonTexturedVisible;
            // A lights row, or -1 for none.
            public int MainLight;
            public C3SnapshotText LensFlareConfiguration;
            public bool SpawnProceduralCloudsAtStartup;
        }

        private struct MapOrbitRow
        {
            public int SunriseHour;
            public int DawnHour;
            public float Radius;
            public float ZOffset;
            public float Angle;
        }

        private struct BandRow
        {
            public float StartAngle;
            public float StopAngle;
            public Vector3 ColorRgb;
            public int Slices;
            public int Stacks;
        }

        [C3SnapshotRow("world-star")]
        private struct StarRow
        {
            public Vector4 Color;
            public float Phi;
            public float Theta;
            public float Magnitude;
        }

        [C3SnapshotRow("world-cloud")]
        private struct CloudRow
        {
            public bool Visible;
            public bool Active;
            public float HeightDispersion;
            public float BillboardFactor;
            public float AlphaLerpDistance;
            public float SpeedFactor;
            public float Height;
            public float Width;
            public float PitchAngle;
            public Vector4 Coordinates;
            public C3SnapshotText Material;
        }

        [C3SnapshotRow("world-flare-secondary")]
        private struct FlareSecondaryRow
        {
            public Vector2 Scale;
            public Vector2 Multiplier;
        }

        [C3SnapshotRow("world-light")]
        private struct LightRow
        {
            public Vector4 Ambient;
            public float ConstantAttenuation;
            public Vector4 Diffuse;
            public float LinearAttenuation;
            public float QuadraticAttenuation;
            public byte LightStyle;
            public bool Shining;
            public Vector4 Specular;
            public float SpotCutoff;
            public Vector4 Position;
            public Vector4 SpotDirection;
            public float SpotExponent;
            public C3SnapshotText Name;
        }

        [C3SnapshotRow("world-scene")]
        private struct SceneRow
        {
            public bool HasCameras;
            public Vector3 Target;
            public Vector3 Position;
            public Vector3 Up;
            public float FocalLength;
            public float DepthOfView;
            public int ColorTableIndex;
            public int PostEffectIndex;
            public int DecalSeason;
            // The map's season (C3MatchWorldScene.Season).
            public int Season;
        }

        [C3SnapshotRow("world-start")]
        private struct StartRow
        {
            public C3SnapshotText Rules;
            public int TerritoryWidth;
            public int TerritoryHeight;
            public bool Elimination;
        }

        [C3SnapshotRow("world-grant")]
        private struct GrantRow
        {
            public uint Player;
            public int Kind;
            public int Amount;
        }

        [C3SnapshotRow("world-research")]
        private struct ResearchRow
        {
            public uint Player;
            public C3SnapshotText Nation;
            public C3SnapshotText Research;
        }

        private const byte EditView = 0, SpectatorView = 1, SideView = 2;

        // A map's start view (C3MapViews): Slot is a side's.
        [C3SnapshotRow("world-view")]
        private struct ViewRow
        {
            public byte Kind;
            public uint Slot;
            public C3PlayerCamera Camera;
        }

        [C3SnapshotRow("world-territory")]
        private struct TerritoryRow
        {
            public uint Owner;
            public float2 Position;
            public byte StartingSet;
            // One past the start point the start takes (C3TerritoryStart.Point), 0 for the nearest.
            public int Point;
        }

        [C3SnapshotRow("world-ledger")]
        private struct LedgerRow
        {
            public uint Player;
            public int Food;
            public int Wood;
            public int Stone;
            public int Gold;
            public int Iron;
            public int Coal;
        }
    }
}
