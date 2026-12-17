// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using C3Gameplay;
using C3Navigation;
using C3Objects;
using C3Rendering;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

namespace C3World
{
    // A map saves whatever starts it has; a match from it needs two.
    public sealed class C3MapUnplayableException : Exception
    {
        public C3MapUnplayableException() : base("Place start markers for at least two players.") { }
    }

    // Playable maps: world files the editor saves into Maps, beside
    // Matches, with the `map` kind. A map holds its
    // world, its main world snapshot, the editor's map history as pinned
    // snapshots, minimap and preview, never a feed. Its players are the sides with a start marker;
    // Custom Game and rooms continue its snapshot (C3MatchImport).
    internal static class C3MapFiles
    {
        public const string Kind = "map";
        // The match file codec under its own name, so a map never passes for a match.
        public const string Extension = ".c3map";

        // The rules a match from a map starts under, before Custom Game's
        // or the room's: the map's resources are its players' ledgers (From
        // map), which they may replace. The editor's own rules stay in the
        // world file for the editor alone (C3EditorMap).
        private static C3MatchRules MatchRules(string fromMap) => C3MatchRules.Default.WithResources(fromMap);

        public static bool IsMap(string path) => path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase);

        // The editor's one autosave of an untitled map, which has no file
        // to keep a working entry in (WorkingKey), outside the maps Load lists.
        public static string AutosavePath(string directory) => Path.Combine(directory, "Autosave", "Autosave" + Extension);

        // Where Save Map puts a map of this name in the maps folder (C3UserData.Maps).
        public static string SavedPath(string name, string directory) =>
            Path.ChangeExtension(C3MatchFiles.SavedPath(name, directory), Extension);

        // The editing match's world as a map: the world file it started
        // from, on the terrain and sky as edited, under the editor's rules,
        // and a world snapshot of everything the edit world holds. Its
        // players are the sides with a start (C3WorldEditingServer.Starts),
        // on their editor slots, its territory claimed from those starts.
        // The world file keeps the scenery the snapshot names by id; every
        // owned object and every ledger is the snapshot's alone, so a side
        // the map leaves out keeps its objects for the editor and a match
        // drops them (C3WorldFactory). Any count of starts saves: a match
        // checks them (Playable). On the main thread, between ticks.
        // The snapshot keeps the edit world's tick: components stamped with
        // ticks (mine income, cooldowns) cannot go back to 0.
        public static (C3MatchWorld World, IReadOnlyList<(string Entry, byte[] Bytes)> Snapshot, C3SidTable Sids,
            ulong Tick, string Description, string Author, C3MatchMinimap.Snapshot? Minimap) Capture(
            C3ServerSession server, IWorldSource source, string name)
        {
            WorldBootstrap bootstrap = server.Bootstrap;
            EntityManager entities = server.World.EntityManager;
            entities.CompleteAllTrackedJobs();
            // The terrain as the editor left it (C3TerrainEditAuthority).
            WorldTerrainBlueprint terrain = Edited(entities, bootstrap.Blueprint.Terrain);
            float2 half = new float2(terrain.Width, terrain.Height) * 0.5f;
            IReadOnlyDictionary<PlayerSlotId, float2> starts = server.Editing.Starts;
            int outside = 0;
            using (EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityOwner>(),
                       ComponentType.ReadOnly<C3NationUnitIndex>(), ComponentType.ReadOnly<LocalTransform>()))
            using (NativeArray<Entity> owned = query.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity entity in owned)
                {
                    if (entities.HasComponent<C3LifeState>(entity) && !entities.GetComponentData<C3LifeState>(entity).IsAlive)
                        continue;
                    PlayerSlotId owner = entities.GetComponentData<WorldEntityOwner>(entity).SlotId;
                    if (!owner.IsValid || owner == C3MercenaryPlayer.Slot) continue;
                    LocalTransform pose = entities.GetComponentData<LocalTransform>(entity);
                    if (math.any(math.abs(pose.Position.xz) > half)) outside++;
                }
            }

            // Kept as they stand: Save never moves or loses what the editor shows.
            if (outside > 0) Debug.LogWarning($"C3 saves the map {name} with {outside} owned objects outside its edge.");
            C3MatchWorld editing = Opened(server, source);
            var objects = (C3ObjectCatalog)bootstrap.Catalogs.Objects;
            terrain = new C3Terrain.C3DepositTerrain(objects.Assets, editing.Scene.Winter
                ? C3Terrain.C3TerrainSeason.Winter : C3Terrain.C3TerrainSeason.Summer, objects.Scenery)
                .RestoreGround(terrain, editing.Scene.Objects);
            List<WorldParticipant> players = bootstrap.Blueprint.Participants
                .Where(participant => starts.ContainsKey(participant.SlotId) || C3MercenaryPlayer.Is(participant)).ToList();
            // Each persistent record pairs with the world genesis entity at
            // its index, never with a continued server's genesis.
            CanonicalWorldGenesis genesis = server.WorldGenesis;
            var scenery = new List<GenesisEntityDeclaration>();
            var records = new List<C3MapObjectRecord>();
            int persistent = 0;
            foreach (C3MapObjectRecord record in editing.Scene.Objects)
            {
                if (record.TryGetKind(out C3MapObjectKind kind) && C3CanonicalWorldImport.IsPersistentMapObject(record, kind))
                {
                    GenesisEntityDeclaration entity = genesis.Entities[persistent++];
                    if (entity is OwnedGenesisEntityDeclaration) continue;
                    scenery.Add(entity);
                }
                records.Add(record);
            }

            C3MatchWorldScene scene = editing.Scene;
            var map = new C3MatchWorld(name, editing.Catalog, new CanonicalWorldBlueprint(bootstrap.Blueprint.Timing, terrain,
                    editing.Blueprint.Environment, players),
                new CanonicalWorldGenesis(genesis.NextEntityId, editing.Catalog, scenery),
                C3Rules.Live(entities).WithResources(C3WorldCatalogAccess.Get(entities).Presets.FromMap.Id),
                Array.Empty<C3StartingGrant>(),
                new C3CombatTerritory(terrain.Width, terrain.Height, server.Editing.TerritoryStarts.ToList(),
                    C3TerritoryLand.Of(terrain)),
                Array.Empty<C3StartingLedger>(), elimination: true,
                new C3MatchWorldScene(scene.Environment, records, scene.Cameras,
                    scene.RenderSelection, scene.Season, scene.DecalSeason, PlayersViews(server, source, players)));

            // The edit world's state, restored into a world of its own, where
            // the sides the map leaves out go and its players start anew.
            using C3WorldSnapshot edited = C3WorldSnapshot.Capture(server.World, server.Players.Roster);
            var copy = new WorldBootstrap(bootstrap.Catalogs, bootstrap.Catalog, new CanonicalWorldBlueprint(
                map.Blueprint.Timing, terrain, map.Blueprint.Environment, bootstrap.Blueprint.Participants),
                genesis, bootstrap.StartRules, bootstrap.StartingGrants, bootstrap.Territory, bootstrap.StartingResources,
                bootstrap.Elimination, bootstrap.Preview, startingResearch: bootstrap.StartingResearch);
            C3ServerSession restored = C3WorldFactory.PrepareServer(new MatchId(Guid.NewGuid()), copy,
                new C3MatchRoster(Array.Empty<C3RosterCountry>(), Array.Empty<C3MatchPlayer>()), continued: edited,
                options: new C3ServerOptions { Map = new C3MapState { Authoring = true } });
            try
            {
                EntityManager world = restored.World.EntityManager;
                using (EntityQuery ledgers = world.CreateEntityQuery(ComponentType.ReadOnly<C3PlayerResourceLedger>()))
                using (NativeArray<Entity> all = ledgers.ToEntityArray(Allocator.Temp))
                {
                    foreach (Entity entity in all)
                    {
                        uint slot = world.GetComponentData<C3PlayerResourceLedger>(entity).PlayerSlot;
                        if (players.All(player => player.SlotId.Value != slot)) world.DestroyEntity(entity);
                    }
                }

                // Written now, every owned object is saved whole, not named.
                using (EntityQuery owners = world.CreateEntityQuery(ComponentType.ReadWrite<WorldEntityOwner>()))
                using (NativeArray<Entity> all = owners.ToEntityArray(Allocator.Temp))
                {
                    foreach (Entity entity in all)
                    {
                        WorldEntityOwner owner = world.GetComponentData<WorldEntityOwner>(entity);
                        if (owner.SlotId.IsValid) world.SetComponentData(entity, owner);
                    }
                }

                C3PlayerEconomies economies = C3PlayerEconomies.Of(world);
                economies.Replace(economies.All.Where(economy =>
                    players.Any(player => player.SlotId.Value == economy.PlayerSlot)).ToList());
                C3Rules.Change(world, MatchRules(C3WorldCatalogAccess.Get(world).Presets.FromMap.Id));
                var countries = players.Where(player => !C3MercenaryPlayer.Is(player))
                    .Select(player => new C3RosterCountry(player.SlotId, null)).ToArray();
                using C3WorldSnapshot snapshot = C3WorldSnapshot.Capture(restored.World,
                    new C3RosterView(countries, Array.Empty<C3RosterPlayer>(), hosted: true));
                (string description, string author) = Properties(server, source);
                // The minimap's markers as a match save samples them, of the map's players alone.
                C3MatchMinimap.Snapshot minimap = C3MatchMinimap.Capture(restored.World, copy.Blueprint);
                minimap.Markers = minimap.Markers.Where(marker => players.Any(player => player.SlotId.Value == marker.Owner)).ToArray();
                minimap.Sources = minimap.Sources.Where(each => players.Any(player => player.SlotId.Value == each.Owner)).ToArray();
                return (map, snapshot.Encode(), C3WorldCatalogAccess.Get(entities).Match.Table(), snapshot.Tick,
                    description, author, minimap);
            }
            finally
            {
                restored.DisposeAsync().GetAwaiter().GetResult();
            }
        }

        // The editor's autosave of the edit world as it stands, which only
        // the editor opens: the world the session opened, under the
        // editor's rules, sky and start views; the edit world's snapshot as
        // its main one, with that snapshot's terrain, starts and Starting
        // sets beside it, as the map history keeps an entry's. name: the
        // map's the session saves under. Reads the
        // world now, on the main thread between ticks; the action writes
        // it off the main thread, with the history file's pinned snapshots
        // beside it (C3EditorHistory).
        public static Action<string> Autosave(C3ServerSession server, IWorldSource source, string name, C3SnapshotMap map,
            C3Runtime.C3AddonRegistry addons, string path, byte[]? recorder = null)
        {
            EntityManager entities = server.World.EntityManager;
            C3MatchWorld opened = Opened(server, source);
            C3MatchWorldScene scene = opened.Scene;
            // The world genesis its records pair with, as a map keeps it.
            var world = new C3MatchWorld(opened.Name, opened.Catalog, opened.Blueprint, server.WorldGenesis, C3Rules.Live(entities),
                opened.StartingGrants, opened.Territory, opened.StartingResources, opened.Elimination,
                new C3MatchWorldScene(scene.Environment, scene.Objects, scene.Cameras,
                    scene.RenderSelection, scene.Season, scene.DecalSeason, Views(server, source).Clone()),
                opened.StartingResearch);
            (string description, string author) = Properties(server, source);
            C3SidTable sids = C3WorldCatalogAccess.Get(entities).Match.Table();
            C3WorldSnapshot snapshot = C3WorldSnapshot.Capture(server.World, server.Players.Roster);
            return history =>
            {
                using (snapshot)
                    Write((world, snapshot.Encode(), sids, snapshot.Tick, description, author, null), path, null, null, addons,
                        history, (name, map), recorder: recorder);
            };
        }

        // An autosave's map name, the terrain, starts and Starting sets
        // beside its snapshot, and its recorder authoring. Off the main thread.
        public static (string Name, C3SnapshotMap Map, byte[]? Recorder) ReadAutosave(string path)
        {
            using C3MatchContainerReader file = C3MatchContainerReader.Open(path);
            return (file.Meta.name, file.LatestSnapshot is { } tick && file.SnapshotMap(tick) is { } map
                ? map
                : throw new InvalidDataException("The autosave keeps no map beside its snapshot."),
                file.Contains(C3ReplayRecorderPart.Entry) ? file.Read(C3ReplayRecorderPart.Entry) : null);
        }

        // A saved map's working entry: a pinned snapshot of the editor's
        // unsaved edits, beside the main snapshot Save made and the map
        // history. Its key sits above every tick and below the history's
        // keys (C3EditorHistory), so the history never lists it; a match
        // from the map drops it with every pinned snapshot (C3MatchImport).
        public const ulong WorkingKey = (1UL << 62) - 1;

        // The editor's autosave of a saved map's unsaved edits into the
        // map's own file at path, as its working entry with its terrain,
        // starts and Starting sets; the main snapshot stays as Save made it.
        // Captures now, on the main thread between ticks; the action
        // writes it off the main thread.
        public static Action<string> KeepWorking(C3ServerSession server, C3SnapshotMap map, string path)
        {
            C3SidTable sids = C3WorldCatalogAccess.Get(server.World.EntityManager).Match.Table();
            int ticksPerSecond = server.Bootstrap.Blueprint.Timing.SimulationTicksPerSecond;
            C3WorldSnapshot snapshot = C3WorldSnapshot.Capture(server.World, server.Players.Roster);
            return _ =>
            {
                using (snapshot)
                {
                    IReadOnlyList<(string Entry, byte[] Bytes)> parts = snapshot.EncodeAs(WorkingKey);
                    using var writer = new C3MatchContainerWriter(path);
                    writer.WriteSids(sids);
                    writer.Pin(parts, WorkingKey, ticksPerSecond <= 0 ? 0 : (double)snapshot.Tick / ticksPerSecond,
                        snapshot.Rules, snapshot.BotStates);
                    writer.Attach(WorkingKey, map);
                }
            };
        }

        // Whether the map at path keeps unsaved edits: a working entry or
        // recorder authoring beside its own (C3ReplayRecorderPart.BindWorking).
        // Off the main thread.
        public static bool HasWorking(string path)
        {
            using C3MatchContainerReader file = C3MatchContainerReader.Open(path);
            return HasWorking(file);
        }

        internal static bool HasWorking(C3MatchContainerReader file) =>
            file.Snapshots.Any(row => row.Tick == WorkingKey) || file.Contains(C3ReplayRecorderPart.WorkingEntry);

        // The working entry's snapshot and its terrain, starts and Starting
        // sets, when the edits kept reach the world, and the unsaved
        // recorder authoring, when they reach it. Off the main thread.
        public static ((C3WorldSnapshot Snapshot, C3SnapshotMap Map)? World, byte[]? Recorder) ReadWorking(string path)
        {
            using C3MatchContainerReader file = C3MatchContainerReader.Open(path);
            byte[]? recorder = file.Contains(C3ReplayRecorderPart.WorkingEntry) ? file.Read(C3ReplayRecorderPart.WorkingEntry) : null;
            if (!file.Snapshots.Any(row => row.Tick == WorkingKey)) return (null, recorder);
            C3WorldSnapshot snapshot = C3WorldSnapshot.DecodeAsync(file, C3WorldSnapshot.Prefix(WorkingKey)).GetAwaiter().GetResult();
            if (file.SnapshotMap(WorkingKey) is { } map) return ((snapshot, map), recorder);
            snapshot.Dispose();
            throw new InvalidDataException("The working entry keeps no map beside its snapshot.");
        }

        // Drops the map's working entry and its unsaved recorder authoring. Off the main thread.
        public static void DropWorking(string path)
        {
            using var writer = new C3MatchContainerWriter(path);
            writer.Database.Transaction(() =>
            {
                C3MatchContainer.DropSnapshots(writer.Database, "tick=@p1", checked((long)WorkingKey));
                writer.Database.Execute("DELETE FROM parts WHERE name=@p1", C3ReplayRecorderPart.WorkingEntry);
            });
        }

        // The map's description and author: as the editor set them, else
        // the opened map's.
        internal static (string Description, string Author) Properties(C3ServerSession server, IWorldSource source)
        {
            (string description, string author) = source switch
            {
                C3MatchWorldSource map => (map.Description, map.Author),
                _ => (string.Empty, string.Empty)
            };
            return (server.Editing.Map.Description ?? description, server.Editing.Map.Author ?? author);
        }

        // The map's start views, which the editor changes in place: as it
        // set them, else the opened map's.
        internal static C3MapViews Views(C3ServerSession server, IWorldSource source) =>
            server.Editing.Map.Views ??= C3MatchWorld.Capture(source, server.Bootstrap).Scene.Views.Clone();

        // The start views a map keeps: its players' sides' alone.
        private static C3MapViews PlayersViews(C3ServerSession server, IWorldSource source,
            IReadOnlyList<WorldParticipant> players)
        {
            C3MapViews views = Views(server, source).Clone();
            foreach (uint side in views.Sides.Keys.ToList())
                if (players.All(player => player.SlotId.Value != side)) views.Sides.Remove(side);
            return views;
        }

        // The world the editor opened with its sky as edited (C3MapState.Sky):
        // the hour in its blueprint, the rest in its scene's environment.
        internal static C3MatchWorld Opened(C3ServerSession server, IWorldSource source)
        {
            C3MatchWorld opened = C3MatchWorld.Capture(source, server.Bootstrap);
            C3MapState map = server.Editing.Map;
            CanonicalWorldBlueprint blueprint = opened.Blueprint;
            C3MatchWorldScene scene = opened.Scene;
            return new C3MatchWorld(opened.Name, opened.Catalog, new CanonicalWorldBlueprint(blueprint.Timing, blueprint.Terrain,
                    blueprint.Environment.WithHour(map.Sky.Hour), blueprint.Participants), opened.Genesis, opened.Rules,
                opened.StartingGrants, opened.Territory, opened.StartingResources, opened.Elimination,
                new C3MatchWorldScene(map.Fold(scene.Environment), scene.Objects, scene.Cameras, scene.RenderSelection,
                    scene.Season, scene.DecalSeason, scene.Views),
                opened.StartingResearch, opened.Mission);
        }

        // The world's terrain with the server's heights, navigation tags,
        // materials and water, which the editor's brush changes in place.
        internal static WorldTerrainBlueprint Edited(EntityManager entities, WorldTerrainBlueprint terrain)
        {
            using EntityQuery terrainQuery = entities.CreateEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
            using EntityQuery mapQuery = entities.CreateEntityQuery(ComponentType.ReadOnly<C3NavigationMap>());
            ref C3CombatTerrainBlob heights = ref terrainQuery.GetSingleton<C3CombatTerrain>().Blob.Value;
            ref C3NavigationMapBlob map = ref mapQuery.GetSingleton<C3NavigationMap>().Blob.Value;
            // The editor's painted materials, or the blueprint's.
            WorldTerrainCell[] cells = (WorldTerrainCell[])C3TerrainEditAuthority.Materials(entities, terrain, keep: false).Clone();
            return new WorldTerrainBlueprint(terrain.Width, terrain.Height, heights.Heights.ToArray(), cells,
                terrain.NavigationWidth, terrain.NavigationHeight, terrain.NavigationCellSize,
                terrain.NavigationRowDirection, map.Tags.ToArray(), C3TerrainEditAuthority.Water(entities, terrain),
                terrain.WaterSurfaceOffset);
        }

        // Writes a map, replacing one at path in one step. Its metadata
        // holds what the map list reads: the name, description, author and
        // its players, the sides with a start. Off the main thread. addons:
        // the installed ones, which the map's rules name. history: the file
        // holding the editor's map history, its pinned snapshots, which the
        // map keeps beside its own (C3EditorHistory). autosave: an
        // autosave's map name and its snapshot's map (Autosave).
        public static C3MatchMeta Write(
            (C3MatchWorld World, IReadOnlyList<(string Entry, byte[] Bytes)> Snapshot, C3SidTable Sids, ulong Tick,
                string Description, string Author, C3MatchMinimap.Snapshot? Minimap) map,
            string path, byte[]? minimap, byte[]? preview, C3Runtime.C3AddonRegistry addons, string? history = null,
            (string Name, C3SnapshotMap Map)? autosave = null, byte[]? screenshot = null, byte[]? recorder = null)
        {
            C3MatchWorld world = map.World;
            C3MatchMeta meta = new()
            {
                kind = Kind, name = autosave?.Name ?? world.Name, description = map.Description, author = map.Author,
                build = C3Runtime.C3Build.Commit, ticksPerSecond = world.Blueprint.Timing.SimulationTicksPerSecond,
                finished = true, date = DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
                map = new C3MatchMap { width = world.Blueprint.Terrain.Width, height = world.Blueprint.Terrain.Height },
                players = world.Blueprint.Participants.Where(player => !C3MercenaryPlayer.Is(player))
                    .Select(player => new C3MatchFilePlayer
                    {
                        slot = (int)player.SlotId.Value, country = player.CountrySid, color = player.Color, team = player.Team
                    }).ToArray()
            };
            meta.addons = C3MatchAddons.Requirements(addons, world.Rules.Addons);
            meta.AddSection(C3MatchWorldCodec.Section);
            meta.AddSection(C3WorldSnapshot.Section);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            string temporary = path + ".tmp";
            C3MatchFiles.Delete(temporary);
            try
            {
                using (var writer = new C3MatchContainerWriter(temporary, meta))
                {
                    writer.Transaction(file =>
                    {
                        file.WriteSids(map.Sids);
                        foreach ((string entry, byte[] bytes) in C3MatchWorldCodec.Encode(world)) file.Append(entry, bytes);
                        if (recorder != null) file.Append(C3ReplayRecorderPart.Entry, recorder);
                        if (screenshot != null) C3MatchContainer.AppendImage(file.Database, "screenshot", 0, screenshot);
                        if (minimap != null) C3MatchContainer.AppendImage(file.Database, "minimap", 0, minimap);
                        if (map.Minimap != null)
                        {
                            var encoded = C3MatchMinimap.Encode(map.Minimap);
                            file.Append(C3MatchMinimap.Entry(0, "overlay"), encoded.Overlay);
                            file.Append(C3MatchMinimap.Entry(0, "fog"), encoded.Fog);
                        }
                        if (preview != null) C3MatchContainer.WritePreview(file.Database, preview);
                    });
                    C3MatchRules startingRules = MatchRules(world.Rules.Resources).WithWorldObjectLimit(world.Rules.WorldObjectLimit);
                    writer.Snapshot(map.Snapshot, map.Tick, null, C3SnapshotKind.Save, startingRules);
                    if (autosave is { Map: var kept }) writer.Attach(map.Tick, kept);
                    if (history != null) C3MatchContainer.CopyPinned(writer.Database, history);
                    meta = writer.Meta;
                }

                C3MatchFiles.DeleteSidecars(path);
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
                return meta;
            }
            catch
            {
                C3MatchFiles.Delete(temporary);
                throw;
            }
        }

        // Off the main thread. The editor can list unreadable maps for removal.
        public static List<C3MatchListing> List(string directory, bool includeUnreadable = false) =>
            C3MatchFiles.List(directory, quiet: true, cached: true)
                .Where(listing => IsMap(listing.Path) && (listing.Problem == null ? listing.Meta.kind == Kind : includeUnreadable))
                .ToList();

        // Whether a match may start from the listed map: it needs start
        // markers for two players.
        public static bool Playable(C3MatchListing map) => map.Meta.players.Length >= 2;

        // The map's minimap terrain, which a room previews. Off the main thread.
        public static byte[]? Minimap(string path)
        {
            using C3MatchContainerReader archive = C3MatchContainerReader.Open(path);
            return archive.Contains(C3MatchContainer.MinimapEntry) ? archive.Read(C3MatchContainer.MinimapEntry) : null;
        }
    }
}
