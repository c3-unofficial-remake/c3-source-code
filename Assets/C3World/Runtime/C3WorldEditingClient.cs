// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using C3Objects;
using C3Terrain;
using Unity.Entities;
using Unity.Mathematics;
using C3Replication;

namespace C3World
{
    // Side control and palette placement are independent of their UI.
    public sealed class C3WorldEditingClient : IDisposable
    {
        private readonly C3ClientSession session;
        private readonly C3NetworkTransportSystem transport;
        private readonly C3ClientReplicationReceiveSystem replication;
        private C3DepositTerrain? depositTerrain;

        private C3WorldEditingClient(C3ClientSession session, C3NetworkTransportSystem transport)
        {
            this.session = session;
            this.transport = transport;
            replication = session.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
        }

        // Follows side control, placements and world edits from here.
        internal static C3WorldEditingClient Start(C3ClientSession session, C3NetworkTransportSystem transport)
        {
            var started = new C3WorldEditingClient(session, transport);
            try
            {
                started.Begin();
                return started;
            }
            catch
            {
                started.Dispose();
                throw;
            }
        }

        private void Begin()
        {
            replication.SideControlled += OnSideControlled;
            transport.Handle(C3Packets.ObjectPlaced, OnObjectPlaced);
            transport.Handle(C3Packets.WorldEdited, OnWorldEdited);
            transport.RecordedViewReceived += OnRecordedView;
        }

        // The in-process server the editor's object edits and brushes call
        // between ticks (OfflineMatch); without one they do nothing.
        internal Func<C3ServerSession>? Server { get; set; }

        // Cheats are for the match's players; a spectator only watches,
        // unless it is the match's only person. A client playing a
        // recording in place edits nothing (C3InPlaceReplay).
        public bool Available => session.CheatsEnabled && !transport.PlaysRecording &&
            session.Players.Player is int player &&
            (session.Players.Roster.Players[player].Kind != C3PlayerKind.Spectator || session.Players.Alone);
        // The original's chat code for its cheats: "www" turns them on,
        // "www off" or "www false" off; anything else after it, on. Null for
        // any other line.
        public static bool? CheatsCode(string line)
        {
            string[] words = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0 || words[0] != "www") return null;
            return words.Length < 2 || !(words[1].Equals("off", StringComparison.OrdinalIgnoreCase) ||
                words[1].Equals("false", StringComparison.OrdinalIgnoreCase));
        }

        // The chat asked the cheats open or closed; the HUD takes the request.
        private bool? cheatsRequest;
        public void RequestCheats(bool open) => cheatsRequest = open;
        public bool? TakeCheatsRequest()
        {
            bool? request = cheatsRequest;
            cheatsRequest = null;
            return request;
        }

        public C3NationUnitId? PlacementDefinition { get; private set; }
        internal bool PlacingBalloon => PlacementDefinition is { } selected && IsBalloon(selected);
        private bool IsBalloon(C3NationUnitId definition) => definition.IsValid && session.Bootstrap != null &&
            definition.Equals(C3ObjectPalette.Balloon(C3WorldCatalogAccess.Get(session.World.EntityManager)));
        // Gameplay yaw in Unity degrees. The armed placement tool owns it so
        // preview and request use the same facing.
        public float PlacementFacing { get; private set; }
        public event Action? PlacementChanged;
        public void BeginPlacement(C3NationUnitId definition)
        {
            PlacementDefinition = definition;
            PlacementFacing = 0f;
            PlacementChanged?.Invoke();
        }
        public void CancelPlacement()
        {
            if (!PlacementDefinition.HasValue) return;
            PlacementDefinition = null;
            PlacementFacing = 0f;
            PlacementChanged?.Invoke();
        }
        public bool RotatePlacement(float degrees)
        {
            if (!PlacementDefinition.HasValue || !math.isfinite(degrees)) return false;
            float facing = (PlacementFacing + degrees) % 360f;
            if (!math.isfinite(facing)) return false;
            PlacementFacing = facing < 0f ? facing + 360f : facing;
            if (PlacementScenery != null) sceneryFacing = PlacementFacing;
            return true;
        }
        // Scenery arms as its environment object: env/<name>.
        public const string SceneryCountry = "env";
        // An object's variants: each placement takes one at random, turned
        // at random, as the original's maps vary them.
        public void BeginScenery(string[] variants)
        {
            if (!sceneryVariants.SequenceEqual(variants))
            {
                sceneryVariants = variants;
                sceneryIndex = 0;
                if (!RandomScenery) sceneryFacing = 0f;
            }
            if (RandomScenery) NextScenery();
            else if (variants.Length != 0)
            {
                PlacementFacing = sceneryFacing;
                ShowVariant(sceneryIndex);
            }
        }

        public bool RandomScenery { get; set; } = true;

        public void NextScenery()
        {
            if (!RandomScenery || sceneryVariants.Length == 0) return;
            PlacementFacing = (float)random.NextDouble() * 360f;
            sceneryFacing = PlacementFacing;
            ShowVariant(random.Next(sceneryVariants.Length));
        }

        // The next variant (step 1) or the previous one (-1), which the
        // ghost shows and a placement takes.
        public void CycleScenery(int step)
        {
            if (PlacementScenery is not { } current || sceneryVariants.Length == 0) return;
            int index = Array.IndexOf(sceneryVariants, current);
            ShowVariant(((index + step) % sceneryVariants.Length + sceneryVariants.Length) % sceneryVariants.Length);
        }

        private void ShowVariant(int index)
        {
            sceneryIndex = index;
            PlacementDefinition = new C3NationUnitId(SceneryCountry, sceneryVariants[index]);
            PlacementChanged?.Invoke();
        }

        private string[] sceneryVariants = Array.Empty<string>();
        private int sceneryIndex;
        private float sceneryFacing;
        private readonly System.Random random = new();
        public string? PlacementScenery => PlacementDefinition is { } definition &&
            definition.NationSid.ToString() == SceneryCountry ? definition.ObjectSid.ToString() : null;

        // A generator pattern (C3PatternPlacement) arms as pattern/<name>.
        public const string PatternCountry = "pattern";
        public void BeginPattern(string name) => BeginPatterns(new[] { name });
        // Several patterns: each placement takes one of them at random, the
        // ghost showing the one the next will take.
        public void BeginPatterns(IReadOnlyList<string> names)
        {
            patternChoices = names.ToArray();
            if (patternChoices.Length != 0) BeginPlacement(new C3NationUnitId(PatternCountry, Pick()));
        }

        public IReadOnlyList<string> PatternChoices => patternChoices;
        private string[] patternChoices = Array.Empty<string>();
        private string Pick() => patternChoices[random.Next(patternChoices.Length)];

        // After a placement: the next one's pattern, keeping the turn.
        public void NextPattern()
        {
            if (PlacementPattern == null || patternChoices.Length < 2) return;
            PlacementDefinition = new C3NationUnitId(PatternCountry, Pick());
            PlacementChanged?.Invoke();
        }
        public string? PlacementPattern => PlacementDefinition is { } definition &&
            definition.NationSid.ToString() == PatternCountry ? definition.ObjectSid.ToString() : null;
        // With its terrain a pattern stands on the cell grid, turned a
        // quarter at a time, and brings its heights, tiles and collision;
        // without, only its objects, anywhere at any angle.
        public bool PatternTerrain { get; set; } = true;
        // The season the edited map shows at a point (Unity metres;
        // C3Terrain.C3Heightmap.ShownAt): a pattern is laid in the one under
        // its centre, so its ghost changes as it crosses a border.
        public Func<float2, C3CellSeason>? SeasonAt { get; set; }
        private C3CellSeason PatternSeason(float2 at) => SeasonAt?.Invoke(at) ?? C3CellSeason.Summer;
        private C3CellSeason PatternSeason(int2 at) => PatternSeason(new float2(at.x, -at.y));
        private readonly Dictionary<(string, int), C3MapGenerator.GeneratorPattern?> patterns = new();

        // The generator's pattern groups, each with its patterns' names.
        public IReadOnlyList<(string Group, string[] Patterns)> PatternGroups() => C3PatternPlacement.Groups(GameRoot);

        private string GameRoot => ((C3ObjectCatalog)C3WorldCatalogAccess.Get(session.World.EntityManager).Objects).Assets.GameRoot;
        private C3Gameplay.C3Scenery Scenery => C3WorldCatalogAccess.Get(session.World.EntityManager).Construction.Scenery;

        // The pattern turned as the placement turns, and where it stands for
        // the pointer there: a whole vertex in the original's coordinates.
        private (C3MapGenerator.GeneratorPattern Pattern, int2 At)? PatternPose(string name, float2 pointer)
        {
            int quarters = PatternTerrain ? ((int)math.round(PlacementFacing / 90f) % 4 + 4) % 4 : 0;
            if (!patterns.TryGetValue((name, quarters), out C3MapGenerator.GeneratorPattern? pattern))
                patterns.Add((name, quarters), pattern = C3PatternPlacement.Files(GameRoot).TryLoadPattern(name, out var loaded)
                    ? loaded.Turned(quarters) : null);
            return pattern == null ? null : (pattern, (int2)math.round(new float2(pointer.x, -pointer.y)));
        }

        // The pattern's objects as a placement for the pointer there stands them.
        public List<C3EditedObject> PatternObjects(string name, float2 pointer)
        {
            if (PatternPose(name, pointer) is not { } pose) return new List<C3EditedObject>();
            if (PatternTerrain) return C3PatternPlacement.Objects(pose.Pattern, pose.At, PatternSeason(pose.At), Scenery);
            quaternion turn = quaternion.RotateY(math.radians(PlacementFacing));
            return C3PatternPlacement.Objects(pose.Pattern, 0f, PatternSeason(pointer), Scenery).ConvertAll(item =>
                item.At(pointer + math.rotate(turn, new float3(item.Position.x, 0f, item.Position.y)).xz, item.Yaw + PlacementFacing));
        }

        // The terrain a placement for the pointer there would set
        // (C3PatternPlacement.Terrain), for its ghost; null without its
        // terrain or when it would set none.
        internal List<C3TerrainPatch>? PatternTerrainPreview(string name, float2 pointer) =>
            PatternTerrain && Server?.Invoke() is { } server && PatternPose(name, pointer) is { } pose
                ? server.Editing.PatternTerrain(pose.Pattern, pose.At, GameRoot, PatternSeason(pose.At))
                : null;

        // Where scenery of this kind stands at a point (C3CombatMath.StandHeight),
        // for its ghosts: where its placement or move stands it.
        public float StandHeight(string sid, float2 at)
        {
            using EntityQuery query = session.World.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
            return C3CombatMath.StandHeight(ref query.GetSingleton<C3CombatTerrain>().Blob.Value, at,
                ((C3ObjectCatalog)C3WorldCatalogAccess.Get(session.World.EntityManager).Objects).Floats(sid));
        }

        internal float ShipHeight(float2 at) =>
            C3ObjectPlacementAuthority.Height(session.World.EntityManager, C3ObjectMedium.Water, at);

        // The scenery a placement for the pointer there would take, the
        // cells its lake floods given (C3WorldEditingServer.PatternClears).
        internal ulong[] PatternClears(string name, float2 pointer, IReadOnlyList<int2> flooded) =>
            PatternTerrain && Server?.Invoke() is { } server && PatternPose(name, pointer) is { } pose
                ? server.Editing.PatternClears(pose.Pattern, pose.At, flooded) : Array.Empty<ulong>();

        // A lake placed for the pointer there: its bed and the ground it is
        // dug into (C3TerrainEditAuthority.LakeCells); null for another template.
        internal (HashSet<int2> Bed, float Ground)? PatternLake(string name, float2 pointer) =>
            PatternTerrain && Server?.Invoke() is { } server && PatternPose(name, pointer) is { } pose && C3PatternPlacement.Lake(GameRoot, pose.Pattern)
                ? (C3PatternPlacement.Bed(pose.Pattern, pose.At, new int2(server.Bootstrap.Blueprint.Terrain.Width,
                    server.Bootstrap.Blueprint.Terrain.Height)), server.Editing.Ground(new float2(pose.At.x, -pose.At.y))) : null;

        // Where the placement for the pointer there stands, and how it turns:
        // the ghost's terrain changes only with these.
        public (string Name, int2 At, int Quarters)? PatternKey(string name, float2 pointer) =>
            PatternTerrain && PatternPose(name, pointer) is { } pose
                ? (name, pose.At, ((int)math.round(PlacementFacing / 90f) % 4 + 4) % 4) : null;

        // One undo entry: the scenery it replaces, its objects, and the terrain under them.
        public bool PlacePattern(string name, float2 pointer)
        {
            if (!Available || Server?.Invoke() is not { } server || PatternPose(name, pointer) is not { } pose) return false;
            C3EditedObject[] objects = PatternObjects(name, pointer).ToArray();
            if (!PatternTerrain) return objects.Length != 0 && Edit(new C3ObjectEdit(C3ObjectEditKind.Place, objects));
            Replied(server.Editing.PlacePattern(pose.Pattern, pose.At, objects, GameRoot, PatternSeason(pose.At), Patched));
            return true;
        }

        // The editor's object tools (select any object, move, turn, delete,
        // copy and paste, undo), on while the cheats window is open.
        public bool Tools { get; set; }

        // The start tool (C3EditorObjectTool): the side whose start a click sets.
        public PlayerSlotId? PlacingStart { get; set; }

        // The shared map state on the in-process server; null without one.
        internal C3MapState? Map => Server?.Invoke()?.Editing.Map;

        // A terrain kept beside a snapshot (C3SnapshotMap), on the server and here.
        internal void RestoreTerrain(WorldTerrainBlueprint terrain)
        {
            if (Server?.Invoke() is { } server) server.Editing.SetTerrain(terrain, Patched);
        }

        // Each side's start (C3WorldEditingServer.Starts).
        public IReadOnlyDictionary<PlayerSlotId, float2> Starts =>
            Server?.Invoke() is { } server ? server.Editing.Starts : new Dictionary<PlayerSlotId, float2>();

        // Sets, moves or takes away starts as one undo entry.
        public bool EditStarts(IReadOnlyList<(PlayerSlotId Side, float2? To)> changes)
        {
            if (changes.Count == 0 || !Available || Server?.Invoke() is not { } server) return false;
            Replied(server.Editing.EditStarts(changes));
            return true;
        }

        // A side's research completed at the start (C3WorldEditingServer.Researched).
        public IReadOnlyList<C3ResearchId> Researched(PlayerSlotId side) =>
            Server?.Invoke() is { } server ? server.Editing.Researched(side) : Array.Empty<C3ResearchId>();

        // Turns a side's research on or off, with what it needs or what needs
        // it, as one undo entry.
        public bool EditResearch(PlayerSlotId side, IReadOnlyCollection<C3ResearchId> research, bool completed)
        {
            if (research.Count == 0 || !Available || Server?.Invoke() is not { } server) return false;
            Replied(server.Editing.EditResearch(side, research, completed));
            return true;
        }

        public event Action<C3ObjectPlacementReply>? PlacementReplied;
        public event Action<bool>? SideControlReplied;

        // An invalid side controls none: the editor watches as a spectator.
        public bool ControlSide(PlayerSlotId side)
        {
            if (!Available) return false;
            transport.SendOutOfBandToServer(C3SideControlCodec.Packet(C3NetworkPacketKind.ControlSide, side));
            return true;
        }

        // Restores the controlled side directly on the in-process server after
        // a server swap, with no network round trip.
        internal bool RestoreSide(PlayerSlotId side)
        {
            if (!Available || Server?.Invoke() is not { } server) return false;
            if (!server.Editing.SetControlledSide(transport.InProcessPeerId, side)) return false;
            session.Players.ControlSide(side);
            return true;
        }

        public bool Place(C3NationUnitId definition, float2 position) =>
            Place(definition, position, PlacementFacing);

        public bool Place(C3NationUnitId definition, float2 position, float facing) =>
            Place(definition, new[] { position }, facing);

        // With a mirror, each position also places at its mirror images.
        public bool Place(C3NationUnitId definition, float2[] positions, float facing)
        {
            if (Mirror != C3MirrorMode.Off)
            {
                var mirrored = new List<float2>();
                foreach (float2 position in positions)
                    foreach ((float2 at, _) in Mirrored(position, facing)) mirrored.Add(at);
                positions = mirrored.ToArray();
            }
            if (!Available || !session.PrimarySlot.IsValid || !definition.IsValid || positions.Length == 0 ||
                positions.Length > C3ObjectPlacement.MaximumPositions || !math.isfinite(facing))
                return false;
            foreach (float2 position in positions)
                if (!math.all(math.isfinite(position))) return false;
            return Send(C3ObjectPlacementCodec.Packet(
                new C3ObjectPlacement(session.PrimarySlot, definition, positions, facing)));
        }

        public bool PlaceWall(C3NationUnitId definition, int2[] cells)
        {
            if (!Available || !session.PrimarySlot.IsValid || !definition.IsValid || cells.Length == 0) return false;
            return Send(C3WallPlacementCodec.Packet(new C3WallPlacement(session.PrimarySlot, definition, cells)));
        }

        // A placement too large for one network message is refused here:
        // sent, it would cost the connection.
        private bool Send(byte[] packet)
        {
            if (packet.Length > C3NetworkBatch.MessagePacketBytes) return false;
            transport.SendOutOfBandToServer(packet);
            return true;
        }

        // The editor's mirror: every placement and paste also goes to the
        // mirror images of its positions across the map's centre lines, or
        // turned half round it (Point). The server never hears of it.
        public C3MirrorMode Mirror { get; set; }

        public IEnumerable<(float2 Position, float Yaw)> Mirrored(float2 position, float yaw)
        {
            yield return (position, yaw);
            if (Mirror is C3MirrorMode.X or C3MirrorMode.Both) yield return (new float2(-position.x, position.y), -yaw);
            if (Mirror is C3MirrorMode.Z or C3MirrorMode.Both) yield return (new float2(position.x, -position.y), 180f - yaw);
            if (Mirror is C3MirrorMode.Both or C3MirrorMode.Point) yield return (-position, yaw + 180f);
        }

        // Scenery (an environment object by name), with the mirror.
        public bool PlaceScenery(string sid, float2 position, float yaw)
        {
            if (!Available) return false;
            var items = new List<C3EditedObject>();
            foreach ((float2 at, float turned) in Mirrored(position, yaw))
            {
                (float2 aligned, float facing) = SceneryPose(sid, at, turned);
                items.Add(new C3EditedObject(default, string.Empty, sid, aligned, facing));
            }
            return Edit(new C3ObjectEdit(C3ObjectEditKind.Place, items.ToArray()));
        }

        internal bool PlaceBalloon(C3NationUnitId definition, float2 position, float yaw)
        {
            if (!Available || !session.PrimarySlot.IsValid || !IsBalloon(definition)) return false;
            if (!Tools || !session.IsEditorMode) return Place(definition, position, yaw);
            string kind = definition.NationSid.ToString(), sid = definition.ObjectSid.ToString();
            return Edit(new C3ObjectEdit(C3ObjectEditKind.Place, Mirrored(position, yaw)
                .Select(pose => new C3EditedObject(session.PrimarySlot, kind, sid, pose.Position, pose.Yaw)).ToArray()));
        }

        // A bridge's pieces (C3Navigation.C3Bridge.Layout) as one edit, with the mirror.
        public bool PlaceBridge(IEnumerable<(string Sid, float2 Position, float Yaw)> pieces)
        {
            if (!Available) return false;
            var items = new List<C3EditedObject>();
            foreach ((string sid, float2 position, float yaw) in pieces)
                foreach ((float2 at, float turned) in Mirrored(position, yaw))
                    items.Add(new C3EditedObject(default, string.Empty, sid, at, turned));
            return Edit(new C3ObjectEdit(C3ObjectEditKind.Place, items.ToArray()));
        }

        internal (float2 Position, float Yaw) SceneryPose(string sid, float2 position, float yaw)
        {
            return Scenery.DepositKind(sid) == 0 ? (position, yaw) : DepositPose(sid, position, yaw);
        }

        internal (float2 Position, float Yaw) DepositPose(string sid, float2 position, float yaw)
        {
            var objects = (C3ObjectCatalog)C3WorldCatalogAccess.Get(session.World.EntityManager).Objects;
            depositTerrain ??= new C3DepositTerrain(objects.Assets, C3TerrainSeason.Summer, objects.Scenery);
            return depositTerrain.Align(sid, position, yaw);
        }

        public bool Delete(IReadOnlyCollection<ulong> ids) =>
            ids.Count != 0 && Edit(new C3ObjectEdit(C3ObjectEditKind.Delete, ids: ToArray(ids)));

        // Turns each object in place, or about the pivot, then shifts them all.
        public bool Move(IReadOnlyCollection<ulong> ids, float2 offset, float turn = 0f, float2? pivot = null) =>
            ids.Count != 0 && Edit(new C3ObjectEdit(C3ObjectEditKind.Move, ids: ToArray(ids), offset: offset, turn: turn, pivot: pivot));

        // The Inspector's edit of one field on these objects; a drag's later
        // values join its first as one undo entry.
        public bool SetState(IReadOnlyCollection<ulong> ids, C3ObjectStateField field, float value, bool joins, bool record = true)
        {
            if (ids.Count == 0 || !Available || Server?.Invoke() is not { } server) return false;
            Replied(server.Editing.SetStates(ToArray(ids), field, value, joins, record));
            return true;
        }

        // The Inspector's edit of one plain field of a component on these
        // objects, by its path and the text typed or picked.
        public bool SetField(IReadOnlyCollection<ulong> ids, Type component, string path, string value)
        {
            if (ids.Count == 0 || !Available || Server?.Invoke() is not { } server) return false;
            Replied(server.Editing.SetFields(ToArray(ids), component, path, value));
            return true;
        }

        // Each straight wall piece becomes a gate with its two neighbours.
        public bool MakeGate(IReadOnlyCollection<ulong> ids) =>
            ids.Count != 0 && Edit(new C3ObjectEdit(C3ObjectEditKind.MakeGate, ids: ToArray(ids)));

        public bool Undo() => Edit(new C3ObjectEdit(C3ObjectEditKind.Undo));
        public bool Redo() => Edit(new C3ObjectEdit(C3ObjectEditKind.Redo));

        public bool ChangeOwner(IReadOnlyCollection<ulong> ids, PlayerSlotId owner) =>
            session.IsEditorMode && ids.Count != 0 && owner.IsValid &&
            Edit(new C3ObjectEdit(C3ObjectEditKind.ChangeOwner, ids: ToArray(ids), owner: owner));

        // The copied objects, around their centre.
        public IReadOnlyList<C3EditedObject> Clipboard { get; private set; } = Array.Empty<C3EditedObject>();

        // Copies the objects with these ids the replica holds: units and
        // buildings with their owners, and scenery.
        public int Copy(IEnumerable<ulong> ids)
        {
            List<C3EditedObject> copied = Objects(ids);
            if (copied.Count == 0) return 0;
            float2 centre = 0;
            foreach (C3EditedObject item in copied) centre += item.Position;
            centre /= copied.Count;
            Clipboard = copied.ConvertAll(item => item.At(item.Position - centre, item.Yaw));
            return copied.Count;
        }

        // A drag's selection shape and the ring's pivot, as the bar sets them.
        public C3SelectionShape SelectionShape { get; set; }
        public C3SelectionSpace SelectionSpace { get; set; }
        public C3PivotMode Pivot { get; set; }

        // The objects mirrored across X, Z or through a point at around (each
        // its own spot without one), as one undo entry: copies beside them,
        // or in their place.
        public bool MirrorObjects(IReadOnlyCollection<ulong> ids, C3MirrorMode axis, float2? around, bool copy)
        {
            List<C3EditedObject> mirrored = Objects(ids).ConvertAll(item =>
            {
                float2 centre = around ?? item.Position;
                return axis switch
                {
                    C3MirrorMode.X => item.At(new float2(2 * centre.x - item.Position.x, item.Position.y), -item.Yaw),
                    C3MirrorMode.Z => item.At(new float2(item.Position.x, 2 * centre.y - item.Position.y), 180f - item.Yaw),
                    _ => item.At(2 * centre - item.Position, item.Yaw + 180f)
                };
            });
            if (mirrored.Count == 0) return false;
            // The originals go first, so the last answer (the place) selects the mirrored ones.
            if (!copy && !Edit(new C3ObjectEdit(C3ObjectEditKind.Delete, ids: ToArray(ids)))) return false;
            return Edit(new C3ObjectEdit(C3ObjectEditKind.Place, mirrored.ToArray(), joins: !copy));
        }

        // Places a copy of each object offset by this much, leaving the clipboard.
        public bool Duplicate(IEnumerable<ulong> ids, float2 offset)
        {
            List<C3EditedObject> copied = Objects(ids);
            return copied.Count != 0 && Edit(new C3ObjectEdit(C3ObjectEditKind.Place,
                copied.ConvertAll(item => item.At(item.Position + offset, item.Yaw)).ToArray()));
        }

        private List<C3EditedObject> Objects(IEnumerable<ulong> ids)
        {
            EntityManager entities = session.World.EntityManager;
            NamedIdCatalog? catalog = session.Bootstrap?.Catalog;
            var copied = new List<C3EditedObject>();
            C3NationUnitId? balloon = null;
            // Each definition's and content's names, looked up once.
            var units = new Dictionary<int, (string Country, string Sid)>();
            var contents = new Dictionary<ContentId, string>();
            foreach (ulong id in ids)
            {
                if (catalog == null || !replication.TryGetReplicaEntity(id, out Entity entity) ||
                    !entities.HasComponent<Unity.Transforms.LocalTransform>(entity)) continue;
                var pose = entities.GetComponentData<Unity.Transforms.LocalTransform>(entity);
                float3 forward = math.mul(pose.Rotation, new float3(0, 0, 1));
                float yaw = math.degrees(math.atan2(forward.x, forward.z));
                if (entities.HasComponent<C3NationUnitIndex>(entity) && entities.HasComponent<WorldEntityOwner>(entity))
                {
                    var index = entities.GetComponentData<C3NationUnitIndex>(entity);
                    if (!units.TryGetValue(index.BlobArrayIndex, out var unit))
                    {
                        C3NationUnitId definition = C3WorldCatalogAccess.Get(entities).NationUnits.DefinitionAt(index).Id;
                        units.Add(index.BlobArrayIndex, unit = (definition.NationSid.ToString(), definition.ObjectSid.ToString()));
                    }
                    copied.Add(new C3EditedObject(entities.GetComponentData<WorldEntityOwner>(entity).SlotId,
                        unit.Country, unit.Sid, pose.Position.xz, yaw,
                        entities.HasComponent<C3WallPiece>(entity)
                            ? new C3EditedWall(entities.GetComponentData<C3WallPiece>(entity).Sprite,
                                entities.HasComponent<C3Gate>(entity) && entities.GetComponentData<C3Gate>(entity).Open)
                            : null));
                }
                else if (entities.HasComponent<C3Balloon>(entity) && entities.HasComponent<WorldEntityOwner>(entity))
                {
                    balloon ??= C3ObjectPalette.Balloon(C3WorldCatalogAccess.Get(entities));
                    copied.Add(new C3EditedObject(entities.GetComponentData<WorldEntityOwner>(entity).SlotId,
                        balloon.Value.NationSid.ToString(), balloon.Value.ObjectSid.ToString(), pose.Position.xz, yaw));
                }
                else if (entities.HasComponent<C3Objects.C3Environment>(entity) &&
                         Content(entities.GetComponentData<WorldContentReference>(entity).Id) is var content &&
                         content.StartsWith(SceneryPrefix, StringComparison.Ordinal))
                    copied.Add(new C3EditedObject(default, string.Empty, content[SceneryPrefix.Length..], pose.Position.xz, yaw));
            }
            return copied;

            string Content(ContentId id)
            {
                if (!contents.TryGetValue(id, out string content)) contents.Add(id, content = catalog!.Content(id).Value);
                return content;
            }
        }

        // Places the clipboard centred at position, with the mirror.
        public bool Paste(float2 position)
        {
            var items = new List<C3EditedObject>();
            foreach (C3EditedObject item in Clipboard)
                foreach ((float2 at, float yaw) in Mirrored(position + item.Position, item.Yaw))
                    items.Add(item.At(at, yaw));
            return items.Count != 0 && Edit(new C3ObjectEdit(C3ObjectEditKind.Place, items.ToArray()));
        }

        public bool CanUndo { get; private set; }
        public bool CanRedo { get; private set; }
        public event Action<C3ObjectEditReply>? ObjectsEdited;

        private const string SceneryPrefix = "c3.object:env/";

        internal bool Edit(in C3ObjectEdit edit)
        {
            if (!Available || Server?.Invoke() is not { } server) return false;
            Replied(server.Editing.Edit(edit, Patched));
            return true;
        }

        private static ulong[] ToArray(IReadOnlyCollection<ulong> ids)
        {
            var array = new ulong[ids.Count];
            int index = 0;
            foreach (ulong id in ids) array[index++] = id;
            return array;
        }

        // The undo history the editor kept over Play, on the server that replaced its own.
        internal void RestoreHistory(C3ObjectEditAuthority.History history) =>
            Replied(Server!().Editing.RestoreHistory(history));

        private void Replied(in C3ObjectEditReply reply)
        {
            CanUndo = reply.CanUndo;
            CanRedo = reply.CanRedo;
            ObjectsEdited?.Invoke(reply);
        }

        // The environment window. A change reaches every peer with the whole
        // sky (C3WorldSky) and the fog state; a sky that differs from the last
        // raises Changed with the server's tick.
        public event Action<C3WorldSky, ulong>? Changed;

        // The sky the source last sent, with its tick, which a new one only
        // changes; applied when the client environment finishes building too.
        private (C3WorldSky Sky, ulong Tick)? sky;
        public (C3WorldSky Sky, ulong Tick)? Sky => sky;

        // Drops source-scoped sky, fog and stock state (C3ClientSession.SwitchSource)
        // so the next source's sky stands whatever the last one sent.
        internal void ResetForSourceSwitch()
        {
            sky = null;
            Fog = null;
            Stocks = Array.Empty<C3PlayerResourceLedger>();
            EntityManager entities = session.World.EntityManager;
            using (EntityQuery edited = entities.CreateEntityQuery(typeof(C3ClientEditedFog)))
                entities.DestroyEntity(edited);
            SkyForgotten?.Invoke();
        }

        internal event Action? SkyForgotten;
        public C3FogState? Fog { get; private set; }
        // Every player's stock, as the server last answered.
        public IReadOnlyList<C3PlayerResourceLedger> Stocks { get; private set; } = Array.Empty<C3PlayerResourceLedger>();
        // The fog state and the stocks changed.
        public event Action? StateChanged;

        public bool Change(in C3WorldEdit change)
        {
            if (!Available || !change.IsValid) return false;
            transport.SendOutOfBandToServer(C3WorldEditCodec.Request(change));
            return true;
        }

        // Asks for the fog state and the stocks.
        public bool Query() => Change(default);
        public bool SetRule(string key, string value) => Change(new C3WorldEdit { RuleKey = key, RuleValue = value });
        public bool SetBalloon(PlayerSlotId player, bool balloon) =>
            player.IsValid && Change(new C3WorldEdit { BalloonPlayer = player, Balloon = balloon });

        private void OnWorldEdited(int peer, in (C3WorldSky Sky, ulong Tick, C3FogState Fog, C3PlayerResourceLedger[] Stocks) set)
        {
            Show(set.Sky, set.Tick, set.Fog);
            Stocks = set.Stocks;
            StateChanged?.Invoke();
        }

        // A replay's: a fog state of none is the start of a match whose
        // clients were sent none.
        private void OnRecordedView(C3WorldSky shown, ulong tick, C3FogState? fog)
        {
            Show(shown, tick, fog);
            StateChanged?.Invoke();
        }

        private void Show(C3WorldSky shown, ulong tick, C3FogState? fog)
        {
            Fog = fog;
            if (fog is { Rules: { Cheats: false } } && !transport.PlaysRecording)
                session.Players.RestoreRosterControls();
            if (sky == null || !sky.Value.Sky.Equals(shown))
            {
                sky = (shown, tick);
                Changed?.Invoke(shown, tick);
            }
            EntityManager entities = session.World.EntityManager;
            using EntityQuery edited = entities.CreateEntityQuery(typeof(C3ClientEditedFog));
            if (fog is not { } state || !transport.PlaysRecording && !state.Rules.Cheats && state.Rule != C3BalloonRule.With)
            {
                entities.DestroyEntity(edited);
                return;
            }
            if (edited.IsEmptyIgnoreFilter) entities.SetName(entities.CreateEntity(typeof(C3ClientEditedFog)), "C3 Edited Fog");
            edited.SetSingleton(new C3ClientEditedFog { Revealed = state.Revealed.Mask });
        }

        private void OnSideControlled(C3SideControl reply)
        {
            bool? cheats = session.LiveRules?.Cheats ?? session.Bootstrap?.Cheats;
            bool accepted = reply.Accepted && cheats != false && !transport.PlaysRecording;
            if (accepted) session.Players.ControlSide(reply.Side);
            SideControlReplied?.Invoke(accepted);
        }

        private void OnObjectPlaced(int peer, in C3ObjectPlacementReply reply) => PlacementReplied?.Invoke(reply);

        // The Terrain window's brush while it is open: what a drag over the
        // map does (C3EditorBrushTool), with its radius in metres and its
        // strength from 0 to 1.
        public C3TerrainBrushMode? Sculpting { get; set; }
        public float BrushRadius { get; set; } = 6f;
        // Water's floor: this far under the ground where the stroke began, or
        // with WaterDepthAbsolute under the waterline.
        public float WaterDepth { get; set; } = 1f;
        public bool WaterDepthAbsolute { get; set; }
        public bool PaintsShore { get; set; } = true;
        public float BrushStrength { get; set; } = 0.5f;
        // Paint's tile (a season palette index) and the heights (metres) and
        // slopes (degrees) it lands on.
        public uint4 PaintMaterials { get; set; }
        public float2 PaintHeights { get; set; } = new(float.NegativeInfinity, float.PositiveInfinity);
        public float2 PaintSlopes { get; set; } = new(0f, 90f);
        // The season the Season brush gives the cells under it.
        public C3CellSeason PaintSeason { get; set; } = C3CellSeason.Winter;
        // The editor's landmass overlay (C3LandmassOverlay), independent of its active tool.
        public bool ShowLandmass { get; set; }

        // The server skips steps beyond its rate (C3WorldEditingServer).
        public bool Brush(in C3TerrainBrush brush)
        {
            if (!Available || Server?.Invoke() is not { } server) return false;
            if (server.Editing.Brush(brush, Patched) is { } history) Replied(history);
            return true;
        }

        // A step of the stroke BeginStroke began.
        public bool Brush(C3TerrainBrushMode mode, float2 center, float amount, float level)
        {
            if (mode == C3TerrainBrushMode.Water) level = (WaterDepthAbsolute ? C3Gameplay.C3Ship.Waterline : level) - WaterDepth;
            if (!Brush(new C3TerrainBrush(mode, center, BrushRadius, amount, level, PaintMaterials, PaintHeights,
                    PaintSlopes, strokeJoins, PaintsShore, PaintSeason))) return false;
            strokeJoins = true;
            return true;
        }

        // The Scenery window's brush while it is focused (C3EditorBrushTool),
        // with BrushRadius: Scatter drops the chosen object's variants at
        // random under it, Fill covers it evenly, Erase takes the scenery
        // under it (only the chosen object's while one is chosen). Density
        // sets how close they stand. Each stroke is one undo entry.
        public C3SceneryBrushMode? Scattering { get; set; }
        public float SceneryDensity { get; set; } = 0.5f;

        // Spacing at full density, in metres; tries per scatter step.
        private const float DenseSpacing = 3f;
        private const int ScatterTries = 3;
        private readonly List<float2> strokePlaced = new();
        private readonly HashSet<int2> strokeCells = new();
        private bool strokeJoins;

        private float Spacing => DenseSpacing / math.sqrt(math.max(0.01f, SceneryDensity));

        public void BeginStroke()
        {
            strokePlaced.Clear();
            strokeCells.Clear();
            strokeJoins = false;
        }

        public bool ScatterScenery(float2 centre, float radius)
        {
            float spacing = Spacing;
            List<float2> standing = SceneryNear(centre, radius + spacing).ConvertAll(each => each.At);
            var positions = new List<float2>();
            for (int attempt = 0; attempt < ScatterTries; attempt++)
            {
                float angle = (float)random.NextDouble() * 2f * math.PI;
                float2 at = centre + radius * math.sqrt((float)random.NextDouble()) * new float2(math.cos(angle), math.sin(angle));
                if (strokePlaced.Exists(placed => math.distancesq(placed, at) < spacing * spacing) ||
                    standing.Exists(placed => math.distancesq(placed, at) < spacing * spacing)) continue;
                strokePlaced.Add(at);
                positions.Add(at);
            }
            return PlaceStroke(positions);
        }

        // A cell of the map-aligned grid each, shifted a little, once a stroke.
        public bool FillScenery(float2 centre, float radius)
        {
            float spacing = Spacing;
            int2 low = (int2)math.floor((centre - radius) / spacing);
            int2 high = (int2)math.floor((centre + radius) / spacing);
            List<float2> standing = SceneryNear(centre, radius + spacing).ConvertAll(each => each.At);
            var positions = new List<float2>();
            for (int x = low.x; x <= high.x; x++)
                for (int y = low.y; y <= high.y; y++)
                {
                    float2 middle = (new float2(x, y) + 0.5f) * spacing;
                    if (math.distancesq(middle, centre) > radius * radius || !strokeCells.Add(new int2(x, y))) continue;
                    var jitter = new float2((float)random.NextDouble(), (float)random.NextDouble()) - 0.5f;
                    float2 at = middle + jitter * spacing * 0.6f;
                    // Scenery already there, hand-placed or an earlier stroke's, keeps its spot.
                    if (!standing.Exists(placed => math.distancesq(placed, at) < spacing * spacing)) positions.Add(at);
                }
            return PlaceStroke(positions);
        }

        private bool PlaceStroke(List<float2> positions)
        {
            if (PlacementScenery == null || positions.Count == 0) return false;
            var items = new List<C3EditedObject>();
            foreach (float2 position in positions)
            {
                string sid = sceneryVariants[random.Next(sceneryVariants.Length)];
                foreach ((float2 at, float turned) in Mirrored(position, (float)random.NextDouble() * 360f))
                {
                    (float2 aligned, float facing) = SceneryPose(sid, at, turned);
                    items.Add(new C3EditedObject(default, string.Empty, sid, aligned, facing));
                }
            }
            return Stroke(new C3ObjectEdit(C3ObjectEditKind.Place, items.ToArray(), joins: strokeJoins));
        }

        public bool EraseScenery(float2 centre, float radius)
        {
            string[]? only = PlacementScenery != null ? sceneryVariants : null;
            var ids = new List<ulong>();
            foreach ((ulong id, string sid, _) in SceneryNear(centre, radius))
                if (only == null || Array.IndexOf(only, sid) >= 0) ids.Add(id);
            return ids.Count != 0 && Stroke(new C3ObjectEdit(C3ObjectEditKind.Delete, ids: ids.ToArray(), joins: strokeJoins));
        }

        // The scenery the replica holds within radius of centre or its mirror images.
        private List<(ulong Id, string Sid, float2 At)> SceneryNear(float2 centre, float radius)
        {
            var found = new List<(ulong, string, float2)>();
            NamedIdCatalog? catalog = session.Bootstrap?.Catalog;
            if (catalog == null) return found;
            var centres = new List<float2>();
            foreach ((float2 at, _) in Mirrored(centre, 0f)) centres.Add(at);
            EntityManager entities = session.World.EntityManager;
            using EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityIdentity>(),
                ComponentType.ReadOnly<Unity.Transforms.LocalTransform>(), ComponentType.ReadOnly<C3Objects.C3Environment>(),
                ComponentType.ReadOnly<WorldContentReference>());
            using var all = query.ToEntityArray(Unity.Collections.Allocator.Temp);
            foreach (Entity entity in all)
            {
                float2 at = entities.GetComponentData<Unity.Transforms.LocalTransform>(entity).Position.xz;
                if (!centres.Exists(each => math.distancesq(each, at) <= radius * radius)) continue;
                string content = catalog.Content(entities.GetComponentData<WorldContentReference>(entity).Id).Value;
                if (!content.StartsWith(SceneryPrefix, StringComparison.Ordinal)) continue;
                found.Add((entities.GetComponentData<WorldEntityIdentity>(entity).Id.Value, content[SceneryPrefix.Length..], at));
            }
            return found;
        }

        private bool Stroke(in C3ObjectEdit edit)
        {
            if (!Edit(edit)) return false;
            strokeJoins = true;
            return true;
        }

        // Applied when the replica reaches its tick (C3ClientTemporalSamplingSystem).
        private void Patched(C3TerrainPatch patch) =>
            C3TerrainPatchQueue.Of(session.World.EntityManager).Pending.Enqueue(patch);

        public void Dispose()
        {
            replication.SideControlled -= OnSideControlled;
            transport.Unhandle(C3Packets.ObjectPlaced, OnObjectPlaced);
            transport.Unhandle(C3Packets.WorldEdited, OnWorldEdited);
            transport.RecordedViewReceived -= OnRecordedView;
        }
    }

    public enum C3MirrorMode : byte { Off, X, Z, Both, Point }

    // How a drag from open ground picks objects (C3EditorObjectTool).
    public enum C3SelectionShape : byte { Box, Lasso, Circle }

    // Where a drag's selection shape lies: on the screen, as the game's
    // box, or on the ground.
    public enum C3SelectionSpace : byte { Screen, World }

    // What the gizmo's ring turns the selection about: its centre, each
    // object's own spot, or the object picked last.
    public enum C3PivotMode : byte { Centre, Individual, Active, Cursor }

    public enum C3SceneryBrushMode : byte { Place, Scatter, Fill, Erase }
}
