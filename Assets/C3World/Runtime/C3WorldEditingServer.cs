// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace C3World
{
    internal sealed class C3WorldEditingServer : IDisposable
    {
        private readonly C3ServerSession session;
        private readonly C3NetworkTransportSystem transport;
        private EntityQuery clock;
        private EntityQuery matchTime;
        private EntityQuery rules;
        private EntityQuery teams;
        private EntityQuery ledgers;
        private EntityQuery matchSky;
        private bool started;
        private readonly Dictionary<int, (ulong Tick, int Frame)> controlSideTicks = new();
        // When the last brush step applied, in ticks and real seconds: steps
        // come at most BrushStepsPerSecond of either, so a paused match
        // still takes them.
        private (ulong Tick, float Seconds)? brushStep;
        private const float BrushStepsPerSecond = 15f;
        private readonly C3ObjectEditAuthority objectEdits;
        private C3MatchRules sentRules;
        private C3ControlSet sentBalloons, sentRevealed;
        private bool hasWorldView;
        private int editDepth;
        private bool editDirty, editState;

        internal C3ObjectEditAuthority.History CaptureHistory() => objectEdits.CaptureHistory();

        internal C3ObjectEditReply RestoreHistory(C3ObjectEditAuthority.History history) =>
            objectEdits.RestoreHistory(history);

        // Each side's start (C3MapState.Starts), from the opened map's territory.
        internal IReadOnlyDictionary<PlayerSlotId, float2> Starts => Map.Starts;

        internal void SetStart(PlayerSlotId side, float2? at)
        {
            objectEdits.SetStart(side, at);
            MapEdited();
        }

        // What the editor set on the map beside its world: the map editor's,
        // which outlives this server.
        internal C3MapState Map => session.Options.Map;

        // A side's research completed at the start (C3ObjectEditAuthority.EditResearch).
        internal C3ResearchId[] Researched(PlayerSlotId side) =>
            session.World.GetExistingSystemManaged<C3ResearchSystem>().Completed(side.Value);

        internal C3ObjectEditReply EditResearch(PlayerSlotId side, IReadOnlyCollection<C3ResearchId> research, bool completed)
        {
            C3ObjectEditReply reply = objectEdits.EditResearch(session.World.EntityManager, side, research, completed);
            MapEdited();
            return reply;
        }

        // The map's description and author, as its Environment page sets them.
        internal void SetProperties(string description, string author)
        {
            Map.Description = description;
            Map.Author = author;
            MapEdited(state: false);
        }

        // The map's start views (C3MapFiles.Views), as the editor sets them.
        internal void EditViews(IWorldSource source, Action<C3MapViews> edit)
        {
            edit(C3MapFiles.Views(session, source));
            MapEdited(state: false);
        }

        internal void SetStartingSet(PlayerSlotId side, C3StartingSetMode mode)
        {
            Map.StartingSets[side] = mode;
            MapEdited();
        }

        // The starts with their sides' Starting set, as a map keeps them.
        internal IEnumerable<C3TerritoryStart> TerritoryStarts => Starts.Select(start => new C3TerritoryStart(start.Key,
            start.Value, Map.StartingSets.GetValueOrDefault(start.Key)));

        internal C3ObjectEditReply EditStarts(IReadOnlyList<(PlayerSlotId Side, float2? To)> changes)
        {
            C3ObjectEditReply reply = objectEdits.EditStarts(changes);
            MapEdited();
            return reply;
        }

        private C3WorldEditingServer(C3ServerSession session, C3NetworkTransportSystem transport)
        {
            this.session = session;
            this.transport = transport;
            objectEdits = new C3ObjectEditAuthority(Map.Starts);
        }

        // Binds queries, seeds shared map state if not yet seeded, and
        // subscribes to transport and player events. On a swap (replacing),
        // RebaseSky waits until the swap commits so a failed build cannot
        // mutate the shared sky.
        internal static C3WorldEditingServer Start(C3ServerSession session, C3NetworkTransportSystem transport,
            bool replacing)
        {
            var editing = new C3WorldEditingServer(session, transport);
            try
            {
                editing.Begin(replacing);
                return editing;
            }
            catch
            {
                editing.Dispose();
                throw;
            }
        }

        private void Begin(bool replacing)
        {
            started = true;
            EntityManager entities = session.World.EntityManager;
            clock = entities.CreateEntityQuery(ComponentType.ReadOnly<C3SimulationClock>());
            matchTime = entities.CreateEntityQuery(ComponentType.ReadOnly<C3MatchTime>());
            rules = entities.CreateEntityQuery(ComponentType.ReadOnly<C3MatchRuleSet>());
            teams = entities.CreateEntityQuery(ComponentType.ReadOnly<C3VisionTeam>());
            ledgers = entities.CreateEntityQuery(ComponentType.ReadOnly<C3PlayerResourceLedger>());
            sentRules = C3Rules.Live(entities, rules);
            // A replacement may serve a client holding the retired server's bootstrap.
            hasWorldView = replacing || sentRules.Cheats || sentRules.WorldObjectLimit.HasValue ||
                sentRules.Balloon == C3BalloonRule.With;
            Map.Seed(session.Bootstrap.Territory.Starts);
            // A launch that reads the map's scene seeds the sky first (C3MatchRuntime).
            Map.SeedSky(null, session.Bootstrap.Blueprint.Environment);
            matchSky = entities.CreateEntityQuery(ComponentType.ReadWrite<C3MatchSky>());
            // A save from before saves kept the sky has none: the match keeps
            // its sky from here on.
            if (matchSky.IsEmptyIgnoreFilter) entities.CreateSingleton(new C3MatchSky());
            // A continued match's server goes on with the sky its save kept;
            // a new one's starts from the map and the rules.
            C3MatchSky saved = matchSky.TryGetSingleton(out C3MatchSky kept) ? kept : default;
            // Without an explicit weather seed, the initial sky uses the
            // match's bot seed, named or drawn, so a console match played
            // again with that seed replays its sky; never
            // zero, a sky that does not vary.
            if (saved.Set != 0 && !Map.Authoring) Map.RestoreSky(saved.Sky);
            else
                Map.ApplyRules(C3Rules.Live(entities, rules), Map.WeatherSeed ?? SkySeed(),
                    session.Bootstrap.Blueprint.Environment.InitialDateTime.TimeOfDay.TotalHours);
            KeepSky();
            // A sky that varies by itself reaches every joiner.
            hasWorldView |= Map.Sky.Seed != 0;
            if (!replacing) RebaseSky();
            transport.Handle(C3Packets.ControlSide, OnControlSide);
            transport.Handle(C3Packets.PlaceObject, OnPlaceObject);
            transport.Handle(C3Packets.PlaceWall, OnPlaceWall);
            transport.Handle(C3Packets.WorldEdit, OnWorldEdit);
            transport.PeerConnected += OnPeerConnected;
            transport.Polled += OnPolled;
            transport.PeerDisconnected += OnPeerDisconnected;
            session.Players.Joined += OnJoined;
        }

        // Mixed, so the sky does not draw what the bots' first seat draws.
        private uint SkySeed()
        {
            int named = session.Options.BotSeed;
            uint seed = named != 0 ? (uint)named : session.World.GetExistingSystemManaged<C3Bot.C3BotSystem>().Seed;
            return (unchecked(seed * 2246822519u + 3266489917u) & int.MaxValue) | 1u;
        }

        internal void RebaseSky()
        {
            Map.RebaseSky(clock.GetSingleton<C3SimulationClock>().Tick);
            KeepSky();
        }

        // The match's sky where its saves find it (C3MatchSky); the map
        // editor's stays the map's.
        private void KeepSky()
        {
            if (Map.Authoring || !matchSky.TryGetSingletonEntity<C3MatchSky>(out Entity entity)) return;
            session.World.EntityManager.SetComponentData(entity, C3MatchSky.Of(Map.Sky));
        }

        // Direct in-process side control for the editor: no network round trip.
        internal bool SetControlledSide(int peer, PlayerSlotId side)
        {
            if (!session.Players.TryControlSide(peer, side)) return false;
            WorldChanged();
            return true;
        }

        private void OnControlSide(int peer, in C3SideControl message)
        {
            if (!FirstRequestThisTick(controlSideTicks, peer))
            {
                SendControlledSide(peer, false, default);
                WorldChanged();
                return;
            }
            bool accepted = session.Players.TryControlSide(peer, message.Side);
            SendControlledSide(peer, accepted, accepted ? message.Side : default);
            WorldChanged();
        }

        private void OnJoined(int player)
        {
            // Rejoining retains the chosen side; the credential still names the original player.
            if (session.Players.PeerFor(player) is not int peer) return;
            PlayerSlotId side = session.Players.ControlledSide(peer);
            if (side.IsValid)
                SendControlledSide(peer, true, side);
        }

        // Share the resource/economy lane: old-side state arrives before this
        // acknowledgement, and the new side's state after it.
        private void SendControlledSide(int peer, bool accepted, PlayerSlotId side)
        {
            C3WireWriter writer = new(16, Allocator.Temp);
            try
            {
                C3SideControlCodec.WriteReply(ref writer, accepted, side);
                C3NetworkOutbox.Enqueue(session.World.EntityManager, C3NetworkPacketKind.SideControlled, C3NetworkTarget.Peer, peer, ref writer);
            }
            finally { writer.Dispose(); }
        }

        private void OnPlaceObject(int peer, in C3ObjectPlacement message)
        {
            C3ObjectPlacementReply reply;
            EntityManager entities = session.World.EntityManager;
            var receiver = session.World.GetExistingSystemManaged<C3AuthorityCommandReceiverSystem>();
            bool positionsValid = true;
            foreach (float2 position in message.Positions) positionsValid &= receiver.PositionOnMap(position);
            if (!MayPlace(peer, message.Side) || !positionsValid)
                reply = new C3ObjectPlacementReply(C3ObjectPlacementResult.Forbidden);
            else
            {
                var placed = new List<ulong>();
                reply = C3ObjectPlacementAuthority.Place(entities, session.Bootstrap, message, placed);
                // The editor selects every object placed.
                if (reply.Result == C3ObjectPlacementResult.Placed)
                {
                    reply = new C3ObjectPlacementReply(reply.Result, placed.ToArray());
                    objectEdits.Placed(entities, placed);
                    MapEdited();
                }
            }
            transport.SendOutOfBand(peer, C3ObjectPlacementCodec.Reply(reply));
        }

        // The editor's in-process client calls these between ticks
        // (C3WorldEditingClient); patched gets each terrain patch, applied
        // from the next tick on.
        internal C3ObjectEditReply Edit(in C3ObjectEdit edit, Action<C3TerrainPatch> patched)
        {
            C3ObjectEditReply reply = objectEdits.Apply(session.World.EntityManager, session.Bootstrap, edit, region =>
            {
                (C3TerrainPatch patch, C3TerrainPatch before) = C3TerrainEditAuthority.Set(session.World.EntityManager,
                    session.Bootstrap.Blueprint.Terrain, clock.GetSingleton<C3SimulationClock>().Tick + 1, region);
                TerrainPatched(patch, patched);
                return before;
            }, session.Options.Install);
            if (reply.Applied) MapEdited();
            return reply;
        }

        // What a pattern placed there would set, without setting it (its ghost).
        internal List<C3TerrainPatch> PatternTerrain(C3MapGenerator.GeneratorPattern pattern, int2 placement,
            string gameRoot, C3CellSeason shown) =>
            C3PatternPlacement.Terrain(session.World.EntityManager, session.Bootstrap.Blueprint.Terrain, pattern, placement, 0,
                gameRoot, shown);

        // A pattern placed with its terrain (C3PatternPlacement.Terrain), then
        // its objects, as one undo entry. The objects come last, standing on
        // the ground the terrain shapes, as the generator stamps them: a
        // terrain patch carries no scenery, and a replica bound after it takes
        // the height it was placed at. With its terrain the scenery standing
        // in its footprint goes first (C3PatternPlacement.Footprint): trees,
        // bushes, grass and stones, not deposits, units or buildings.
        internal C3ObjectEditReply PlacePattern(C3MapGenerator.GeneratorPattern pattern, int2 placement, C3EditedObject[] objects,
            string gameRoot, C3CellSeason shown, Action<C3TerrainPatch> patched)
        {
            using Scope _ = EditScope();
            EntityManager entities = session.World.EntityManager;
            ulong tick = clock.GetSingleton<C3SimulationClock>().Tick + 1;
            List<C3TerrainPatch> regions = C3PatternPlacement.Terrain(entities, session.Bootstrap.Blueprint.Terrain, pattern, placement,
                tick, gameRoot, shown);
            // A lake holds its water over the ground it is dug into (C3TerrainEditAuthority.LakeCells).
            float ground = Ground(new float2(placement.x, -placement.y));
            ulong[] under = SceneryIn(C3PatternPlacement.Footprint(pattern, placement));
            bool cleared = under.Length != 0 && Edit(new C3ObjectEdit(C3ObjectEditKind.Delete, ids: under), patched).Applied;
            bool joins = cleared, terrain = false;
            foreach (C3TerrainPatch region in regions)
            {
                (C3TerrainPatch patch, C3TerrainPatch before) = C3TerrainEditAuthority.Set(entities,
                    session.Bootstrap.Blueprint.Terrain, tick, region);
                TerrainPatched(patch, patched);
                objectEdits.Terrain(before, joins);
                joins = terrain = true;
            }
            C3ObjectEditReply reply = Edit(new C3ObjectEdit(C3ObjectEditKind.Place, objects, joins: joins), patched);
            if (cleared && !reply.Applied) reply = new C3ObjectEditReply(true, Array.Empty<ulong>(), true, false);
            // A lake's ground lies under the water level: the water comes with
            // it, and takes the scenery its cells hold past the footprint (its
            // smoothed rim), not the template's own.
            if (regions.Count != 0 && C3PatternPlacement.Lake(gameRoot, pattern) &&
                C3TerrainEditAuthority.Lake(entities, session.Bootstrap.Blueprint.Terrain, C3PatternPlacement.Bed(pattern, placement,
                    new int2(session.Bootstrap.Blueprint.Terrain.Width, session.Bootstrap.Blueprint.Terrain.Height)), ground,
                    session.Options.Install)
                is { Patch: { } lake } flood)
            {
                (C3TerrainPatch patch, C3TerrainPatch before) = C3TerrainEditAuthority.Set(entities,
                    session.Bootstrap.Blueprint.Terrain, tick, lake);
                TerrainPatched(patch, patched);
                objectEdits.Terrain(before, joins);
                joins = terrain = true;
                ulong[] flooded = SceneryIn(Original(flood.Cells)).Except(reply.Ids).ToArray();
                if (flooded.Length != 0) Edit(new C3ObjectEdit(C3ObjectEditKind.Delete, ids: flooded, joins: true), patched);
            }
            if (terrain) MapEdited();
            return reply.Applied || !terrain ? reply : new C3ObjectEditReply(true, Array.Empty<ulong>(), true, false);
        }

        // The scenery a placement there would take (PlacePattern): in its
        // footprint, and on the terrain cells its lake floods, which its ghost
        // finds (C3PatternTerrainGhost); its ghost hides them.
        internal ulong[] PatternClears(C3MapGenerator.GeneratorPattern pattern, int2 placement, IReadOnlyList<int2> flooded)
        {
            HashSet<int2> cells = C3PatternPlacement.Footprint(pattern, placement);
            cells.UnionWith(Original(flooded));
            return SceneryIn(cells);
        }

        // The ground's height at a point (Unity's x and z).
        internal float Ground(float2 at)
        {
            using EntityQuery query = session.World.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
            return C3CombatMath.TerrainHeight(ref query.GetSingleton<C3CombatTerrain>().Blob.Value, at);
        }

        // Terrain cells (rows from the south) in the original's coordinates.
        private HashSet<int2> Original(IEnumerable<int2> cells)
        {
            int2 half = new int2(session.Bootstrap.Blueprint.Terrain.Width, session.Bootstrap.Blueprint.Terrain.Height) / 2;
            return new HashSet<int2>(cells.Select(cell => new int2(cell.x - half.x, half.y - cell.y - 1)));
        }

        // The scenery standing in these cells (original coordinates, Unity's x, -z): not deposits.
        private ulong[] SceneryIn(HashSet<int2> cells)
        {
            EntityManager entities = session.World.EntityManager;
            using EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityIdentity>(),
                ComponentType.ReadOnly<Unity.Transforms.LocalTransform>(), ComponentType.ReadOnly<C3Objects.C3Environment>(),
                ComponentType.Exclude<C3ResourceDeposit>());
            using NativeArray<Entity> found = query.ToEntityArray(Allocator.Temp);
            var ids = new List<ulong>();
            foreach (Entity entity in found)
            {
                float3 at = entities.GetComponentData<Unity.Transforms.LocalTransform>(entity).Position;
                if (cells.Contains((int2)math.floor(new float2(at.x, -at.z))))
                    ids.Add(entities.GetComponentData<WorldEntityIdentity>(entity).Id.Value);
            }
            return ids.ToArray();
        }

        internal C3ObjectEditReply SetStates(ulong[] ids, C3ObjectStateField field, float value, bool joins, bool record = true)
        {
            C3ObjectEditReply reply = objectEdits.SetStates(session.World.EntityManager, session.Bootstrap, ids, field, value, joins,
                record);
            if (reply.Applied) MapEdited();
            return reply;
        }

        internal C3ObjectEditReply SetFields(ulong[] ids, Type component, string path, string value)
        {
            C3ObjectEditReply reply = objectEdits.SetFields(session.World.EntityManager, ids, component, path, value);
            if (reply.Applied) MapEdited();
            return reply;
        }

        internal HashSet<Type> ComponentsOf(ulong id) => C3ObjectEditAuthority.ComponentsOf(session.World.EntityManager, id);

        // The history state when the step began an undo entry.
        internal C3ObjectEditReply? Brush(in C3TerrainBrush brush, Action<C3TerrainPatch> patched)
        {
            C3SimulationClock time = clock.GetSingleton<C3SimulationClock>();
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (brushStep is { } last &&
                time.Tick < last.Tick + (ulong)math.max(1f, time.TicksPerSecond / BrushStepsPerSecond) &&
                now - last.Seconds < 1f / BrushStepsPerSecond) return null;
            brushStep = (time.Tick, now);
            return Stroke(brush, patched);
        }

        // A brush step at once, as a script lays terrain out: no pace between steps.
        internal C3ObjectEditReply? Stroke(in C3TerrainBrush brush, Action<C3TerrainPatch> patched)
        {
            using Scope _ = EditScope();
            C3SimulationClock time = clock.GetSingleton<C3SimulationClock>();
            if (C3TerrainEditAuthority.Apply(session.World.EntityManager, session.Bootstrap.Blueprint.Terrain,
                    time.Tick + 1, brush, session.Options.Install, session.Options.Editor.Chance) is not { } step) return null;
            TerrainPatched(step.Patch, patched);
            C3ObjectEditReply? reply = objectEdits.Terrain(step.Before, brush.Joins);
            MapEdited();
            // Scenery never stands on water (the generator's collision mask keeps it off):
            // what the step flooded goes, in the stroke's undo entry.
            if (brush.Mode is C3TerrainBrushMode.Water or C3TerrainBrushMode.Dry && Drowned(brush) is { Length: > 0 } drowned)
                Edit(new C3ObjectEdit(C3ObjectEditKind.Delete, ids: drowned, joins: true), patched);
            // Leaf trees have no winter art: the generator drops them from
            // winter ground, and so does painting it winter, in the stroke's undo entry.
            if (brush.Mode == C3TerrainBrushMode.Season && brush.Painting == C3CellSeason.Winter &&
                LeafTrees(brush) is { Length: > 0 } leafy)
                Edit(new C3ObjectEdit(C3ObjectEditKind.Delete, ids: leafy, joins: true), patched);
            return reply;
        }

        // Navigation cells (indices into the map's tags) set to the tags by
        // hand, as the passability brush sets them, from the next tick on.
        internal void Retag(int[] cells, int[] tags, Action<C3TerrainPatch> patched)
        {
            ulong tick = clock.GetSingleton<C3SimulationClock>().Tick + 1;
            var region = new C3TerrainPatch(tick, int2.zero, int2.zero, Array.Empty<float>(), cells, tags);
            TerrainPatched(C3TerrainEditAuthority.Set(session.World.EntityManager, session.Bootstrap.Blueprint.Terrain, tick, region).Patch,
                patched);
            MapEdited();
        }

        private ulong[] LeafTrees(in C3TerrainBrush brush)
        {
            EntityManager entities = session.World.EntityManager;
            using EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityIdentity>(),
                ComponentType.ReadOnly<WorldContentReference>(), ComponentType.ReadOnly<Unity.Transforms.LocalTransform>(),
                ComponentType.ReadOnly<C3Objects.C3Environment>());
            using var found = query.ToEntityArray(Unity.Collections.Allocator.Temp);
            var leafy = new List<ulong>();
            C3Gameplay.C3Scenery scenery = session.Bootstrap.Catalogs.Construction.Scenery;
            foreach (Entity entity in found)
            {
                float3 at = entities.GetComponentData<Unity.Transforms.LocalTransform>(entity).Position;
                if (math.distance(at.xz, brush.Center) > brush.Radius) continue;
                string content = session.Bootstrap.Catalog.Content(entities.GetComponentData<WorldContentReference>(entity).Id).Value;
                if (scenery.WinterDrops(content.Split('/')[^1]))
                    leafy.Add(entities.GetComponentData<WorldEntityIdentity>(entity).Id.Value);
            }
            return leafy.ToArray();
        }

        private ulong[] Drowned(in C3TerrainBrush brush)
        {
            EntityManager entities = session.World.EntityManager;
            using EntityQuery mapQuery = entities.CreateEntityQuery(ComponentType.ReadOnly<C3Navigation.C3NavigationMap>());
            using EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityIdentity>(),
                ComponentType.ReadOnly<Unity.Transforms.LocalTransform>(), ComponentType.ReadOnly<C3Objects.C3Environment>());
            ref C3Navigation.C3NavigationMapBlob map = ref mapQuery.GetSingleton<C3Navigation.C3NavigationMap>().Blob.Value;
            using var found = query.ToEntityArray(Unity.Collections.Allocator.Temp);
            var drowned = new List<ulong>();
            foreach (Entity entity in found)
            {
                float3 at = entities.GetComponentData<Unity.Transforms.LocalTransform>(entity).Position;
                if (math.distance(at.xz, brush.Center) > brush.Radius ||
                    !C3Navigation.C3NavigationMapQueries.TryWorldToCell(ref map, at, out C3Navigation.C3NavigationCell cell)) continue;
                int tag = map.Tags[cell.Row * map.Width + cell.Column];
                if (tag is C3Navigation.C3NavigationTraversalProfiles.WaterTag or C3Navigation.C3NavigationTraversalProfiles.WaterBorderTag)
                    drowned.Add(entities.GetComponentData<WorldEntityIdentity>(entity).Id.Value);
            }
            return drowned.ToArray();
        }

        private void TerrainPatched(in C3TerrainPatch patch, Action<C3TerrainPatch> patched)
        {
            patched(patch);
            Map.TerrainEdited();
        }

        // Walls share the object placements' one request per tick.
        private void OnPlaceWall(int peer, in C3WallPlacement message)
        {
            C3ObjectPlacementReply reply;
            if (!MayPlace(peer, message.Side) ||
                !session.World.GetExistingSystemManaged<C3AuthorityCommandReceiverSystem>().ValidWall(message.Cells))
                reply = new C3ObjectPlacementReply(C3ObjectPlacementResult.Forbidden);
            else
            {
                var construction = session.World.GetExistingSystemManaged<C3Gameplay.C3ConstructionPlacementSystem>();
                C3ConstructionPlacementResult result = construction.PlaceCompleteWall(message.Side.Value,
                    message.Definition, message.Cells, clock.GetSingleton<C3SimulationClock>().Tick, out ulong[] pieces);
                if (result == C3ConstructionPlacementResult.Valid)
                {
                    reply = new C3ObjectPlacementReply(C3ObjectPlacementResult.Placed, pieces);
                    MapEdited();
                }
                else
                {
                    reply = new C3ObjectPlacementReply(C3ObjectPlacementResult.Blocked);
                }
            }
            transport.SendOutOfBand(peer, C3ObjectPlacementCodec.Reply(reply));
        }

        private bool MayPlace(int peer, PlayerSlotId side) =>
            MayCheat(peer, out C3ControlSet controls) && controls.Contains(side);

        // A spectator controls nothing, so it never cheats, unless it is the
        // match's only person (C3MatchPlayersServer.Alone): its edits of the
        // world need no side, its placements still the side it took.
        private bool MayCheat(int peer, out C3ControlSet controls)
        {
            EntityManager entities = session.World.EntityManager;
            controls = default;
            if (!session.Rules.Cheats || !transport.TryGetConnection(peer, out Entity connection) ||
                !entities.HasComponent<C3NetworkLiveReplication>(connection)) return false;
            controls = entities.GetComponentData<C3ConnectionPlayer>(connection).Controls;
            return !controls.IsEmpty || session.Players.Alone;
        }

        // A rule changes as on Continue (C3Rules.Change). The fog
        // is the server's: vision reads the rule and the balloons on its next
        // step (C3VisionTeam.RevealedUnder). The rest is each
        // client's presentation, which every peer gets, with the fog state;
        // a change of nothing only answers the asking peer.
        private void OnWorldEdit(int peer, in C3WorldEdit change)
        {
            if (!MayCheat(peer, out _)) return;
            if (change.Equals(default(C3WorldEdit))) transport.SendOutOfBand(peer, State(Fog(session.Rules)));
            else Apply(change);
        }

        // The authority's edit, or a validated player's request, told to every peer.
        internal void Apply(in C3WorldEdit change)
        {
            // A preset's value must be a row of the match's presets.
            C3MatchPresets presets = C3WorldCatalogAccess.Get(session.World.EntityManager).Presets;
            if (change.RuleKey is { } key && (key == C3MatchRules.WorldObjectLimitKey ||
                    C3ContentSelects.IsSelect(key) || !C3MatchRules.FindRule(key).IsPreset ||
                    presets.Has(key, change.RuleValue)))
            {
                // A select's value that bans changes the bans (C3ContentSelects).
                C3MatchRules current = C3Rules.Live(session.World.EntityManager);
                Dictionary<string, string> shown = C3ContentSelects.Settings(current, presets);
                shown[key] = change.RuleValue;
                Dictionary<string, string> changes = C3ContentSelects.Rules(shown, presets).ContinueMap();
                changes.Remove("resources");
                C3Rules.Change(session.World.EntityManager, current.Continued(changes, fromMap: false));
            }
            if (change.BalloonPlayer is { } player)
            {
                DynamicBuffer<C3VisionTeam> groups =
                    session.World.EntityManager.GetBuffer<C3VisionTeam>(teams.GetSingletonEntity());
                for (int index = 0; index < groups.Length; index++)
                {
                    C3VisionTeam team = groups[index];
                    if (team.PlayerSlot != player.Value) continue;
                    team.Revealed = change.Balloon;
                    groups[index] = team;
                }
            }
            if (change.ResourcePlayer is { } owner) SetResource(owner, change.ResourceKind, change.ResourceAmount);
            Map.ApplySky(change, clock.GetSingleton<C3SimulationClock>().Tick,
                session.Bootstrap.Blueprint.Timing.SimulationTicksPerSecond,
                session.Bootstrap.Blueprint.Environment.InitialDateTime.TimeOfDay.TotalHours);
            KeepSky();
            MapEdited(change.ResourcePlayer != null || change.BalloonPlayer != null || change.RuleKey != null);
            Broadcast(Fog(session.Rules));
        }

        // A recording keeps the full fog state for each country's view. A
        // live player without cheats receives the rules and public reveals.
        private byte[] State(C3FogState fog, bool recording = false)
        {
            ulong tick = clock.GetSingleton<C3SimulationClock>().Tick;
            if (!fog.Rules.Cheats)
            {
                if (!recording)
                    fog = new C3FogState(fog.Rules, default, fog.Rule == C3BalloonRule.With ? fog.Revealed : default);
                return C3WorldEditCodec.Set(Map.Sky, tick, fog, Array.Empty<C3PlayerResourceLedger>());
            }
            using NativeArray<C3PlayerResourceLedger> stocks = ledgers.ToComponentDataArray<C3PlayerResourceLedger>(Allocator.Temp);
            return C3WorldEditCodec.Set(Map.Sky, tick, fog, stocks.ToArray());
        }

        private C3FogState Fog(C3MatchRules matchRules)
        {
            uint revealed = Revealed(matchRules, out uint balloons);
            return new C3FogState(matchRules, C3ControlSet.FromMask(balloons), C3ControlSet.FromMask(revealed));
        }

        internal C3FogState? JoinerFog
        {
            get
            {
                if (teams.IsEmptyIgnoreFilter) return null;
                C3MatchRules live = C3Rules.Live(session.World.EntityManager, rules);
                return hasWorldView || !sentRules.Equals(live) ? Fog(live) : null;
            }
        }

        internal void BroadcastState()
        {
            if (JoinerFog is { } fog) Broadcast(fog);
        }

        // A joiner gets the sky, rules and fog as edited, which its bootstrap
        // does not carry.
        private void OnPeerConnected(int peer)
        {
            if (JoinerFog is { } fog) transport.SendOutOfBand(peer, State(fog));
        }

        private void OnPolled()
        {
            if (teams.IsEmptyIgnoreFilter) return;
            C3MatchRules live = C3Rules.Live(session.World.EntityManager, rules);
            bool rulesChanged = !sentRules.Equals(live);
            if (!hasWorldView && !rulesChanged) return;
            C3FogState fog = Fog(live);
            if (rulesChanged || fog.Revealed != sentRevealed || fog.Balloons != sentBalloons)
                Broadcast(fog);
        }

        private void Broadcast(C3FogState fog)
        {
            C3MatchRules previous = sentRules;
            hasWorldView = true;
            sentRules = fog.Rules;
            sentRevealed = fog.Revealed;
            sentBalloons = fog.Balloons;
            session.Players.RulesChanged(previous, fog.Rules);
            session.Control.PauseRuleChanged(previous.Pauses);
            byte[]? recordingPacket = !fog.Rules.Cheats && !fog.Balloons.IsEmpty ? State(fog, recording: true) : null;
            transport.BroadcastOutOfBand(State(fog), recordingPacket);
        }

        // The players with a balloon of their own, and those whose group
        // sees the whole map under the rule (C3VisionTeam.RevealedUnder).
        private uint Revealed(C3MatchRules matchRules, out uint balloons)
        {
            balloons = 0;
            DynamicBuffer<C3VisionTeam> groups = session.World.EntityManager.GetBuffer<C3VisionTeam>(teams.GetSingletonEntity(), true);
            ulong revealedGroups = 0;
            foreach (C3VisionTeam team in groups)
            {
                if (team.Revealed) balloons |= C3ControlSet.Bit(team.PlayerSlot);
                if (team.RevealedUnder(matchRules.Balloon)) revealedGroups |= 1UL << team.Team;
            }
            uint revealed = 0;
            foreach (C3VisionTeam team in groups)
                if ((revealedGroups & 1UL << team.Team) != 0) revealed |= C3ControlSet.Bit(team.PlayerSlot);
            return revealed;
        }

        // Replication sends the new stock to whoever sees that player's.
        private void SetResource(PlayerSlotId owner, C3ResourceKind kind, int amount)
        {
            EntityManager entities = session.World.EntityManager;
            using NativeArray<Entity> players = ledgers.ToEntityArray(Allocator.Temp);
            foreach (Entity player in players)
            {
                C3PlayerResourceLedger ledger = entities.GetComponentData<C3PlayerResourceLedger>(player);
                if (ledger.PlayerSlot != owner.Value) continue;
                int difference = amount - ledger.Available(kind);
                if (difference == 0) return;
                if (difference > 0) ledger.Credit(kind, difference);
                else ledger.DebitUpTo(kind, -difference);
                entities.SetComponentData(player, ledger);
                C3EconomyAuthority.MarkResourcesDirty(entities, player, clock.GetSingleton<C3SimulationClock>().Tick);
                return;
            }
        }

        // One request a tick, or a frame while the match is paused (the
        // editor's Edit mode), whose tick never ends.
        private bool FirstRequestThisTick(Dictionary<int, (ulong Tick, int Frame)> requestTicks, int peer)
        {
            ulong tick = clock.GetSingleton<C3SimulationClock>().Tick;
            int frame = UnityEngine.Time.frameCount;
            if (requestTicks.TryGetValue(peer, out (ulong Tick, int Frame) previous) && previous.Tick == tick &&
                (!Paused || previous.Frame == frame)) return false;
            requestTicks[peer] = (tick, frame);
            return true;
        }

        // A terrain kept beside a snapshot (C3SnapshotMap), in place of the
        // current: its heights, materials and water in one patch over where
        // they differ, then the navigation tags those do not derive. The
        // editor's own client gets the patches through patched, as a brush's;
        // no other peer does until it joins. No edit: the undo history does
        // not take it.
        internal void SetTerrain(WorldTerrainBlueprint target, Action<C3TerrainPatch> patched)
        {
            EntityManager entities = session.World.EntityManager;
            WorldTerrainBlueprint blueprint = session.Bootstrap.Blueprint.Terrain;
            WorldTerrainBlueprint current = C3MapFiles.Edited(entities, blueprint);
            if (target.Width != current.Width || target.Height != current.Height ||
                target.NavigationWidth != current.NavigationWidth || target.NavigationHeight != current.NavigationHeight)
                throw new InvalidOperationException("The terrain is not this map's size.");
            ulong tick = clock.GetSingleton<C3SimulationClock>().Tick + 1;
            int2 low = int.MaxValue, high = int.MinValue;
            for (int x = 0; x <= target.Width; x++)
                for (int y = 0; y <= target.Height; y++)
                    if (target.GetHeight(x, y) != current.GetHeight(x, y))
                    {
                        low = math.min(low, new int2(x, y));
                        high = math.max(high, new int2(x, y));
                    }
            int2 cellLow = int.MaxValue, cellHigh = int.MinValue;
            for (int x = 0; x < target.Width; x++)
                for (int y = 0; y < target.Height; y++)
                    if (!Same(target.GetCell(x, y), current.GetCell(x, y)))
                    {
                        cellLow = math.min(cellLow, new int2(x, y));
                        cellHigh = math.max(cellHigh, new int2(x, y));
                    }
            bool water = !target.WaterFields.SequenceEqual(current.WaterFields);
            if (math.all(low <= high) || math.all(cellLow <= cellHigh) || water)
            {
                int2 vertices = math.all(low <= high) ? high - low + 1 : int2.zero;
                var heights = new float[vertices.x * vertices.y];
                for (int x = 0; x < vertices.x; x++)
                    for (int y = 0; y < vertices.y; y++)
                        heights[x * vertices.y + y] = target.GetHeight(low.x + x, low.y + y);
                int2 painted = math.all(cellLow <= cellHigh) ? cellHigh - cellLow + 1 : int2.zero;
                var materials = new WorldTerrainCell[painted.x * painted.y];
                for (int x = 0; x < painted.x; x++)
                    for (int y = 0; y < painted.y; y++)
                        materials[x * painted.y + y] = target.GetCell(cellLow.x + x, cellLow.y + y);
                var region = new C3TerrainPatch(tick, vertices.x == 0 ? int2.zero : low, vertices, heights,
                    Array.Empty<int>(), Array.Empty<int>(), painted.x == 0 ? int2.zero : cellLow, painted, materials,
                    water ? target.WaterFields.ToArray() : null);
                TerrainPatched(C3TerrainEditAuthority.Set(entities, blueprint, tick, region).Patch, patched);
                current = C3MapFiles.Edited(entities, blueprint);
            }
            var cells = new List<int>();
            var tags = new List<int>();
            for (int row = 0; row < target.NavigationHeight; row++)
                for (int column = 0; column < target.NavigationWidth; column++)
                {
                    int tag = target.GetNavigationTag(column, row);
                    if (tag == current.GetNavigationTag(column, row)) continue;
                    cells.Add(row * target.NavigationWidth + column);
                    tags.Add(tag);
                }
            if (cells.Count == 0) return;
            var retag = new C3TerrainPatch(tick, int2.zero, int2.zero, Array.Empty<float>(), cells.ToArray(), tags.ToArray());
            TerrainPatched(C3TerrainEditAuthority.Set(entities, blueprint, tick, retag).Patch, patched);
        }

        private static bool Same(WorldTerrainCell a, WorldTerrainCell b) =>
            a.Material0 == b.Material0 && a.Material1 == b.Material1 && a.Material2 == b.Material2 &&
            a.Material3 == b.Material3 && a.Variant == b.Variant && a.Season == b.Season;

        private Scope EditScope() { editDepth++; return new Scope(this); }

        private readonly struct Scope : IDisposable
        {
            private readonly C3WorldEditingServer owner;
            public Scope(C3WorldEditingServer owner) => this.owner = owner;
            public void Dispose()
            {
                if (--owner.editDepth > 0 || !owner.editDirty) return;
                bool state = owner.editState;
                owner.editDirty = owner.editState = false;
                owner.FinishEdit(state);
            }
        }

        // state: an edit of what an entry of the map history holds (the world
        // snapshot, its terrain, starts and rules), not the sky's.
        private void MapEdited(bool state = true)
        {
            if (editDepth > 0) { editDirty = true; editState |= state; return; }
            FinishEdit(state);
        }

        private void FinishEdit(bool state)
        {
            Map.Edit(state);
            WorldChanged();
        }

        // An edit between ticks reaches the world and its peers without one.
        // A running world settles in its next tick.
        private void WorldChanged()
        {
            if (Paused) session.World.GetExistingSystemManaged<C3Gameplay.C3ServerSettleSystemGroup>()?.Changed();
        }

        private bool Paused => matchTime.GetSingleton<C3MatchTime>().IsPaused != 0;

        private void OnPeerDisconnected(int peer)
        {
            controlSideTicks.Remove(peer);
        }

        public void Dispose()
        {
            if (!started) return;
            started = false;
            transport.Unhandle(C3Packets.ControlSide, OnControlSide);
            transport.Unhandle(C3Packets.PlaceObject, OnPlaceObject);
            transport.Unhandle(C3Packets.PlaceWall, OnPlaceWall);
            transport.Unhandle(C3Packets.WorldEdit, OnWorldEdit);
            transport.PeerConnected -= OnPeerConnected;
            transport.Polled -= OnPolled;
            transport.PeerDisconnected -= OnPeerDisconnected;
            session.Players.Joined -= OnJoined;
            clock.Dispose();
            matchTime.Dispose();
            rules.Dispose();
            teams.Dispose();
            ledgers.Dispose();
        }
    }
}
