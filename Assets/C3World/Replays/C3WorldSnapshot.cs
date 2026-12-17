// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using C3Gameplay;
using C3Navigation;
using System.Runtime.InteropServices;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3World
{
    // A world snapshot: the server's whole authority state at a
    // tick, so a server continues the match from it. Every component of every
    // match entity is saved as its rows (C3EntityState); each system's own
    // state (IC3SnapshotSection), the economies, the roster and what the
    // continued genesis is built from go as tables of section rows
    // ([C3SnapshotRow]). What is derived is rebuilt; what
    // C3WorldSnapshotTypes does not know fails the capture. An entity
    // unchanged since the world file materialized it is named, not saved.
    //
    // Parts under snapshot/<tick>/, encoded with the column primitives
    // (C3Columns) and committed together in one database transaction:
    //
    //   manifest.bin    magic "C3SNAP\0\0", version, tick, counts, the type
    //                   and table tables, then the column table
    //   entities/       each entity's archetype, the kept genesis ids
    //   archetypes/     each archetype's types
    //   components/<n>/ type n: enabled bits, buffer lengths, and <k>.bin
    //                   per field k of its layout (C3SnapshotLayouts)
    //   tables/<section>/<table>/<field>.bin: each table's fields by name
    //   strings.bin, string-lengths.bin: the strings rows name (C3SnapshotText)
    internal sealed class C3WorldSnapshot : IDisposable
    {
        public const string Section = "snapshot";
        private const string EntryPrefix = "snapshot/";
        private const string ManifestName = "manifest.bin";
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("C3SNAP\0\0");
        private const int MaximumEntities = 4_000_000;
        private const int MaximumTypes = 1024;
        private const int MaximumArchetypes = 1 << 16;
        private const int MaximumTables = 1024;
        // The sections the snapshot writes itself, beside the systems'.
        private const string EconomySection = "economy";
        private const string RosterSection = "roster";
        private const int MaximumBlobBytes = 64 << 20;
        private const int MaximumNameBytes = 256;
        private const string TablesRoot = "tables/";

        // Why a build refuses a checkpoint of `version`, or null: outside the
        // readable range. A continued file goes on appending, so its
        // checkpoints may be of several versions: each is judged by its own
        // manifest's, the only snapshot version.
        internal static string? Unloadable(int version, C3SnapshotFormat format) =>
            format.Readable(version) ? null
                : C3ReplayFeed.Problem(version, format.Minimum, format.Version);


        // Singletons a continued server already has, matched by their type
        // (a ledger by its slot, from the genesis section); other entities
        // without an identity, such as scheduled commands, are created anew.
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly Type[] Anchors =
        {
            typeof(C3SimulationClock), typeof(C3MatchElapsedTime), typeof(C3MatchSky),
            typeof(C3AuthorityCommandSequence), typeof(C3WorldEntityIdSequence), typeof(C3GameplayEventQueue),
            typeof(C3CombatWorkQueueState), typeof(C3ResearchStatsTable), typeof(C3PlayerResourceLedger)
        };

        private ulong tick;
        // What it does with each component type: its capture's or decode's.
        private C3WorldSnapshotTypes listing = C3WorldSnapshotTypes.Production;
        private TypeEntry[] types = Array.Empty<TypeEntry>();
        private int[][] archetypes = Array.Empty<int[]>();
        // A capture's arrays live in unmanaged memory Dispose frees; a
        // decoded snapshot's are managed.
        private ReadOnlyMemory<int> archetypeOf;
        private ReadOnlyMemory<ulong> kept;
        private C3EntityStateColumn[] columns = Array.Empty<C3EntityStateColumn>();
        private C3SnapshotTable[] tables = Array.Empty<C3SnapshotTable>();
        private string[] strings = Array.Empty<string>();
        private IReadOnlyList<C3BotStateRow> botStates = Array.Empty<C3BotStateRow>();
        private List<IDisposable> owned = new();
        private Dictionary<string, int>? columnsByName;
        private readonly Dictionary<int, int[]> rowsByColumn = new();
        private readonly Dictionary<int, int[]> elementStarts = new();

        public ulong Tick => tick;
        // The rules in effect at the tick; a continued match's own once
        // Continue changed them.
        public C3MatchRules Rules { get; private set; } = C3MatchRules.Default;
        // The rules the snapshot was written under, before Continue.
        private C3MatchRules savedRules = C3MatchRules.Default;

        // The continued match changes the rules it may (C3MatchRules.Continued);
        // a map's Random resources draw one level here, the same for every
        // continue from this tick.
        internal void Continue(IReadOnlyDictionary<string, string> rules, C3MatchPresets presets, bool unplayed = false) =>
            Rules = presets.Drawn(savedRules.Continued(rules, presets.IsFromMap(savedRules), unplayed),
                new System.Random(unchecked((int)tick)));

        // The editor reopening a map: the rules it saved with it.
        internal void Continue(C3MatchRules rules) =>
            Rules = rules.WithWorldObjectLimit(rules.WorldObjectLimit ?? savedRules.WorldObjectLimit);
        public int EntityCount => archetypeOf.Length;
        public int KeptCount => kept.Length;
        // The last Encode's time splitting rows into fields, and a decoded
        // snapshot's joining them back, for the 50k report.
        internal double SplitMilliseconds { get; private set; }
        internal double JoinMilliseconds { get; private set; }
        // What the restore spent writing the saved rows onto their entities.
        internal double ApplyMilliseconds { get; private set; }

        // The decoded parts, for tests that compare snapshots.
        internal IReadOnlyList<C3EntityStateColumn> Columns => columns;
        internal IReadOnlyList<int[]> Archetypes => archetypes;
        internal ReadOnlyMemory<int> ArchetypeOf => archetypeOf;
        internal ReadOnlyMemory<ulong> Kept => kept;
        internal IReadOnlyList<C3SnapshotTable> Tables => tables;
        // What the slots' bots kept (C3BotSystem): saved beside the snapshot in
        // the match file, not encoded with it.
        internal IReadOnlyList<C3BotStateRow> BotStates => botStates;

        // Edited terrain captured with the snapshot (map/terrain), or null when
        // the world file's terrain still stands.
        internal WorldTerrainBlueprint? Terrain { get; private set; }
        internal string? AnchorOf(int entity) => SavedAnchor(entity);

        // The tick of a snapshot prefix from Latest.
        public static ulong TickOf(string prefix) =>
            ulong.Parse(prefix.AsSpan(EntryPrefix.Length, 20), NumberStyles.None, CultureInfo.InvariantCulture);

        public static string Prefix(ulong tick) =>
            EntryPrefix + tick.ToString("D20", CultureInfo.InvariantCulture) + "/";

        // The prefix of the archive's latest saved snapshot, or null.
        public static string? Latest(C3MatchContainerReader archive)
        {
            return archive.LatestSnapshot is { } tick ? Prefix(tick) : null;
        }

        // The snapshot a continue starts from: the one at a tick, the last
        // in a game minute, or else the latest saved.
        internal static ulong Checkpoint(C3MatchContainerReader archive, ulong? tick = null, int? minute = null)
        {
            if (!archive.Meta.Has(Section)) throw new InvalidDataException("The save has no world snapshot.");
            if (tick is { } at)
            {
                foreach (C3MatchSnapshotRow snapshot in archive.Snapshots)
                    if (snapshot.Tick == at && snapshot.Kind != C3SnapshotKind.Map) return at;
                throw new InvalidDataException($"The match file has no checkpoint at tick {at}.");
            }

            if (minute is { } wanted)
            {
                ulong perMinute = 60UL * (ulong)Math.Max(1, archive.Meta.ticksPerSecond);
                ulong? found = null;
                foreach (C3MatchSnapshotRow snapshot in archive.Snapshots)
                    if (snapshot.Kind != C3SnapshotKind.Map && snapshot.Tick / perMinute == (ulong)wanted) found = snapshot.Tick;
                return found ?? throw new InvalidDataException($"The match file has no checkpoint in game minute {wanted}.");
            }

            return archive.LatestSnapshot ?? throw new InvalidDataException("The save has no world snapshot.");
        }

        public static bool IsSnapshotEntry(string name) => name.StartsWith(EntryPrefix, StringComparison.Ordinal);

        // The countries a checkpoint (Checkpoint) seats, decoding its roster
        // section alone. Off the caller's context: the decode awaits.
        internal static IReadOnlyList<C3RosterCountry> ReadCountries(C3MatchContainerReader archive, ulong? tick = null)
        {
            string prefix = Prefix(Checkpoint(archive, tick));
            using C3WorldSnapshot roster = Task.Run(() => Decode(archive, prefix, C3SnapshotFormat.Build,
                C3Runtime.C3Build.Kind, C3WorldSnapshotTypes.Production, RosterSection)).GetAwaiter().GetResult();
            return roster.ReadRoster().Countries;
        }

        // The rules a checkpoint (Checkpoint) was written under.
        internal static C3MatchRules ReadRules(C3MatchContainerReader archive, ulong? tick = null)
        {
            ulong at = Checkpoint(archive, tick);
            foreach (C3MatchSnapshotRow row in archive.Snapshots)
                if (row.Tick == at) return row.Rules;
            throw new InvalidDataException($"The match file has no checkpoint at tick {at}.");
        }

        // A save to continue: its world and a checkpoint (Checkpoint), with
        // the rules a continued match may change (C3MatchRules.Continued)
        // applied over the checkpoint's; worldRules: the world file's
        // instead, which the editor saved in a map (C3MapFiles). install:
        // the installation whose addons the file's must be among.
        public static async Task<(C3MatchWorldSource Source, C3WorldSnapshot Snapshot)> OpenAsync(string gameRoot,
            C3Runtime.C3GameInstallation install, string path, CancellationToken cancellationToken, ulong? tick = null, int? minute = null,
            IReadOnlyDictionary<string, string>? rules = null, bool worldRules = false)
        {
            using C3MatchContainerReader archive = await Task.Run(() => C3MatchContainerReader.Open(path), cancellationToken);
            string prefix = Prefix(Checkpoint(archive, tick, minute));
            C3WorldSnapshot snapshot = await DecodeAsync(archive, prefix);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                C3MatchWorldSource source = await C3MatchWorldSource.OpenAsync(gameRoot, install, archive);
                if (rules != null)
                    snapshot.Continue(rules, await C3WorldCatalogLoader.PresetsAsync(install, source.World.Rules,
                        includeLocalGenerators: false, cancellationToken: cancellationToken), unplayed: !archive.Meta.played);
                if (worldRules) snapshot.Continue(source.World.Rules);
                snapshot.Continue(snapshot.Rules.WithAddons(source.World.Rules.Addons));
                return (source.WithRules(snapshot.Rules), snapshot);
            }
            catch
            {
                snapshot.Dispose();
                throw;
            }
        }

        // Between ticks, on the main thread: copies of everything, so the
        // match runs on while Encode works elsewhere.
        public static C3WorldSnapshot Capture(World world, C3RosterView players, WorldTerrainBlueprint? terrain = null) =>
            Capture(world, players, C3WorldSnapshotTypes.Production, terrain);

        // By `listing`, which a test stands in with types of its own.
        internal static C3WorldSnapshot Capture(World world, C3RosterView players, C3WorldSnapshotTypes listing,
            WorldTerrainBlueprint? terrain = null)
        {
            // What changed since the last tick settles and is published first:
            // a paused world is always capturable.
            world.GetExistingSystemManaged<C3ServerPausedLoadingSystem>()?.SettleChanges();
            EntityManager manager = world.EntityManager;
            manager.CompleteAllTrackedJobs();
            RequireDrained(manager, listing);
            C3WorldSnapshot snapshot = new() { tick = Singleton<C3SimulationClock>(manager).Tick, listing = listing, Terrain = terrain };
            uint baseline = Singleton<C3WorldSnapshotBaseline>(manager).Version;
            using NativeArray<ArchetypeChunk> all = manager.UniversalQueryWithSystems.ToArchetypeChunkArray(Allocator.Temp);
            NativeList<ArchetypeChunk> captured = new(all.Length, Allocator.Temp);
            NativeList<Entity> keptEntities = new(Allocator.TempJob);
            NativeList<ulong> keptIds = new(Allocator.Temp);
            EntityTypeHandle entityHandle = manager.GetEntityTypeHandle();
            ComponentTypeHandle<WorldEntityIdentity> identityHandle = manager.GetComponentTypeHandle<WorldEntityIdentity>(true);
            Dictionary<EntityArchetype, ArchetypeClass> classes = new();
            Dictionary<TypeIndex, DynamicComponentTypeHandle> handles = new();
            try
            {
                foreach (ArchetypeChunk chunk in all)
                {
                    if (!classes.TryGetValue(chunk.Archetype, out ArchetypeClass kind))
                    {
                        kind = Classify(listing, chunk.Archetype);
                        classes.Add(chunk.Archetype, kind);
                    }

                    if (kind == ArchetypeClass.Skipped) continue;
                    if (kind == ArchetypeClass.Keepable && Unchanged(listing, manager, handles, chunk, baseline))
                    {
                        NativeArray<Entity> entities = chunk.GetNativeArray(entityHandle);
                        NativeArray<WorldEntityIdentity> ids = chunk.GetNativeArray(ref identityHandle);
                        for (int row = 0; row < chunk.Count; row++)
                        {
                            keptEntities.Add(entities[row]);
                            keptIds.Add(ids[row].Id.Value);
                        }

                        continue;
                    }

                    captured.Add(chunk);
                }

                // Kept until the snapshot goes: its tables remap by the
                // capture's indices once encoded (C3SnapshotTable).
                C3EntityStateCapture capture = C3EntityState.Capture(manager, captured.AsArray(),
                    type => Rule(listing, type), keptEntities.AsArray());
                snapshot.owned = capture.Memory;
                snapshot.owned.Add(capture);
                snapshot.columns = capture.Columns;
                snapshot.archetypes = capture.Archetypes;
                snapshot.archetypeOf = capture.ArchetypeOf;
                C3Memory<ulong> keptMemory = new(keptIds.Length);
                snapshot.owned.Add(keptMemory);
                keptIds.AsArray().AsReadOnlySpan().CopyTo(keptMemory.GetSpan());
                snapshot.kept = keptMemory.Memory;
                snapshot.types = Array.ConvertAll(capture.Columns, column => new TypeEntry(listing, column));
                snapshot.Rules = snapshot.savedRules = C3Rules.Live(manager);
                snapshot.botStates = world.GetExistingSystemManaged<C3Bot.C3BotSystem>()?.SaveStates() ??
                    (IReadOnlyList<C3BotStateRow>)Array.Empty<C3BotStateRow>();
                C3SnapshotStrings strings = new();
                List<C3SnapshotTable> tables = new();
                C3SnapshotWriter Writer(string section) => new(section, capture.Indices, strings, tables);
                CaptureEconomies(manager, Writer(EconomySection));
                WriteRoster(Writer(RosterSection), players);
                foreach (ComponentSystemBase system in world.Systems)
                {
                    if (system is IC3SnapshotSection section) section.WriteSnapshot(Writer(section.SnapshotSection));
                }

                snapshot.tables = tables.OrderBy(table => table.Section, StringComparer.Ordinal).ToArray();
                snapshot.strings = strings.All.ToArray();
                return snapshot;
            }
            catch
            {
                snapshot.Dispose();
                throw;
            }
            finally
            {
                captured.Dispose();
                keptEntities.Dispose();
                keptIds.Dispose();
            }
        }

        public void Dispose()
        {
            foreach (IDisposable memory in owned) memory.Dispose();
            owned.Clear();
        }

        // The codec parts. Any thread. A snapshot past the
        // decoder's limits is refused here, so no unreadable file is written.
        public IReadOnlyList<(string Entry, byte[] Bytes)> Encode() => Encode(C3SnapshotFormat.Build);

        // Under key in place of its tick, which names it in a file alone:
        // a file then keeps snapshots of one tick apart. The
        // world's clock is a component, so the restore never reads the key.
        internal IReadOnlyList<(string Entry, byte[] Bytes)> EncodeAs(ulong key) => Encode(C3SnapshotFormat.Build, key);

        // The manifest of the archive's snapshot under from, named under to
        // instead: the rest of its parts name no tick (EncodeAs).
        internal static (string Entry, byte[] Bytes) Rekeyed(C3MatchContainerReader archive, ulong from, ulong to)
        {
            byte[] manifest = archive.Read(Prefix(from) + ManifestName);
            if (manifest.Length < Magic.Length + sizeof(uint) + sizeof(ulong) ||
                !manifest.AsSpan(0, Magic.Length).SequenceEqual(Magic))
                throw new InvalidDataException("The world snapshot manifest is not one.");
            BitConverter.TryWriteBytes(manifest.AsSpan(Magic.Length + sizeof(uint), sizeof(ulong)), to);
            return (Prefix(to) + ManifestName, manifest);
        }

        // In `format`, which a test stands in for an older build's.
        internal IReadOnlyList<(string Entry, byte[] Bytes)> Encode(C3SnapshotFormat format, ulong? key = null)
        {
            ulong named = key ?? tick;
            C3SnapshotLayout?[] layouts = Array.ConvertAll(types, type => type.Values
                ? format.Current.TryGetValue(type.Id, out C3SnapshotLayout layout)
                    ? layout
                    : throw new InvalidOperationException(
                        $"{type.Name} has no snapshot layout; run C3/Snapshot/Regenerate Layouts.")
                : null);
            Limit(archetypeOf.Length, MaximumEntities, "entities");
            Limit(kept.Length, MaximumEntities, "kept entities");
            Limit(archetypes.Length, MaximumArchetypes, "archetypes");
            Limit(types.Length, MaximumTypes, "types");
            Limit(tables.Length, MaximumTables, "tables");
            foreach (C3SnapshotTable each in tables) Limit(each.Count, MaximumEntities, each.Name + " rows");
            string prefix = Prefix(named);
            C3ColumnWriter writer = new();
            int[] archetypeOffsets = new int[archetypes.Length + 1];
            List<int> archetypeColumns = new();
            for (int index = 0; index < archetypes.Length; index++)
            {
                archetypeColumns.AddRange(archetypes[index]);
                archetypeOffsets[index + 1] = archetypeColumns.Count;
            }

            writer.Ints("archetypes/offsets.bin", archetypeOffsets);
            writer.Ints("archetypes/columns.bin", archetypeColumns.ToArray());
            writer.Ints("entities/archetype.bin", archetypeOf);
            writer.ULongs("entities/kept.bin", kept, C3ColumnEncoding.Delta);
            System.Diagnostics.Stopwatch split = new();
            for (int index = 0; index < columns.Length; index++)
            {
                C3EntityStateColumn column = columns[index];
                string name = ComponentPrefix(index);
                if (column.Enableable) writer.Bytes(name + "enabled.bin", column.Enabled);
                if (!column.Values) continue;
                if (column.Buffer) writer.Ints(name + "lengths.bin", column.Lengths);
                C3SnapshotField[] fields = layouts[index]!.Fields;
                for (int at = 0; at < fields.Length; at++)
                {
                    C3SnapshotField field = fields[at];
                    split.Start();
                    byte[] values = new byte[checked(types[index].Elements * field.Size)];
                    C3ColumnFilters.Split(column.Data.Span, column.ElementSize, field.Offset, field.Size, values);
                    split.Stop();
                    writer.Values(FieldEntry(index, at), values, field.ValueSize,
                        C3RowTables.Encoding(field.Kind));
                }
            }

            SplitMilliseconds = split.Elapsed.TotalMilliseconds;

            int stringBytes = writer.Strings(strings);

            using MemoryStream manifest = new();
            using BinaryWriter table = new(manifest);
            table.Write(Magic);
            table.Write((uint)format.Version);
            table.Write(named);
            table.Write(archetypeOf.Length);
            table.Write(kept.Length);
            table.Write(archetypes.Length);
            table.Write(archetypeColumns.Count);
            table.Write(types.Length);
            for (int index = 0; index < types.Length; index++)
            {
                TypeEntry type = types[index];
                C3SnapshotTables.WriteName(table, type.Id);
                table.Write(type.Values);
                table.Write(type.Count);
                table.Write(type.Elements);
                C3SnapshotField[] fields = layouts[index]?.Fields ?? Array.Empty<C3SnapshotField>();
                table.Write(fields.Length);
                foreach (C3SnapshotField field in fields)
                {
                    C3SnapshotTables.WriteName(table, field.Name);
                    table.Write((byte)field.Kind);
                    table.Write(field.Count);
                }
            }

            table.Write(strings.Length);
            table.Write(stringBytes);
            C3RowTables.Write(table, writer, tables, format.Current, TablesRoot);
            C3EnumTable.Write(table, C3SnapshotLayouts.Enums);
            List<(string Entry, byte[] Bytes)> entries = new(writer.Encode(prefix, table));
            table.Flush();
            entries.Add((prefix + ManifestName, manifest.ToArray()));
            return entries;
        }

        // Off the main thread: the archive comes from another machine, so
        // every count is checked before anything inflates, and every failure
        // is an InvalidDataException.
        public static Task<C3WorldSnapshot> DecodeAsync(C3MatchContainerReader archive, string prefix) =>
            DecodeAsync(archive, prefix, C3SnapshotFormat.Build, C3Runtime.C3Build.Kind, C3WorldSnapshotTypes.Production);

        // As a build of `kind` in `format` with `listing`, which a test stands in.
        internal static Task<C3WorldSnapshot> DecodeAsync(C3MatchContainerReader archive, string prefix,
            C3SnapshotFormat format, C3Runtime.C3BuildKind buildKind, C3WorldSnapshotTypes listing) =>
            Task.Run(async () =>
            {
                try
                {
                    C3WorldSnapshot snapshot = await Decode(archive, prefix, format, buildKind, listing);
                    try
                    {
                        snapshot.botStates = archive.BotStates(snapshot.Tick);
                        snapshot.Terrain = archive.Terrain(snapshot.Tick);
                        snapshot.Rules = snapshot.savedRules = archive.Snapshots.FirstOrDefault(row => row.Tick == snapshot.Tick)?.Rules ??
                            throw new InvalidDataException($"The match file has no checkpoint at tick {snapshot.Tick}.");
                    }
                    catch
                    {
                        snapshot.Dispose();
                        throw;
                    }

                    return snapshot;
                }
                catch (Exception exception) when (exception is not (InvalidDataException or OperationCanceledException))
                {
                    throw new InvalidDataException($"The world snapshot is corrupt: {exception.Message}", exception);
                }
            });

        // The continued server's genesis: the world file's entities the
        // snapshot kept, and every saved building with a navigation
        // obstacle, so navigation and every client's topology start with
        // the obstacles standing now. Restore replaces those buildings.
        // keepTerrain: true on an in-process swap where the replacement server
        // and client keep the current terrain (any saved terrain difference is
        // applied through the local callback after the swap).
        public WorldBootstrap Bootstrap(WorldBootstrap source, bool keepTerrain = false)
        {
            HashSet<ulong> keptIds = new(kept.Length);
            foreach (ulong id in kept.Span) keptIds.Add(id);
            List<GenesisEntityDeclaration> declarations = new(kept.Length);
            foreach (GenesisEntityDeclaration declaration in source.Baseline.Entities)
            {
                if (keptIds.Remove(declaration.EntityId.Value)) declarations.Add(declaration);
            }

            if (keptIds.Count != 0)
            {
                throw new InvalidDataException($"The snapshot keeps {keptIds.Count} entities its world does not declare.");
            }

            float cellSize = source.Blueprint.Terrain.NavigationCellSize;
            ulong next = 1;
            List<GenesisEntityDeclaration> obstacles = new();
            int obstacleColumn = Column(typeof(C3NavigationObstacle).FullName!);
            int[] obstacleRows = obstacleColumn >= 0 ? RowsOf(obstacleColumn) : Array.Empty<int>();
            for (int entity = 0; entity < obstacleRows.Length; entity++)
            {
                if (obstacleRows[entity] < 0) continue;
                ulong id = Value<WorldEntityIdentity>(entity).Id.Value;
                WorldObjectKind kind = Value<WorldEntityType>(entity).Kind;
                uint content = Value<WorldContentReference>(entity).Id.Value;
                LocalTransform pose = Value<LocalTransform>(entity);
                uint owner = Value<WorldEntityOwner>(entity).SlotId.Value;
                C3NationUnitIndex index = Value<C3NationUnitIndex>(entity);
                int priority = Value<C3NavigationObstacle>(entity).Priority;
                ReadOnlySpan<C3NavigationObstacleCell> cells = Elements<C3NavigationObstacleCell>(entity);
                if (id is 0 or > WorldEntityId.MaximumValue || kind != WorldObjectKind.Building || cells.Length == 0 ||
                    priority <= 0 || content >= source.Catalog.ContentCount || owner > C3ControlSet.MaximumSlot ||
                    !index.IsResolved || index.Value > source.Catalogs.Match.Definitions.Count ||
                    !math.all(math.isfinite(pose.Position)) || !math.all(math.isfinite(pose.Rotation.value)))
                {
                    throw new InvalidDataException($"The snapshot's obstacle {id} is not a building with cells.");
                }

                C3NationUnitId definition = source.Catalogs.Match.Definition(index);
                if (!source.Catalog.TryResolve(
                        new DefinitionKey($"c3.country-unit:{definition.NationSid}/{definition.ObjectSid}"),
                        out DefinitionId definitionId))
                {
                    throw new InvalidDataException($"The snapshot's obstacle {id} is of a type its world lacks.");
                }

                List<int2> offsets = new(cells.Length);
                foreach (C3NavigationObstacleCell cell in cells) offsets.Add(cell.Offset);
                obstacles.Add(new BuildingGenesisEntity(new WorldEntityId(id), new ContentId(content),
                    new WorldPose(pose.Position, pose.Rotation), new PlayerSlotId(owner), definitionId,
                    Has(entity, typeof(WorldEntitySelectable).FullName!),
                    new WorldNavigationObstacle(priority, cellSize, offsets)));
            }

            obstacles.Sort((left, right) => left.EntityId.Value.CompareTo(right.EntityId.Value));
            declarations.AddRange(obstacles);
            foreach (GenesisEntityDeclaration declaration in declarations)
            {
                next = Math.Max(next, declaration.EntityId.Value + 1);
            }

            next = Math.Max(next, source.Baseline.NextEntityId.Value);
            CanonicalWorldBlueprint blueprint = keepTerrain || Terrain == null ? source.Blueprint :
                new CanonicalWorldBlueprint(source.Blueprint.Timing, Terrain, source.Blueprint.Environment, source.Blueprint.Participants);
            return new WorldBootstrap(source.Catalogs, source.Catalog, blueprint,
                new CanonicalWorldGenesis(new WorldEntityId(next), source.Catalog, declarations),
                Rules, source.StartingGrants, source.Territory, source.StartingResources, source.Elimination,
                source.Preview, startingResearch: source.StartingResearch, mission: source.Mission);
        }

        // The save's countries with nobody to play them but their bots: a
        // server continuing it for no player.
        public C3MatchRoster SeatBots() => new(ReadRoster().Item1, Array.Empty<C3MatchPlayer>());

        // The roster to seat: the saved countries, with the one who
        // continues in the saved human's seat. A save of several humans
        // continues in a room or Custom Game (Seat(C3MatchRoster)).
        public C3MatchRoster Seat(C3JoinCredential credential, string name = C3MatchRoster.DefaultPlayerName)
        {
            (List<C3RosterCountry> countries, List<(string Name, C3PlayerKind Kind, C3ControlSet Controls, bool Host)> players) =
                ReadRoster();
            List<C3ControlSet> humans = new();
            foreach (var player in players)
            {
                if (player.Kind == C3PlayerKind.Human) humans.Add(player.Controls);
            }

            if (humans.Count > 1)
            {
                throw new InvalidDataException(
                    $"This save has {humans.Count} human players; only one can continue it here.");
            }

            C3MatchPlayer local = humans.Count == 0
                ? new C3MatchPlayer(name, C3PlayerKind.Spectator, default, credential, isHost: true)
                : new C3MatchPlayer(name, C3PlayerKind.Human, humans[0], credential, isHost: true);
            try
            {
                return new C3MatchRoster(countries, new[] { local });
            }
            catch (ArgumentException exception)
            {
                throw new InvalidDataException($"The save's roster cannot be seated: {exception.Message}", exception);
            }
        }

        // Each saved seat's countries, by its saved roster index, which the
        // saved player view state names its players by.
        internal C3ControlSet[] SavedSeats() => ReadRoster().Players.Select(player => player.Item3).ToArray();

        // A room's roster for the save: the saved countries, each played by
        // the room's players or a bot as the room seated them.
        public C3MatchRoster Seat(C3MatchRoster room)
        {
            (List<C3RosterCountry> countries, _) = ReadRoster();
            if (room.Countries.Count != countries.Count)
                throw new InvalidDataException("The room does not seat the save's countries.");
            for (int index = 0; index < countries.Count; index++)
            {
                if (room.Countries[index].Slot != countries[index].Slot)
                    throw new InvalidDataException("The room does not seat the save's countries.");
            }

            return room;
        }

        // Once the server world is materialized from Bootstrap and before
        // it updates.
        public void Restore(World world)
        {
            EntityManager manager = world.EntityManager;
            manager.CompleteAllTrackedJobs();
            int entityCount = this.archetypeOf.Length;
            ReadOnlySpan<int> archetypeOf = this.archetypeOf.Span;
            ReadOnlySpan<ulong> kept = this.kept.Span;
            Entity[] targets = new Entity[entityCount + kept.Length];
            Dictionary<ulong, int> keptIndex = new(kept.Length);
            for (int index = 0; index < kept.Length; index++)
            {
                if (!keptIndex.TryAdd(kept[index], entityCount + index))
                    throw new InvalidDataException($"The snapshot keeps entity {kept[index]} twice.");
            }

            // The materialized entities: kept ones stay, every other one
            // with an identity goes, singletons are matched.
            Dictionary<string, Entity> freshAnchors = new(StringComparer.Ordinal);
            NativeList<Entity> destroyed = new(Allocator.Temp);
            using (NativeArray<ArchetypeChunk> chunks =
                   manager.UniversalQueryWithSystems.ToArchetypeChunkArray(Allocator.Temp))
            {
                EntityTypeHandle entityHandle = manager.GetEntityTypeHandle();
                ComponentTypeHandle<WorldEntityIdentity> identityHandle =
                    manager.GetComponentTypeHandle<WorldEntityIdentity>(true);
                foreach (ArchetypeChunk chunk in chunks)
                {
                    ArchetypeClass kind = Classify(listing, chunk.Archetype);
                    if (kind == ArchetypeClass.Skipped) continue;
                    NativeArray<Entity> entities = chunk.GetNativeArray(entityHandle);
                    if (chunk.Has(ref identityHandle))
                    {
                        NativeArray<WorldEntityIdentity> ids = chunk.GetNativeArray(ref identityHandle);
                        for (int row = 0; row < chunk.Count; row++)
                        {
                            if (keptIndex.TryGetValue(ids[row].Id.Value, out int at)) targets[at] = entities[row];
                            else destroyed.Add(entities[row]);
                        }

                        continue;
                    }

                    for (int row = 0; row < chunk.Count; row++)
                    {
                        string? anchor = FreshAnchor(manager, entities[row]);
                        if (anchor == null || !freshAnchors.TryAdd(anchor, entities[row])) destroyed.Add(entities[row]);
                    }
                }
            }

            for (int index = 0; index < kept.Length; index++)
            {
                if (targets[entityCount + index] == Entity.Null)
                    throw new InvalidDataException($"The snapshot keeps entity {kept[index]}, which its world lacks.");
            }

            // Saved singletons onto their counterparts; the rest are created
            // by archetype.
            List<int>[] created = new List<int>[archetypes.Length];
            for (int entity = 0; entity < entityCount; entity++)
            {
                int archetype = archetypeOf[entity];
                string? anchor = Has(entity, "C3World.WorldEntityIdentity") ? null : SavedAnchor(entity);
                if (anchor != null && freshAnchors.Remove(anchor, out Entity fresh))
                {
                    targets[entity] = fresh;
                    continue;
                }

                (created[archetype] ??= new List<int>()).Add(entity);
            }

            // A side the snapshot lacks (the editor's on a map) keeps its
            // ledger and economy as the world file made them.
            foreach (Entity unmatched in freshAnchors.Values)
                if (!manager.HasComponent<C3PlayerResourceLedger>(unmatched)) destroyed.Add(unmatched);
            manager.DestroyEntity(destroyed.AsArray());
            destroyed.Dispose();

            // What exists now is as the world file declares it; what follows
            // is the snapshot's, so the next save keeps none of it.
            uint baseline = manager.GlobalSystemVersion;
            C3SnapshotVersionSystem.Advance(world);
            using (EntityQuery query = manager.CreateEntityQuery(ComponentType.ReadWrite<C3WorldSnapshotBaseline>()))
            {
                query.SetSingleton(new C3WorldSnapshotBaseline { Version = baseline });
            }

            ComponentType[][] componentTypes = Array.ConvertAll(archetypes,
                archetype => Array.ConvertAll(archetype, column => ComponentType.FromTypeIndex(columns[column].Type)));
            for (int entity = 0; entity < entityCount; entity++)
            {
                if (targets[entity] != Entity.Null)
                    Reconcile(listing, manager, targets[entity], componentTypes[archetypeOf[entity]]);
            }

            for (int archetype = 0; archetype < archetypes.Length; archetype++)
            {
                if (created[archetype] is not { } entities) continue;
                foreach (ComponentType type in componentTypes[archetype])
                {
                    if (listing.OnSingleton(type.TypeIndex))
                    {
                        throw new InvalidDataException(
                            $"The world snapshot holds {TypeManager.GetType(type.TypeIndex)?.FullName} on an entity " +
                            "no singleton of its world matches.");
                    }
                }

                using NativeArray<Entity> made = new(entities.Count, Allocator.Temp);
                manager.CreateEntity(manager.CreateArchetype(componentTypes[archetype]), made);
                for (int index = 0; index < entities.Count; index++) targets[entities[index]] = made[index];
            }

            ValidateCatalogNumbers(C3WorldCatalogAccess.Get(manager));
            try
            {
                System.Diagnostics.Stopwatch apply = System.Diagnostics.Stopwatch.StartNew();
                C3EntityState.Apply(manager, targets, entityCount, archetypeOf, archetypes, columns);
                ApplyMilliseconds = apply.Elapsed.TotalMilliseconds;
            }
            catch (ArgumentException exception)
            {
                throw new InvalidDataException($"The world snapshot does not fit its entities: {exception.Message}",
                    exception);
            }

            Migrate(world);
            ValidateIdentities(manager);
            ValidateCatalogIndices(manager);
            C3UnitSystem.AlignShipHeights(manager);
            RebuildTracks(manager);
            RestoreEconomy(manager);
            ContinueRules(manager);
            RestoreSections(world, targets);
            world.GetExistingSystemManaged<C3Bot.C3BotSystem>()?.RestoreStates(botStates);
            // The match clock continues from the saved elapsed time; pause
            // and speed (C3MatchTime) are the session's.
            double elapsed = Singleton<C3MatchElapsedTime>(manager).ElapsedTime;
            world.SetTime(new Unity.Core.TimeData(elapsed, 0f));
            // The ticks continue from the saved time too, rather than catching
            // up the saved match from zero.
            if (world.GetExistingSystemManaged<SimulationSystemGroup>().RateManager is C3FixedRateManager rate)
            {
                rate.StartAt(elapsed);
            }

            RestoredTargets = targets;
        }

        // The legacy components an older file held become this build's:
        // their migrations (C3SnapshotMigrationGroup) run once, before
        // anything reads them, and leave none behind.
        private void Migrate(World world)
        {
            List<C3SnapshotLegacyType> present = new();
            foreach (C3EntityStateColumn column in columns)
            {
                if (listing.Kind(column.Type) != C3SnapshotTypeKind.Legacy) continue;
                Type? managed = TypeManager.GetType(column.Type);
                present.Add(listing.Legacies.First(legacy => legacy.Type == managed));
            }

            if (present.Count == 0) return;
            C3SnapshotMigrationGroup group = world.CreateSystemManaged<C3SnapshotMigrationGroup>();
            List<SystemHandle> systems = new();
            try
            {
                foreach (C3SnapshotLegacyType legacy in present)
                {
                    SystemHandle system = world.CreateSystem(legacy.Migration);
                    systems.Add(system);
                    group.AddSystemToUpdateList(system);
                }

                group.Update();
                world.EntityManager.CompleteAllTrackedJobs();
            }
            finally
            {
                foreach (SystemHandle system in systems) world.DestroySystem(system);
                world.DestroySystemManaged(group);
            }

            foreach (C3SnapshotLegacyType legacy in present)
            {
                using EntityQuery left = world.EntityManager.CreateEntityQuery(new EntityQueryDesc
                {
                    All = new[] { ComponentType.ReadOnly(TypeManager.GetTypeIndex(legacy.Type)) },
                    Options = EntityQueryOptions.IncludeDisabledEntities | EntityQueryOptions.IncludePrefab
                });
                if (!left.IsEmptyIgnoreFilter)
                {
                    throw new InvalidDataException(
                        $"{legacy.Migration.FullName} left {left.CalculateEntityCount()} {legacy.Type.FullName} behind.");
                }
            }
        }

        // The restored entities by snapshot index, kept ones after the
        // saved; a test writes the sections back through them.
        internal Entity[] RestoredTargets { get; private set; } = Array.Empty<Entity>();

        // With `only`, that section's tables alone, without the entities.
        private static async Task<C3WorldSnapshot> Decode(C3MatchContainerReader archive, string prefix,
            C3SnapshotFormat format, C3Runtime.C3BuildKind buildKind, C3WorldSnapshotTypes listing, string? only = null)
        {
            archive.ValidateDecodeBudget(archive.Names.Where(name => name.StartsWith(prefix, StringComparison.Ordinal)));
            using BinaryReader manifest = new(new MemoryStream(archive.Read(prefix + ManifestName), writable: false));
            if (!manifest.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic))
            {
                throw new InvalidDataException("The world snapshot manifest is not one.");
            }

            uint read = manifest.ReadUInt32();
            if (read > int.MaxValue) throw new InvalidDataException($"The world snapshot version {read} is not one.");
            int version = (int)read;
            if (Unloadable(version, format) is { } refused && C3ReplayFeed.Refuses(buildKind, refused))
                throw new InvalidDataException(refused);

            C3WorldSnapshot snapshot = new() { tick = manifest.ReadUInt64(), listing = listing };
            if (snapshot.tick != TickOf(prefix)) throw new InvalidDataException("The snapshot manifest has the wrong tick.");
            int entityCount = Count(manifest.ReadInt32(), MaximumEntities, "entities");
            int keptCount = Count(manifest.ReadInt32(), MaximumEntities, "kept entities");
            int archetypeCount = Count(manifest.ReadInt32(), MaximumArchetypes, "archetypes");
            int archetypeColumnCount = manifest.ReadInt32();
            int typeCount = Count(manifest.ReadInt32(), MaximumTypes, "types");
            Count(archetypeColumnCount, (long)archetypeCount * typeCount, "archetype types");
            Dictionary<string, TypeIndex> known = KnownTypes();
            TypeEntry?[] types = new TypeEntry?[typeCount];
            for (int index = 0; index < typeCount; index++)
            {
                string id = C3SnapshotTables.ReadName(manifest);
                bool values = manifest.ReadBoolean();
                int count = Count(manifest.ReadInt32(), entityCount, $"{id} entities");
                int elements = manifest.ReadInt32();
                var fields = C3SnapshotTables.ReadFields(manifest, $"{id} fields");
                // A type this build dropped is skipped, as a dropped field is:
                // its columns go unread and its entities lose it.
                if (listing.TypeOf(id) is not { } name || !known.TryGetValue(name, out TypeIndex type))
                {
                    UnityEngine.Debug.LogWarning($"C3 skips the world snapshot's {id}, which this build lacks.");
                    continue;
                }

                // The id alone picks the type: a saved one, or the legacy type
                // an incompatible change left the id to. Fields added or
                // removed since the file's version read by name.
                C3SnapshotLayout? target = null;
                if (values && !format.Current.TryGetValue(id, out target))
                {
                    throw new InvalidDataException($"The world snapshot stores {name}, which this build does not save.");
                }

                C3SnapshotLayout? layout = values ? C3SnapshotTables.FileLayout(target!, fields) : null;

                if (layout != null && layout.NeedsConversionTo(target!))
                {
                    throw new InvalidDataException(
                        $"This build cannot read the version {version} {name}; its change needed a new storage id.");
                }

                TypeEntry entry = new(id, name, type, values, count, elements) { Layout = layout, Target = target };
                if (layout != null && (layout.Buffer != entry.Buffer || layout.Enableable != entry.Enableable))
                {
                    throw new InvalidDataException($"The world snapshot's {name} is not the kind of type this build has.");
                }
                // A restore applies rows at this build's size, whatever the
                // file stores. A rebuilt type stores nothing, so its size,
                // which differs between editors and players when it holds a
                // native container, never matters.
                if (elements < 0 || (long)elements * entry.ElementSize > C3Columns.MaximumTotalBytes ||
                    !entry.Buffer && values && elements != count)
                {
                    throw new InvalidDataException($"The world snapshot's {name} is not the size this build makes it.");
                }

                if (!values && fields.Length != 0)
                {
                    throw new InvalidDataException($"The world snapshot stores fields of {name}, which it does not save.");
                }

                C3SnapshotTypeKind kind = listing.Kind(type);
                bool expectsValues = kind is C3SnapshotTypeKind.Saved or C3SnapshotTypeKind.Legacy;
                if (kind is not (C3SnapshotTypeKind.Saved or C3SnapshotTypeKind.Rebuilt or C3SnapshotTypeKind.Transient or
                        C3SnapshotTypeKind.Legacy) ||
                    values != expectsValues)
                {
                    throw new InvalidDataException($"The world snapshot holds {name} as this build never saves it.");
                }

                types[index] = entry;
            }

            int stringCount = Count(manifest.ReadInt32(), MaximumEntities, "strings");
            int stringBytes = Count(manifest.ReadInt32(), MaximumBlobBytes, "string bytes");
            C3SnapshotTable[] tables = Array.FindAll(
                C3RowTables.Read(manifest, format.Current, (_, _) => MaximumEntities, MaximumTables),
                table => only == null || table.Section == only);
            Dictionary<string, C3EnumRemap> remaps = C3EnumTable.Remaps(C3EnumTable.Read(manifest), C3SnapshotLayouts.Enums);
            C3ColumnReader reader = new(manifest);
            reader.ExpectStrings(stringCount, stringBytes);
            C3RowTables.Expect(reader, tables, TablesRoot);
            snapshot.tables = tables;
            if (only != null)
            {
                await reader.LoadAsync(archive, prefix, all: false);
                snapshot.strings = reader.Strings(stringBytes);
                C3RowTables.Load(reader, tables, TablesRoot, remaps);
                return snapshot;
            }

            reader.Expect("archetypes/offsets.bin", 4, archetypeCount + 1L);
            reader.Expect("archetypes/columns.bin", 4, archetypeColumnCount);
            reader.Expect("entities/archetype.bin", 4, entityCount);
            reader.Expect("entities/kept.bin", 8, keptCount);
            for (int index = 0; index < typeCount; index++)
            {
                string name = ComponentPrefix(index);
                if (types[index] is not { } type)
                {
                    reader.Skip(name);
                    continue;
                }

                if (type.Enableable) reader.Expect(name + "enabled.bin", 1, type.Count);
                if (!type.Values) continue;
                if (type.Buffer) reader.Expect(name + "lengths.bin", 4, type.Count);
                C3SnapshotField[] fields = type.Layout!.Fields;
                for (int at = 0; at < fields.Length; at++)
                {
                    reader.Expect(FieldEntry(index, at), fields[at].ValueSize, (long)type.Elements * fields[at].Count);
                }
            }

            await reader.LoadAsync(archive, prefix);

            int[] offsets = reader.Ints("archetypes/offsets.bin");
            int[] archetypeColumns = reader.Ints("archetypes/columns.bin");
            snapshot.archetypes = new int[archetypeCount][];
            if (offsets[0] != 0 || offsets[archetypeCount] != archetypeColumnCount)
            {
                throw new InvalidDataException("The world snapshot's archetype table is torn.");
            }

            for (int index = 0; index < archetypeCount; index++)
            {
                int start = offsets[index];
                int end = offsets[index + 1];
                if (start < 0 || end < start || end > archetypeColumnCount)
                {
                    throw new InvalidDataException($"The world snapshot's archetype {index} is torn.");
                }

                int[] archetype = archetypeColumns.AsSpan(start, end - start).ToArray();
                for (int at = 0; at < archetype.Length; at++)
                {
                    if (archetype[at] < 0 || archetype[at] >= typeCount || at > 0 && archetype[at] <= archetype[at - 1])
                    {
                        throw new InvalidDataException($"The world snapshot's archetype {index} names its types badly.");
                    }
                }

                snapshot.archetypes[index] = archetype;
            }

            int[] archetypeOf = reader.Ints("entities/archetype.bin");
            snapshot.archetypeOf = archetypeOf;
            int[] counts = new int[typeCount];
            foreach (int archetype in archetypeOf)
            {
                if (archetype < 0 || archetype >= archetypeCount)
                {
                    throw new InvalidDataException($"An entity of the world snapshot names archetype {archetype}.");
                }

                foreach (int column in snapshot.archetypes[archetype]) counts[column]++;
            }

            snapshot.kept = reader.ULongs("entities/kept.bin");
            C3EntityStateColumn?[] columns = new C3EntityStateColumn?[typeCount];
            System.Diagnostics.Stopwatch join = new();
            for (int index = 0; index < typeCount; index++)
            {
                if (types[index] is not { } type) continue;
                if (counts[index] != type.Count)
                {
                    throw new InvalidDataException($"{counts[index]} entities have {type.Name}; its column holds {type.Count}.");
                }

                string name = ComponentPrefix(index);
                byte[] enabled = type.Enableable ? reader.Bytes(name + "enabled.bin") : Array.Empty<byte>();
                int[] lengths = type.Values && type.Buffer ? reader.Ints(name + "lengths.bin") : Array.Empty<int>();
                long total = 0;
                foreach (int length in lengths)
                {
                    if (length < 0) throw new InvalidDataException($"A {type.Name} buffer has {length} elements.");
                    total += length;
                }

                if (type.Values && type.Buffer && total != type.Elements)
                {
                    throw new InvalidDataException($"The {type.Name} buffers do not hold their elements.");
                }

                byte[] data = type.Values ? Rows(reader, index, type, join, remaps) : Array.Empty<byte>();
                columns[index] = new C3EntityStateColumn(type.Type, type.Name, type.Values, type.Count, enabled,
                    lengths, data);
            }

            // The archetypes without the skipped types, by the kept ones' new indices.
            int[] renumbered = new int[typeCount];
            for (int index = 0, at = 0; index < typeCount; index++) renumbered[index] = types[index] != null ? at++ : -1;
            snapshot.types = types.OfType<TypeEntry>().ToArray();
            snapshot.columns = columns.OfType<C3EntityStateColumn>().ToArray();
            for (int index = 0; index < archetypeCount; index++)
            {
                snapshot.archetypes[index] = Array.FindAll(Array.ConvertAll(snapshot.archetypes[index], column => renumbered[column]),
                    column => column >= 0);
            }

            snapshot.JoinMilliseconds = join.Elapsed.TotalMilliseconds;
            snapshot.strings = reader.Strings(stringBytes);
            C3RowTables.Load(reader, tables, TablesRoot, remaps);
            snapshot.ReadRoster();
            return snapshot;
        }

        // A saved type's rows at its target layout (this build's, or the
        // legacy type's) from the file's field columns, field by name; a
        // field the file lacks stays zero.
        private static byte[] Rows(C3ColumnReader reader, int index, TypeEntry type,
            System.Diagnostics.Stopwatch join, Dictionary<string, C3EnumRemap> remaps)
        {
            C3SnapshotField[] fields = type.Layout!.Fields;
            byte[][] values = new byte[fields.Length][];
            for (int at = 0; at < fields.Length; at++)
                values[at] = C3SnapshotTables.Remapped(reader.Values(FieldEntry(index, at)), fields[at], remaps);
            byte[] data = new byte[checked(type.Elements * type.ElementSize)];
            join.Start();
            C3SnapshotTables.JoinFields(values, fields, type.Target!, type.ElementSize, data);
            join.Stop();
            return data;
        }

        // The fields a checkpoint's manifest stores, by storage id: each
        // saved type's and table row's, as the file names them. For the
        // layout guard, on a file this build wrote.
        internal static Dictionary<string, (string Name, C3SnapshotFieldKind Kind, int Count)[]> StoredFields(
            C3MatchContainerReader archive, string prefix)
        {
            using BinaryReader manifest = new(new MemoryStream(archive.Read(prefix + ManifestName), writable: false));
            // Magic, version, tick, and the entity, kept, archetype and
            // archetype-type counts.
            manifest.ReadBytes(Magic.Length + sizeof(uint) + sizeof(ulong) + 4 * sizeof(int));
            Dictionary<string, (string, C3SnapshotFieldKind, int)[]> stored = new(StringComparer.Ordinal);
            for (int types = manifest.ReadInt32(), index = 0; index < types; index++)
            {
                string id = C3SnapshotTables.ReadName(manifest);
                bool values = manifest.ReadBoolean();
                manifest.ReadBytes(2 * sizeof(int));
                var fields = C3SnapshotTables.ReadFields(manifest, $"{id} fields");
                if (values) stored[id] = fields;
            }

            manifest.ReadBytes(2 * sizeof(int));
            for (int tables = manifest.ReadInt32(), index = 0; index < tables; index++)
            {
                C3SnapshotTables.ReadName(manifest);
                C3SnapshotTables.ReadName(manifest);
                string id = C3SnapshotTables.ReadName(manifest);
                manifest.ReadInt32();
                stored[id] = C3SnapshotTables.ReadFields(manifest, $"{id} fields");
            }

            return stored;
        }

        private static Dictionary<string, TypeIndex> KnownTypes()
        {
            Dictionary<string, TypeIndex> known = new(StringComparer.Ordinal);
            foreach (TypeManager.TypeInfo info in TypeManager.AllTypes)
            {
                if (info.Type?.FullName is { } name) known.TryAdd(name, info.TypeIndex);
            }

            return known;
        }

        private enum ArchetypeClass : byte
        {
            Skipped,
            Captured,
            // An identity entity whose types hold no entity references: kept
            // when unchanged since the world file materialized it.
            Keepable
        }

        private static ArchetypeClass Classify(C3WorldSnapshotTypes listing, EntityArchetype archetype)
        {
            // An object the editor deleted waits disabled for an undo: no
            // save, map or Play snapshot keeps it.
            if (archetype.Disabled) return ArchetypeClass.Skipped;
            using NativeArray<ComponentType> types = archetype.GetComponentTypes(Allocator.Temp);
            bool identity = false;
            bool references = false;
            foreach (ComponentType type in types)
            {
                switch (listing.Kind(type.TypeIndex))
                {
                    case C3SnapshotTypeKind.Session:
                    case C3SnapshotTypeKind.World:
                        return ArchetypeClass.Skipped;
                    case C3SnapshotTypeKind.Client:
                        throw new InvalidOperationException(
                            $"A server world holds {TypeManager.GetTypeInfo(type.TypeIndex).DebugTypeName}, a client type.");
                    case C3SnapshotTypeKind.Legacy:
                        throw new InvalidOperationException(
                            $"A server world holds {TypeManager.GetTypeInfo(type.TypeIndex).DebugTypeName}, a legacy type.");
                }

                identity |= type.TypeIndex == TypeManager.GetTypeIndex<WorldEntityIdentity>();
                references |= TypeManager.HasEntityReferences(type.TypeIndex);
            }

            return identity && !references ? ArchetypeClass.Keepable : ArchetypeClass.Captured;
        }

        private static bool Unchanged(C3WorldSnapshotTypes listing, EntityManager manager,
            Dictionary<TypeIndex, DynamicComponentTypeHandle> handles, ArchetypeChunk chunk, uint baseline)
        {
            if (baseline == 0 || chunk.DidOrderChange(baseline)) return false;
            using NativeArray<ComponentType> types = chunk.Archetype.GetComponentTypes(Allocator.Temp);
            foreach (ComponentType type in types)
            {
                if (listing.Kind(type.TypeIndex) != C3SnapshotTypeKind.Saved) continue;
                if (!handles.TryGetValue(type.TypeIndex, out DynamicComponentTypeHandle handle))
                {
                    handle = manager.GetDynamicComponentTypeHandle(ComponentType.ReadOnly(type.TypeIndex));
                    handles.Add(type.TypeIndex, handle);
                }

                if (chunk.DidChange(ref handle, baseline)) return false;
            }

            return true;
        }

        private static C3EntityStateRule Rule(C3WorldSnapshotTypes listing, TypeIndex type) => listing.Kind(type) switch
        {
            C3SnapshotTypeKind.Saved => C3EntityStateRule.Value,
            C3SnapshotTypeKind.Rebuilt or C3SnapshotTypeKind.Transient => C3EntityStateRule.Presence,
            _ => C3EntityStateRule.Skip
        };

        // Each economy and its statistics as the rows of their states
        // (C3EconomyState, C3StatisticsState): a row per economy, then its
        // run of each table's rows, in economy order. Beside them what only
        // the authority keeps.
        private static void CaptureEconomies(EntityManager manager, C3SnapshotWriter writer)
        {
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(manager);
            ushort ticksPerSecond = Singleton<C3SimulationClock>(manager).TicksPerSecond;
            Dictionary<ulong, C3ResearchHostState> noHosts = new();
            List<SavedEconomy> saved = new();
            List<C3EconomyObjectCount> counts = new();
            List<C3EconomyResearchStatus> research = new();
            List<SavedResearch> disabledResearch = new();
            List<SavedObject> enabledObjects = new();
            List<SavedObject> disabledObjects = new();
            List<C3EconomyEfficiency> efficiencies = new();
            List<C3EconomyHealthModifier> healthModifiers = new();
            List<C3EconomyUnitLimit> unitLimits = new();
            List<C3EconomyDefinitionResearch> definitions = new();
            List<C3EconomyDefinitionProtection> protection = new();
            List<C3EconomyDefinitionPrice> prices = new();
            List<SavedStatistics> sampled = new();
            List<C3StatisticsSampleByte> history = new();
            List<SavedTotal> totals = new();
            List<C3StatisticsUnit> units = new();
            List<C3StatisticsUpgradeRow> upgrades = new();
            foreach (C3PlayerEconomyState economy in C3PlayerEconomies.Of(manager).All)
            {
                (uint revision, int definitionRevision, long[] remainders) = economy.Saved;
                C3EconomyState state = C3EconomyStateCodec.State(economy, 0, noHosts, catalogs);
                saved.Add(new SavedEconomy
                {
                    Slot = economy.PlayerSlot, Revision = revision, DefinitionResearchRevision = definitionRevision,
                    Food = remainders[0], Wood = remainders[1], Stone = remainders[2], Gold = remainders[3],
                    Iron = remainders[4], Coal = remainders[5],
                    FieldLifeBonusPercent = state.FieldLifeBonusPercent, Kills = economy.Kills, EnemyKills = economy.EnemyKills, Losses = economy.Losses,
                    Score = economy.Score, PopulationLimit = state.PopulationLimit, Mortars = state.Mortars,
                    Flags = state.Flags,
                    Counts = Add(counts, state.Counts), Research = Add(research, state.Research),
                    DisabledResearch = Add(disabledResearch, MemoryMarshal.Cast<C3ResearchIndex, SavedResearch>(state.DisabledResearch)),
                    EnabledObjects = Add(enabledObjects, MemoryMarshal.Cast<C3NationUnitIndex, SavedObject>(state.EnabledObjects)),
                    DisabledObjects = Add(disabledObjects, MemoryMarshal.Cast<C3NationUnitIndex, SavedObject>(state.DisabledObjects)),
                    UnitLimits = Add(unitLimits, state.UnitLimits),
                    Efficiencies = Add(efficiencies, state.Efficiencies),
                    HealthModifiers = Add(healthModifiers, state.HealthModifiers),
                    DefinitionResearch = Add(definitions, state.DefinitionResearch),
                    Protection = Add(protection, state.Protection), Prices = Add(prices, state.Prices)
                });
                // Statistics exist once first sampled.
                if (economy.Statistics.SampleInterval == 0) continue;
                C3StatisticsState statistics = C3StatisticsCodec.State(economy.PlayerSlot, ticksPerSecond,
                    economy.Statistics, catalogs);
                for (int at = 0; at < statistics.Totals.Length; at++)
                {
                    totals.Add(new SavedTotal
                    {
                        Category = (C3ResourceStatistic)(at / C3PlayerStatistics.ResourceKindCount + 1),
                        Kind = (C3ResourceKind)(at % C3PlayerStatistics.ResourceKindCount),
                        Value = statistics.Totals[at]
                    });
                }

                sampled.Add(new SavedStatistics
                {
                    Slot = economy.PlayerSlot, SampleInterval = statistics.SampleInterval, Revision = statistics.Revision,
                    Finished = (byte)((statistics.Parts & C3StatisticsParts.Finished) != 0 ? 1 : 0),
                    FinishedTick = statistics.FinishedTick, Result = statistics.Result, Kills = statistics.Kills,
                    Losses = statistics.Losses, Score = statistics.Score, Population = statistics.Population,
                    History = Add(history, MemoryMarshal.Cast<byte, C3StatisticsSampleByte>(statistics.HistoryBytes)),
                    Totals = statistics.Totals.Length,
                    Units = Add(units, statistics.Units), Upgrades = Add(upgrades, statistics.Upgrades)
                });
            }

            writer.Rows("economies", saved.ToArray());
            writer.Rows("counts", counts.ToArray());
            writer.Rows("research", research.ToArray());
            writer.Rows("disabled-research", disabledResearch.ToArray());
            writer.Rows("enabled-objects", enabledObjects.ToArray());
            writer.Rows("disabled-objects", disabledObjects.ToArray());
            writer.Rows("efficiencies", efficiencies.ToArray());
            writer.Rows("health-modifiers", healthModifiers.ToArray());
            writer.Rows("unit-limits", unitLimits.ToArray());
            writer.Rows("definition-research", definitions.ToArray());
            writer.Rows("protection", protection.ToArray());
            writer.Rows("prices", prices.ToArray());
            writer.Rows("statistics", sampled.ToArray());
            writer.Rows("history", history.ToArray());
            writer.Rows("totals", totals.ToArray());
            writer.Rows("units", units.ToArray());
            writer.Rows("upgrades", upgrades.ToArray());
        }

        private static int Add<T>(List<T> table, ReadOnlySpan<T> rows)
        {
            foreach (T row in rows) table.Add(row);
            return rows.Length;
        }

        private void RestoreEconomy(EntityManager manager)
        {
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(manager);
            C3SnapshotReader reader = Reader(EconomySection, null, catalogs.Match);
            Run<C3EconomyObjectCount> counts = new(reader, "counts");
            Run<C3EconomyResearchStatus> research = new(reader, "research");
            Run<SavedResearch> disabledResearch = new(reader, "disabled-research");
            Run<SavedObject> enabledObjects = new(reader, "enabled-objects");
            Run<SavedObject> disabledObjects = new(reader, "disabled-objects");
            Run<C3EconomyEfficiency> efficiencies = new(reader, "efficiencies");
            Run<C3EconomyHealthModifier> healthModifiers = new(reader, "health-modifiers");
            Run<C3EconomyUnitLimit> unitLimits = new(reader, "unit-limits");
            Run<C3EconomyDefinitionResearch> definitions = new(reader, "definition-research");
            Run<C3EconomyDefinitionProtection> protection = new(reader, "protection");
            Run<C3EconomyDefinitionPrice> prices = new(reader, "prices");
            Dictionary<uint, SavedStatistics> sampled = new();
            foreach (SavedStatistics row in reader.Rows<SavedStatistics>("statistics"))
            {
                if (!sampled.TryAdd(row.Slot, row))
                    throw new InvalidDataException($"The world snapshot's statistics of slot {row.Slot} are invalid.");
            }

            Run<C3StatisticsSampleByte> history = new(reader, "history");
            Run<SavedTotal> totals = new(reader, "totals");
            Run<C3StatisticsUnit> units = new(reader, "units");
            Run<C3StatisticsUpgradeRow> upgrades = new(reader, "upgrades");
            ushort ticksPerSecond = Singleton<C3SimulationClock>(manager).TicksPerSecond;
            List<C3PlayerEconomyState> restored = new();
            HashSet<uint> slots = new();
            foreach (SavedEconomy saved in reader.Rows<SavedEconomy>("economies"))
            {
                if (saved.Slot is 0 or > C3ControlSet.MaximumSlot || !slots.Add(saved.Slot))
                    throw new InvalidDataException($"The world snapshot's economy of slot {saved.Slot} is invalid.");
                C3PlayerEconomyState economy;
                try
                {
                    economy = C3EconomyStateCodec.Apply(new C3EconomyState
                    {
                        Slot = saved.Slot, Visible = true, FieldLifeBonusPercent = saved.FieldLifeBonusPercent,
                        PopulationLimit = saved.PopulationLimit, Mortars = saved.Mortars, Flags = saved.Flags,
                        Counts = counts.Next(saved.Counts), Research = research.Next(saved.Research),
                        DisabledResearch = MemoryMarshal.Cast<SavedResearch, C3ResearchIndex>(
                            disabledResearch.Next(saved.DisabledResearch)).ToArray(),
                        EnabledObjects = MemoryMarshal.Cast<SavedObject, C3NationUnitIndex>(
                            enabledObjects.Next(saved.EnabledObjects)).ToArray(),
                        DisabledObjects = MemoryMarshal.Cast<SavedObject, C3NationUnitIndex>(
                            disabledObjects.Next(saved.DisabledObjects)).ToArray(),
                        UnitLimits = unitLimits.Next(saved.UnitLimits),
                        Efficiencies = efficiencies.Next(saved.Efficiencies),
                        HealthModifiers = healthModifiers.Next(saved.HealthModifiers),
                        Hosts = Array.Empty<C3EconomyResearchHost>(),
                        DefinitionResearch = definitions.Next(saved.DefinitionResearch),
                        Protection = protection.Next(saved.Protection), Prices = prices.Next(saved.Prices)
                    }, catalogs).Player;
                    economy.RestoreCombatCounters(saved.Kills, saved.EnemyKills, saved.Losses, saved.Score);
                    if (sampled.Remove(saved.Slot, out SavedStatistics row))
                        economy.Statistics.Restore(RestoreStatistics(row, ticksPerSecond, history, totals, units, upgrades,
                            catalogs));
                }
                catch (C3WireFormatException exception)
                {
                    throw new InvalidDataException($"The world snapshot's economy of slot {saved.Slot} is invalid.", exception);
                }

                economy.RestoreSaved(saved.Revision, saved.DefinitionResearchRevision,
                    new[] { saved.Food, saved.Wood, saved.Stone, saved.Gold, saved.Iron, saved.Coal });
                restored.Add(economy);
            }

            if (sampled.Count != 0)
                throw new InvalidDataException("The world snapshot holds statistics without their economy.");
            restored.AddRange(C3PlayerEconomies.Of(manager).All.Where(economy => !slots.Contains(economy.PlayerSlot)));
            counts.Finish();
            research.Finish();
            disabledResearch.Finish();
            enabledObjects.Finish();
            disabledObjects.Finish();
            efficiencies.Finish();
            healthModifiers.Finish();
            unitLimits.Finish();
            definitions.Finish();
            protection.Finish();
            prices.Finish();
            history.Finish();
            totals.Finish();
            units.Finish();
            upgrades.Finish();
            C3PlayerEconomies.Of(manager).Replace(restored);
        }

        private static C3PlayerStatistics RestoreStatistics(SavedStatistics row, ushort ticksPerSecond,
            Run<C3StatisticsSampleByte> history,
            Run<SavedTotal> totals, Run<C3StatisticsUnit> units, Run<C3StatisticsUpgradeRow> upgrades,
            C3WorldCatalogs catalogs)
        {
            long[] values = new long[C3StatisticsState.Resources];
            bool[] seen = new bool[values.Length];
            foreach (SavedTotal total in totals.Next(row.Totals))
            {
                int at = ((int)total.Category - 1) * C3PlayerStatistics.ResourceKindCount + (int)total.Kind;
                if (total.Category == C3ResourceStatistic.None || (int)total.Kind >= C3PlayerStatistics.ResourceKindCount ||
                    at >= values.Length || seen[at])
                    throw new C3WireFormatException("The statistics total is invalid.");
                seen[at] = true;
                values[at] = total.Value;
            }

            bool finished = row.Finished != 0;
            return C3StatisticsCodec.Apply(new C3StatisticsState
            {
                Slot = row.Slot, TicksPerSecond = ticksPerSecond,
                Parts = C3StatisticsParts.Full | C3StatisticsParts.Units | C3StatisticsParts.Upgrades |
                    (finished ? C3StatisticsParts.Finished : 0),
                SampleInterval = row.SampleInterval, Revision = row.Revision,
                HistoryBytes = MemoryMarshal.AsBytes(history.Next(row.History).AsSpan()).ToArray(),
                FinishedTick = row.FinishedTick, Result = finished ? row.Result : C3PlayerResult.Playing,
                Kills = row.Kills, Losses = row.Losses, Score = row.Score, Population = row.Population,
                Totals = values, Units = units.Next(row.Units), Upgrades = upgrades.Next(row.Upgrades)
            }, catalogs).Statistics;
        }

        // A table's rows in the runs its owners' rows count, in order.
        private sealed class Run<T> where T : unmanaged
        {
            private readonly T[] rows;
            private readonly string table;
            private int at;

            public Run(C3SnapshotReader reader, string table)
            {
                rows = reader.Rows<T>(table);
                this.table = table;
            }

            public T[] Next(int count)
            {
                if (count < 0 || count > rows.Length - at)
                    throw new InvalidDataException($"The world snapshot's {table} table is shorter than its runs.");
                T[] run = rows.AsSpan(at, count).ToArray();
                at += count;
                return run;
            }

            // Every row belongs to a run.
            public void Finish()
            {
                if (at != rows.Length)
                    throw new InvalidDataException($"The world snapshot's {table} table holds rows no run counts.");
            }
        }

        // A transient buffer (C3SnapshotTypeKind.Transient) a capture finds
        // holding anything fails it: its system drains it within a tick.
        private static void RequireDrained(EntityManager manager, C3WorldSnapshotTypes listing)
        {
            foreach (Type type in listing.TransientTypes)
            {
                int length = C3EntityState.LongestBuffer(manager, TypeManager.GetTypeIndex(type));
                if (length != 0)
                {
                    throw new InvalidOperationException(
                        $"A world snapshot finds {type.FullName} holding {length} entries between ticks; save it, " +
                        "or drain it within its tick.");
                }
            }
        }

        // What the server last replicated of each entity, as it is now: the
        // continued server's peers and recording start from its first
        // snapshot, so no revision carries over.
        private static void RebuildTracks(EntityManager manager)
        {
            using EntityQuery query = manager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<WorldEntityIdentity>() },
                Options = EntityQueryOptions.IncludeDisabledEntities | EntityQueryOptions.IncludePrefab
            });
            using NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp);
            C3ServerReplicaStateEncoder encoder = new(manager);
            ulong tick = Singleton<C3SimulationClock>(manager).Tick;
            foreach (Entity entity in entities) C3ServerReplicaTrackInstaller.Rebuild(manager, entity, encoder, tick);
        }

        // The restored state follows the saved rules; Continue may have
        // changed some (C3MatchRules.Continued).
        private void ContinueRules(EntityManager manager) => C3Rules.Change(manager, savedRules,
            Rules.WithWorldObjectLimit(Rules.WorldObjectLimit ?? C3MatchRules.MaximumWorldObjects));

        private void RestoreSections(World world, Entity[] targets)
        {
            C3MatchCatalog catalog = C3WorldCatalogAccess.Get(world.EntityManager).Match;
            HashSet<string> unread = new(StringComparer.Ordinal);
            foreach (C3SnapshotTable table in tables)
            {
                if (table.Section is not (EconomySection or RosterSection)) unread.Add(table.Section);
            }

            foreach (ComponentSystemBase system in world.Systems)
            {
                if (system is not IC3SnapshotSection section) continue;
                unread.Remove(section.SnapshotSection);
                section.ReadSnapshot(Reader(section.SnapshotSection, targets, catalog));
            }

            foreach (string name in unread)
            {
                throw new InvalidDataException($"The world snapshot has a {name} section no system reads.");
            }
        }

        private C3SnapshotReader Reader(string section, Entity[]? targets, C3MatchCatalog catalog) =>
            new(section, tables, strings, targets, catalog);

        // What the continued world runs on, checked once restored: content
        // in the world's catalog, known kinds and owners, finite poses.
        private void ValidateIdentities(EntityManager manager)
        {
            void Each<T>(Func<T, bool> valid, string what) where T : unmanaged, IComponentData
            {
                using EntityQuery query = manager.CreateEntityQuery(new EntityQueryDesc
                {
                    All = new[] { ComponentType.ReadOnly<T>() },
                    Options = EntityQueryOptions.IncludeDisabledEntities | EntityQueryOptions.IncludePrefab
                });
                using NativeArray<T> rows = query.ToComponentDataArray<T>(Allocator.Temp);
                foreach (T row in rows)
                {
                    if (!valid(row)) throw new InvalidDataException($"An entity of the world snapshot {what}.");
                }
            }

            HashSet<ulong> ids = new();
            Each<WorldEntityIdentity>(row => ids.Add(row.Id.Value), "shares its identity with another");
            int contentCount = C3WorldCatalogAccess.NamedIds(manager).ContentCount;
            Each<WorldContentReference>(row => row.Id.Value <= contentCount, "names unknown content");
            Each<WorldEntityType>(row => Enum.IsDefined(typeof(WorldObjectKind), row.Kind), "is of no known kind");
            Each<WorldEntityOwner>(row => row.SlotId.Value <= C3ControlSet.MaximumSlot, "has no valid owner");
            Each<LocalTransform>(row => math.all(math.isfinite(row.Position)) && math.all(math.isfinite(row.Rotation.value)) &&
                math.isfinite(row.Scale), "is nowhere");
        }

        // The catalog indices systems read blobs with, unchecked in Burst:
        // gameplay definitions and projectile graph nodes, wherever a
        // component or a launch request holds one. Checked on the restored
        // world after the migrations, before its first update, so a legacy
        // type's values are checked once converted.
        private static void ValidateCatalogIndices(EntityManager manager)
        {
            int definitions;
            int nodes;
            using (EntityQuery query = manager.CreateEntityQuery(ComponentType.ReadOnly<C3NationUnitCatalogReference>()))
            {
                ref C3NationUnitCatalogBlob blob = ref query.GetSingleton<C3NationUnitCatalogReference>().Blob.Value;
                definitions = blob.NationUnits.Length;
                nodes = blob.Projectiles.Length;
            }

            void Check(bool valid, string what)
            {
                if (!valid) throw new InvalidDataException($"The world snapshot holds an unknown {what}.");
            }

            EntityQuery All<T>() => manager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<T>() },
                Options = EntityQueryOptions.IncludeDisabledEntities | EntityQueryOptions.IncludePrefab
            });

            using (EntityQuery query = All<C3NationUnitIndex>())
            using (NativeArray<C3NationUnitIndex> rows = query.ToComponentDataArray<C3NationUnitIndex>(Allocator.Temp))
            {
                foreach (C3NationUnitIndex row in rows) Check(row.Value < definitions, "gameplay definition");
            }

            using (EntityQuery query = All<C3ProjectileState>())
            using (NativeArray<C3ProjectileState> rows = query.ToComponentDataArray<C3ProjectileState>(Allocator.Temp))
            {
                foreach (C3ProjectileState row in rows) Check(row.Node >= 0 && row.Node < nodes, "projectile node");
            }

            using (EntityQuery query = All<C3ProjectileGraphRuntime>())
            using (NativeArray<C3ProjectileGraphRuntime> rows = query.ToComponentDataArray<C3ProjectileGraphRuntime>(Allocator.Temp))
            {
                foreach (C3ProjectileGraphRuntime graph in rows)
                {
                    Check(graph.NodeIndex >= 0 && graph.NodeIndex < nodes, "projectile node");
                }
            }

            using (EntityQuery query = All<C3ProjectileLaunchRequest>())
            using (NativeArray<Entity> entities = query.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity entity in entities)
                {
                    foreach (C3ProjectileLaunchRequest launch in manager.GetBuffer<C3ProjectileLaunchRequest>(entity, true))
                    {
                        Check(launch.State.Node >= 0 && launch.State.Node < nodes &&
                            launch.Graph.NodeIndex >= 0 && launch.Graph.NodeIndex < nodes, "projectile launch");
                    }
                }
            }
        }

        // Every match catalog number and string a saved component holds
        // names an entry or none, before any system reads a blob by it.
        private void ValidateCatalogNumbers(C3WorldCatalogs catalogs)
        {
            for (int index = 0; index < columns.Length; index++)
            {
                TypeEntry type = types[index];
                if (!type.Values || type.Target == null) continue;
                C3SnapshotTables.CheckNumbers(columns[index].Data.Span, type.ElementSize, type.Target, catalogs.Match,
                    strings.Length, $"The world snapshot's {type.Name}");
            }
        }

        private static void Reconcile(C3WorldSnapshotTypes listing, EntityManager manager, Entity entity, ComponentType[] saved)
        {
            using NativeArray<ComponentType> current = manager.GetComponentTypes(entity, Allocator.Temp);
            foreach (ComponentType type in saved)
            {
                if (!manager.HasComponent(entity, type)) manager.AddComponent(entity, type);
            }

            foreach (ComponentType type in current)
            {
                if (Array.IndexOf(saved, type) >= 0) continue;
                C3SnapshotTypeKind kind = listing.Kind(type.TypeIndex);
                if (kind is C3SnapshotTypeKind.Saved or C3SnapshotTypeKind.Rebuilt or C3SnapshotTypeKind.Transient)
                    manager.RemoveComponent(entity, type);
            }
        }

        private static string? FreshAnchor(EntityManager manager, Entity entity)
        {
            foreach (Type anchor in Anchors)
            {
                if (!manager.HasComponent(entity, ComponentType.ReadOnly(TypeManager.GetTypeIndex(anchor)))) continue;
                return anchor == typeof(C3PlayerResourceLedger)
                    ? anchor.FullName + "/" + manager.GetComponentData<C3PlayerResourceLedger>(entity).PlayerSlot
                    : anchor.FullName;
            }

            return null;
        }

        private string? SavedAnchor(int entity)
        {
            foreach (Type anchor in Anchors)
            {
                string name = anchor.FullName!;
                if (!Has(entity, name) && !listing.Legacies.Any(legacy =>
                        legacy.Target == anchor && Has(entity, legacy.Type.FullName!)))
                    continue;
                return anchor == typeof(C3PlayerResourceLedger)
                    ? name + "/" + Value<C3PlayerResourceLedger>(entity).PlayerSlot
                    : name;
            }

            return null;
        }

        // An entity's saved value of a component, as its column decoded it.
        // A type the file holds as a legacy one is converted only by the
        // restore, so what reads before it fails on one.
        private T Value<T>(int entity) where T : unmanaged
        {
            (C3EntityStateColumn column, int row) = Saved(entity, typeof(T));
            return MemoryMarshal.Read<T>(column.Data.Span.Slice(row * column.ElementSize, column.ElementSize));
        }

        private ReadOnlySpan<T> Elements<T>(int entity) where T : unmanaged
        {
            (C3EntityStateColumn column, int row) = Saved(entity, typeof(T));
            int index = Column(typeof(T).FullName!);
            if (!elementStarts.TryGetValue(index, out int[] starts))
            {
                ReadOnlySpan<int> lengths = column.Lengths.Span;
                starts = new int[lengths.Length + 1];
                for (int at = 0; at < lengths.Length; at++) starts[at + 1] = checked(starts[at] + lengths[at]);
                elementStarts.Add(index, starts);
            }

            return MemoryMarshal.Cast<byte, T>(column.Data.Span.Slice(starts[row] * column.ElementSize,
                (starts[row + 1] - starts[row]) * column.ElementSize));
        }

        private (C3EntityStateColumn Column, int Row) Saved(int entity, Type type)
        {
            int index = Column(type.FullName!);
            int row = index >= 0 && columns[index].Values ? RowsOf(index)[entity] : -1;
            return row >= 0
                ? (columns[index], row)
                : throw new InvalidDataException($"Entity {entity} of the world snapshot holds no saved {type.FullName}.");
        }

        private int Column(string type)
        {
            if (columnsByName == null)
            {
                columnsByName = new Dictionary<string, int>(StringComparer.Ordinal);
                for (int index = 0; index < types.Length; index++) columnsByName.Add(types[index].Name, index);
            }

            return columnsByName.TryGetValue(type, out int column) ? column : -1;
        }

        // Each entity's row in a column, or -1 without it.
        private int[] RowsOf(int column)
        {
            if (rowsByColumn.TryGetValue(column, out int[] rows)) return rows;
            rows = new int[this.archetypeOf.Length];
            bool[] has = new bool[archetypes.Length];
            for (int archetype = 0; archetype < archetypes.Length; archetype++)
            {
                has[archetype] = Array.IndexOf(archetypes[archetype], column) >= 0;
            }

            ReadOnlySpan<int> archetypeOf = this.archetypeOf.Span;
            for (int entity = 0, at = 0; entity < rows.Length; entity++) rows[entity] = has[archetypeOf[entity]] ? at++ : -1;
            rowsByColumn.Add(column, rows);
            return rows;
        }

        private bool Has(int entity, string type)
        {
            int column = Column(type);
            return column >= 0 && RowsOf(column)[entity] >= 0;
        }

        private static void WriteRoster(C3SnapshotWriter writer, C3RosterView players)
        {
            List<RosterCountry> countries = new(players.Countries.Count);
            foreach (C3RosterCountry country in players.Countries)
            {
                countries.Add(new RosterCountry
                {
                    Slot = country.Slot.Value,
                    Bot = writer.Text(country.Bot?.Id ?? string.Empty),
                    BotName = writer.Text(country.Bot?.Name ?? string.Empty),
                    BotKey = writer.Text(country.Bot?.Key ?? string.Empty),
                    NameKey = writer.Text(country.NameKey ?? string.Empty)
                });
            }

            List<RosterPlayer> rows = new(players.Players.Count);
            foreach (C3RosterPlayer player in players.Players)
            {
                rows.Add(new RosterPlayer
                {
                    Name = writer.Text(player.Name),
                    Kind = player.Kind,
                    Controls = player.Controls.Mask,
                    Host = player.IsHost ? (byte)1 : (byte)0
                });
            }

            writer.Rows("countries", countries.ToArray());
            writer.Rows("players", rows.ToArray());
        }

        private (List<C3RosterCountry> Countries, List<(string, C3PlayerKind, C3ControlSet, bool)> Players) ReadRoster()
        {
            C3SnapshotReader reader = Reader(RosterSection, null, null);
            RosterCountry[] countryRows = reader.Rows<RosterCountry>("countries");
            RosterPlayer[] playerRows = reader.Rows<RosterPlayer>("players");
            Count(countryRows.Length, C3RosterCodec.MaximumCountries, "countries");
            Count(playerRows.Length, C3RosterCodec.MaximumPlayers, "players");
            List<C3RosterCountry> countries = new(countryRows.Length);
            for (int index = 0; index < countryRows.Length; index++)
            {
                RosterCountry row = countryRows[index];
                string id = reader.Text(row.Bot);
                C3BotType? bot = null;
                string? nameKey = null;
                try
                {
                    if (id.Length != 0)
                    {
                        string key = reader.Text(row.BotKey);
                        bot = new C3BotType(id, reader.Text(row.BotName), key.Length == 0 ? null : key);
                        nameKey = reader.Text(row.NameKey);
                        if (nameKey.Length == 0) nameKey = null;
                        else if (!C3RosterCountry.IsValidNameKey(nameKey))
                            throw new ArgumentException("The bot's name key is too long.");
                    }
                }
                catch (ArgumentException exception)
                {
                    throw new InvalidDataException($"The save's country {index} has an invalid bot type.", exception);
                }

                if (row.Slot > C3ControlSet.MaximumSlot)
                    throw new InvalidDataException($"The save's country {index} is invalid.");
                countries.Add(new C3RosterCountry(new PlayerSlotId(row.Slot), bot, nameKey));
            }

            List<(string, C3PlayerKind, C3ControlSet, bool)> players = new(playerRows.Length);
            for (int index = 0; index < playerRows.Length; index++)
            {
                RosterPlayer row = playerRows[index];
                string name = reader.Text(row.Name);
                if (name.Length > MaximumNameBytes || !Enum.IsDefined(typeof(C3PlayerKind), row.Kind) || row.Host > 1)
                    throw new InvalidDataException($"The save's player {index} is invalid.");
                players.Add((name, row.Kind, C3ControlSet.FromMask(row.Controls), row.Host != 0));
            }

            return (countries, players);
        }

        private static string ComponentPrefix(int index) =>
            "components/" + index.ToString(CultureInfo.InvariantCulture) + "/";

        // Field `field` of the type's layout in the file.
        private static string FieldEntry(int index, int field) =>
            ComponentPrefix(index) + field.ToString(CultureInfo.InvariantCulture) + ".bin";

        // An economy: its revisions, its consumption remainders by
        // C3ResourceKind and its state's values, then how many rows of each
        // economy table are its own.
        [C3SnapshotRow("economy")]
        private struct SavedEconomy
        {
            public uint Slot;
            public uint Revision;
            public int DefinitionResearchRevision;
            public long Food;
            public long Wood;
            public long Stone;
            public long Gold;
            public long Iron;
            public long Coal;
            public int FieldLifeBonusPercent;
            public int Kills;
            public int EnemyKills;
            public int Losses;
            public int Score;
            public int PopulationLimit;
            public C3MortarRule Mortars;
            public C3EconomyFlags Flags;
            public int Counts;
            public int Research;
            public int DisabledResearch;
            public int EnabledObjects;
            public int DisabledObjects;
            public int UnitLimits;
            public int Efficiencies;
            public int HealthModifiers;
            public int DefinitionResearch;
            public int Protection;
            public int Prices;
        }

        [C3SnapshotRow("economy-research-index")]
        private struct SavedResearch
        {
            public C3ResearchIndex Research;
        }

        [C3SnapshotRow("economy-object")]
        private struct SavedObject
        {
            public C3NationUnitIndex Definition;
        }

        // An economy's statistics once first sampled, then how many rows of
        // each statistics table are its own.
        [C3SnapshotRow("statistics")]
        private struct SavedStatistics
        {
            public uint Slot;
            public ulong SampleInterval;
            public uint Revision;
            public byte Finished;
            public ulong FinishedTick;
            public C3PlayerResult Result;
            public int Kills;
            public int Losses;
            public int Score;
            public int Population;
            public int History;
            public int Totals;
            public int Units;
            public int Upgrades;
        }

        [C3SnapshotRow("statistics-total")]
        private struct SavedTotal
        {
            public C3ResourceStatistic Category;
            public C3ResourceKind Kind;
            public long Value;
        }

        [C3SnapshotRow("roster-country")]
        private struct RosterCountry
        {
            public uint Slot;
            // The bot type's id, empty for none, its name and its key.
            public C3SnapshotText Bot;
            public C3SnapshotText BotName;
            public C3SnapshotText BotKey;
            // The bot's name (C3RosterCountry.NameKey), empty for none.
            public C3SnapshotText NameKey;
        }

        [C3SnapshotRow("roster-player")]
        private struct RosterPlayer
        {
            public C3SnapshotText Name;
            public C3PlayerKind Kind;
            public uint Controls;
            public byte Host;
        }

        private static void Limit(long count, long maximum, string what)
        {
            if (count > maximum) throw new InvalidDataException($"The world snapshot holds {count} {what}, past {maximum}.");
        }

        private static T Singleton<T>(EntityManager manager) where T : unmanaged, IComponentData
        {
            using EntityQuery query = manager.CreateEntityQuery(ComponentType.ReadOnly<T>());
            return query.GetSingleton<T>();
        }

        private static int Count(int count, long maximum, string what) =>
            count >= 0 && count <= maximum
                ? count
                : throw new InvalidDataException($"The world snapshot declares {count} {what}.");

        private sealed class TypeEntry
        {
            public TypeEntry(C3WorldSnapshotTypes listing, C3EntityStateColumn column)
                : this(listing.StorageId(column.Name), column.Name, column.Type, column.Values, column.Count,
                    column.Buffer ? Sum(column.Lengths) : column.Values ? column.Count : 0)
            {
            }

            public TypeEntry(string id, string name, TypeIndex type, bool values, int count, int elements)
            {
                Name = name;
                Id = id;
                Type = type;
                Values = values;
                Count = count;
                Elements = elements;
                TypeManager.TypeInfo info = TypeManager.GetTypeInfo(type);
                Buffer = info.Category == TypeManager.TypeCategory.BufferData;
                Enableable = TypeManager.IsEnableable(type);
                ElementSize = Buffer ? info.ElementSize : info.IsZeroSized ? 0 : info.TypeSize;
            }

            public string Name { get; }
            // What the file names it by (C3WorldSnapshotTypes.StorageId).
            public string Id { get; }
            public TypeIndex Type { get; }
            public bool Values { get; }
            public int Count { get; }
            public int Elements { get; }
            public bool Buffer { get; }
            public bool Enableable { get; }
            public int ElementSize { get; }
            // A decoded type's fields in the file, and the layout its rows
            // take in the restored world: this build's, or its legacy type's.
            public C3SnapshotLayout? Layout { get; set; }
            public C3SnapshotLayout? Target { get; set; }

            private static int Sum(ReadOnlyMemory<int> lengths)
            {
                long total = 0;
                foreach (int length in lengths.Span) total += length;
                return checked((int)total);
            }
        }
    }

    // The migration systems of the legacy types a restored snapshot holds
    // (C3WorldSnapshotTypes): created, updated once and destroyed inside the
    // restore, before the economy, the sections and the first tick. Each is
    // a [DisableAutoCreation] Burst ISystem that reads its legacy component,
    // writes this build's, and removes the legacy one.
    [DisableAutoCreation]
    internal sealed partial class C3SnapshotMigrationGroup : ComponentSystemGroup
    {
    }

    // Advances the global system version, so what a restore writes is newer
    // than the baseline it records.
    [DisableAutoCreation]
    internal sealed partial class C3SnapshotVersionSystem : SystemBase
    {
        protected override void OnUpdate()
        {
        }

        public static void Advance(World world)
        {
            C3SnapshotVersionSystem system = world.CreateSystemManaged<C3SnapshotVersionSystem>();
            uint before = world.EntityManager.GlobalSystemVersion;
            system.Update();
            world.DestroySystemManaged(system);
            if (world.EntityManager.GlobalSystemVersion == before)
            {
                throw new InvalidOperationException("The global system version did not advance.");
            }
        }
    }
}
