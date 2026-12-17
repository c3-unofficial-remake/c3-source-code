// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using C3Objects;
using C3Navigation;
using C3Terrain;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3World
{
    // The editor's object edits on the server, and its undo and redo. Every
    // edit is an entry: the objects it took (disabled in place, Disable),
    // the ids it left and the objects it moved. Undoing one takes the ids,
    // enables the objects again (Return) and moves the moved back, which
    // yields the entry redo applies; an object placed anew under a new id
    // (Return says when) has it taken over by every entry. A move keeps its
    // objects, with their ids and state (MoveEdit).
    // Buildings turn by quarter turns (C3BuildingTurn). A terrain
    // stroke is an entry too, in the same order: the regions that undo its
    // steps, which Terrain puts back. So is an Inspector edit: the values it
    // replaced (C3ObjectEditAuthority.State).
    internal sealed partial class C3ObjectEditAuthority
    {
        private const int MaximumHistory = 100;
        private const string SceneryPrefix = "c3.object:env/", BridgePrefix = "c3.object:buildings/";

        internal sealed class Entry
        {
            public Entry((ulong[] Ids, C3EditedObject[] Items, Entity[] Kept) removed, ulong[] added,
                ulong[]? selectedBefore = null, ulong[]? selectedAfter = null, C3TerrainPatch[]? terrain = null,
                Move[]? moved = null, (ulong Id, C3ObjectStateField Field, float Value)[]? states = null,
                (ulong Id, Type Component, string Path, string Value)[]? fields = null,
                (PlayerSlotId Side, float2? From, float2? To)[]? starts = null,
                (PlayerSlotId Side, C3ResearchId[] From, C3ResearchId[] To)[]? research = null)
            {
                Research = research ?? Array.Empty<(PlayerSlotId, C3ResearchId[], C3ResearchId[])>();
                Starts = starts ?? Array.Empty<(PlayerSlotId, float2?, float2?)>();
                Fields = fields ?? Array.Empty<(ulong, Type, string, string)>();
                Terrain = terrain ?? Array.Empty<C3TerrainPatch>();
                Moved = moved ?? Array.Empty<Move>();
                States = states ?? Array.Empty<(ulong, C3ObjectStateField, float)>();
                RemovedIds = removed.Ids;
                Removed = removed.Items;
                Kept = removed.Kept;
                Added = added;
                SelectedBefore = selectedBefore ?? removed.Ids;
                SelectedAfter = selectedAfter ?? added;
            }
            public ulong[] RemovedIds { get; }
            public C3EditedObject[] Removed { get; }
            // Each removed object, disabled.
            public Entity[] Kept { get; }
            public ulong[] Added { get; }
            public ulong[] SelectedBefore { get; }
            public ulong[] SelectedAfter { get; }
            // Applied last to first, they undo the stroke.
            public C3TerrainPatch[] Terrain { get; }
            // Undoing the entry stands each back at From.
            public Move[] Moved { get; }
            // Undoing the entry puts each side's start back at From.
            public (PlayerSlotId Side, float2? From, float2? To)[] Starts { get; }
            // Undoing the entry completes each side's research From.
            public (PlayerSlotId Side, C3ResearchId[] From, C3ResearchId[] To)[] Research { get; }
            // The values that undo it, set in place.
            public (ulong Id, C3ObjectStateField Field, float Value)[] States { get; }
            // The component fields' values that undo it (C3ObjectEditAuthority.Fields).
            public (ulong Id, Type Component, string Path, string Value)[] Fields { get; }
        }

        private (List<Entry> Undo, List<Entry> Redo) history = (new List<Entry>(), new List<Entry>());
        // The last place, delete or terrain entry, which a Joins edit extends.
        private Entry? joinable;
        private C3DepositTerrain? depositTerrain;

        // The history as it was, for the server that replaces this one (Play
        // to Edit). The snapshot leaves disabled objects out, so its entries
        // keep none: undoing a delete from before Play places the objects anew.
        internal sealed class History
        {
            internal readonly (List<Entry> Undo, List<Entry> Redo) Entries;

            internal History((List<Entry> Undo, List<Entry> Redo) entries)
            {
                Entries = Copy(entries);
                foreach (Entry entry in Entries.Undo.Concat(Entries.Redo)) Array.Fill(entry.Kept, Entity.Null);
            }
        }

        internal History CaptureHistory() => new(history);

        internal C3ObjectEditReply RestoreHistory(History restored)
        {
            history = Copy(restored.Entries);
            joinable = null;
            return Reply(false, Array.Empty<ulong>(), history);
        }

        private static (List<Entry> Undo, List<Entry> Redo) Copy((List<Entry> Undo, List<Entry> Redo) history)
        {
            Entry CopyEntry(Entry entry) => new(
                ((ulong[])entry.RemovedIds.Clone(), (C3EditedObject[])entry.Removed.Clone(), (Entity[])entry.Kept.Clone()),
                (ulong[])entry.Added.Clone(), (ulong[])entry.SelectedBefore.Clone(), (ulong[])entry.SelectedAfter.Clone(),
                entry.Terrain, (Move[])entry.Moved.Clone(), ((ulong, C3ObjectStateField, float)[])entry.States.Clone(),
                ((ulong, Type, string, string)[])entry.Fields.Clone(), entry.Starts, entry.Research);
            return (history.Undo.ConvertAll(CopyEntry), history.Redo.ConvertAll(CopyEntry));
        }

        // restoreTerrain puts a terrain region back for an undo or redo and
        // returns the region it replaced.
        // install: the server's, whose water rule decides a bridge's cells taken up.
        public C3ObjectEditReply Apply(EntityManager entities, WorldBootstrap bootstrap, in C3ObjectEdit edit,
            Func<C3TerrainPatch, C3TerrainPatch> restoreTerrain, C3Runtime.C3GameInstallation? install)
        {
            entities.CompleteAllTrackedJobs();
            DestroyForgotten(entities);
            if (!WallPositionsFit(entities, bootstrap, edit)) return Reply(false, Array.Empty<ulong>(), history);
            Entry? applied = null;
            switch (edit.Kind)
            {
                case C3ObjectEditKind.Place:
                    applied = PlaceEdit(entities, bootstrap, Nothing, edit.Objects);
                    applied = new Entry(Nothing, Sown(entities, applied.Added), selectedAfter: applied.SelectedAfter);
                    break;
                case C3ObjectEditKind.Delete:
                    applied = PlaceEdit(entities, bootstrap, Remove(entities, bootstrap, WholeBridges(entities, bootstrap, edit.Ids)),
                        Array.Empty<C3EditedObject>());
                    break;
                case C3ObjectEditKind.ChangeOwner:
                    using (EntityQuery time = entities.CreateEntityQuery(typeof(C3MatchTime)))
                        if (!time.TryGetSingleton(out C3MatchTime state) || state.IsEditing == 0 ||
                            !Participates(bootstrap, edit.Owner)) break;
                    var owned = Remove(entities, bootstrap, edit.Ids, ownedOnly: true);
                    var reassigned = new C3EditedObject[owned.Items.Length];
                    for (int index = 0; index < reassigned.Length; index++)
                    {
                        C3EditedObject item = owned.Items[index];
                        reassigned[index] = new C3EditedObject(edit.Owner, item.Country, item.Sid, item.Position, item.Yaw, item.Wall);
                    }
                    applied = PlaceEdit(entities, bootstrap, owned, reassigned);
                    break;
                case C3ObjectEditKind.Move:
                    applied = MoveEdit(entities, bootstrap, edit.Ids, edit.Offset, edit.Turn, edit.Pivot);
                    break;
                case C3ObjectEditKind.MakeGate:
                    applied = GateEdit(entities, bootstrap, edit.Ids);
                    break;
                case C3ObjectEditKind.Undo:
                case C3ObjectEditKind.Redo:
                    List<Entry> from = edit.Kind == C3ObjectEditKind.Undo ? history.Undo : history.Redo;
                    List<Entry> to = edit.Kind == C3ObjectEditKind.Undo ? history.Redo : history.Undo;
                    if (from.Count == 0) break;
                    Entry entry = from[^1];
                    from.RemoveAt(from.Count - 1);
                    (ulong[] Ids, C3EditedObject[] Items, Entity[] Kept) undone = Remove(entities, bootstrap, entry.Added);
                    ulong[] restored = Return(entities, bootstrap, entry);
                    var renamed = new Dictionary<ulong, ulong>();
                    for (int index = 0; index < restored.Length; index++)
                        if (restored[index] != 0) renamed[entry.RemovedIds[index]] = restored[index];
                    Rename(history.Undo, renamed);
                    Rename(history.Redo, renamed);
                    // A moved object put back by this undo (a rejoined wall piece) moves back under its new id.
                    for (int index = 0; index < entry.Moved.Length; index++)
                        if (renamed.TryGetValue(entry.Moved[index].Id, out ulong id)) entry.Moved[index].Id = id;
                    HashSet<ulong> back = StandBack(entities, entry.Moved.Select(move => (move.Id, move.From)));
                    var selected = new List<ulong>();
                    foreach (ulong id in entry.SelectedBefore)
                        if (renamed.TryGetValue(id, out ulong replacement)) selected.Add(replacement);
                        else if (back.Contains(id)) selected.Add(id);
                    var terrain = new C3TerrainPatch[entry.Terrain.Length];
                    for (int index = 0; index < terrain.Length; index++)
                        terrain[index] = restoreTerrain(entry.Terrain[^(index + 1)]);
                    var set = SetStates(entities, bootstrap, entry.States);
                    foreach ((ulong id, _, _) in entry.States) if (!selected.Contains(id)) selected.Add(id);
                    var fields = SetFields(entities, entry.Fields);
                    foreach ((PlayerSlotId side, float2? start, _) in entry.Starts) SetStart(side, start);
                    foreach ((PlayerSlotId side, C3ResearchId[] research, _) in entry.Research)
                        entities.World.GetExistingSystemManaged<C3ResearchSystem>().SetCompleted(side.Value, research);
                    foreach ((ulong id, _, _, _) in entry.Fields) if (!selected.Contains(id)) selected.Add(id);
                    Entry reverted = new(undone, Placed(restored), entry.SelectedAfter, selected.ToArray(), terrain,
                        Array.ConvertAll(entry.Moved, move => new Move { Id = move.Id, From = move.To, To = move.From }), set, fields,
                        Array.ConvertAll(entry.Starts, start => (start.Side, start.To, start.From)),
                        Array.ConvertAll(entry.Research, research => (research.Side, research.To, research.From)));
                    to.Add(reverted);
                    return Reply(true, reverted.SelectedAfter, history);
            }

            // Bridge pieces placed lay their corridors, taken ones give theirs back, in the same entry.
            if (applied != null && edit.Kind is C3ObjectEditKind.Place or C3ObjectEditKind.Delete &&
                C3TerrainEditAuthority.Bridge(entities, bootstrap.Blueprint.Terrain, bootstrap.Catalogs.Rules.Bridge,
                    (edit.Kind == C3ObjectEditKind.Place ? applied.Added.Length != 0 ? edit.Objects : Array.Empty<C3EditedObject>()
                        : applied.Removed).Where(item => item.IsScenery && bootstrap.Catalogs.Rules.Bridge.IsPiece(item.Sid)),
                    edit.Kind == C3ObjectEditKind.Place, install) is { } corridor)
                applied = new Entry((applied.RemovedIds, applied.Removed, applied.Kept), applied.Added, applied.SelectedBefore,
                    applied.SelectedAfter, applied.Terrain.Append(restoreTerrain(corridor)).ToArray());
            bool joins = edit.Joins && edit.Kind is C3ObjectEditKind.Place or C3ObjectEditKind.Delete &&
                joinable != null && history.Undo.Count != 0 && history.Undo[^1] == joinable;
            if (!joins) joinable = null;
            if (applied == null || applied.Removed.Length == 0 && applied.Added.Length == 0 && applied.Moved.Length == 0)
                return Reply(false, Array.Empty<ulong>(), history);
            if (joins)
            {
                Entry stroke = history.Undo[^1];
                history.Undo[^1] = applied = new Entry(
                    (stroke.RemovedIds.Concat(applied.RemovedIds).ToArray(), stroke.Removed.Concat(applied.Removed).ToArray(),
                        stroke.Kept.Concat(applied.Kept).ToArray()),
                    stroke.Added.Concat(applied.Added).ToArray(),
                    stroke.SelectedBefore, applied.SelectedAfter, stroke.Terrain.Concat(applied.Terrain).ToArray());
            }
            else Push(applied);
            if (edit.Kind is C3ObjectEditKind.Place or C3ObjectEditKind.Delete) joinable = applied;
            return Reply(true, applied.SelectedAfter, history);
        }

        // A terrain brush step, by the region that undoes it; a stroke's
        // later steps join its entry. The history state when the step began one.
        public C3ObjectEditReply? Terrain(C3TerrainPatch before, bool joins)
        {
            var entry = new Entry(Nothing, Array.Empty<ulong>(), terrain: new[] { before });
            if (joins && joinable != null && history.Undo.Count != 0 && history.Undo[^1] == joinable)
            {
                history.Undo[^1] = joinable = new Entry((joinable.RemovedIds, joinable.Removed, joinable.Kept), joinable.Added,
                    joinable.SelectedBefore, joinable.SelectedAfter, joinable.Terrain.Append(before).ToArray());
                return null;
            }
            Push(entry);
            joinable = entry;
            return Reply(false, Array.Empty<ulong>(), history);
        }

        // A palette placement (C3ObjectPlacementAuthority) undoes too.
        public void Placed(EntityManager entities, IReadOnlyList<ulong> ids)
        {
            if (ids.Count == 0) return;
            DestroyForgotten(entities);
            Push(new Entry(Nothing, Sown(entities, ids.ToArray())));
        }

        // A new mill sows its fields at once, as the match would when it
        // completes; they are part of its placement, which undo takes back
        // whole. Returns the ids with the fields'. A mill put back (undo,
        // redo, a move) sows nothing: its fields stayed (Place).
        private static ulong[] Sown(EntityManager entities, ulong[] ids)
        {
            var seeding = entities.World.GetExistingSystemManaged<C3MillSeedingSystem>();
            var wanted = new HashSet<ulong>(ids);
            var mills = new List<Entity>();
            HashSet<ulong> Fields()
            {
                var found = new HashSet<ulong>();
                using EntityQuery query = entities.CreateEntityQuery(typeof(WorldEntityIdentity), typeof(C3FieldGrowth));
                using NativeArray<WorldEntityIdentity> all = query.ToComponentDataArray<WorldEntityIdentity>(Allocator.Temp);
                foreach (WorldEntityIdentity identity in all) found.Add(identity.Id.Value);
                return found;
            }
            using (EntityQuery query = entities.CreateEntityQuery(typeof(WorldEntityIdentity)))
            using (NativeArray<Entity> all = query.ToEntityArray(Allocator.Temp))
                foreach (Entity entity in all)
                    if (entities.HasBuffer<C3MillSeedRequest>(entity) &&
                        wanted.Contains(entities.GetComponentData<WorldEntityIdentity>(entity).Id.Value)) mills.Add(entity);
            if (seeding == null || mills.Count == 0) return ids;
            HashSet<ulong> before = Fields();
            // The mill blocks its own cells first, as its site did in a match.
            entities.World.GetExistingSystemManaged<C3NavigationObstacleSystem>()?.Update();
            foreach (Entity mill in mills) seeding.Seed(mill);
            return ids.Concat(Fields().Where(id => !before.Contains(id))).ToArray();
        }

        private static readonly (ulong[], C3EditedObject[], Entity[]) Nothing =
            (Array.Empty<ulong>(), Array.Empty<C3EditedObject>(), Array.Empty<Entity>());

        private static ulong[] Placed(ulong[] ids) => Array.FindAll(ids, id => id != 0);

        private static void Rename(List<Entry> entries, Dictionary<ulong, ulong> renamed)
        {
            if (renamed.Count == 0) return;
            foreach (Entry entry in entries)
            {
                for (int index = 0; index < entry.Added.Length; index++)
                    if (renamed.TryGetValue(entry.Added[index], out ulong id)) entry.Added[index] = id;
                for (int index = 0; index < entry.RemovedIds.Length; index++)
                    if (renamed.TryGetValue(entry.RemovedIds[index], out ulong id)) entry.RemovedIds[index] = id;
                for (int index = 0; index < entry.SelectedBefore.Length; index++)
                    if (renamed.TryGetValue(entry.SelectedBefore[index], out ulong id)) entry.SelectedBefore[index] = id;
                for (int index = 0; index < entry.SelectedAfter.Length; index++)
                    if (renamed.TryGetValue(entry.SelectedAfter[index], out ulong id)) entry.SelectedAfter[index] = id;
                for (int index = 0; index < entry.Moved.Length; index++)
                    if (renamed.TryGetValue(entry.Moved[index].Id, out ulong id)) entry.Moved[index].Id = id;
                for (int index = 0; index < entry.States.Length; index++)
                    if (renamed.TryGetValue(entry.States[index].Id, out ulong id)) entry.States[index].Id = id;
                for (int index = 0; index < entry.Fields.Length; index++)
                    if (renamed.TryGetValue(entry.Fields[index].Id, out ulong id)) entry.Fields[index].Id = id;
            }
        }

        // starts: the map's (C3MapState.Starts), which outlive this line's server.
        internal C3ObjectEditAuthority(Dictionary<PlayerSlotId, float2> starts) => Starts = starts;

        // Each side's start, where a map saved from here claims its
        // territory (C3CombatTerritory.Starts); its sides are the map's players.
        internal readonly Dictionary<PlayerSlotId, float2> Starts;

        internal void SetStart(PlayerSlotId side, float2? at)
        {
            if (at is { } position) Starts[side] = position;
            else Starts.Remove(side);
        }

        // Sets, moves or takes away starts as one undo entry.
        internal C3ObjectEditReply EditStarts(IReadOnlyList<(PlayerSlotId Side, float2? To)> changes)
        {
            joinable = null;
            var starts = new (PlayerSlotId, float2?, float2?)[changes.Count];
            for (int index = 0; index < changes.Count; index++)
            {
                (PlayerSlotId side, float2? to) = changes[index];
                starts[index] = (side, Starts.TryGetValue(side, out float2 from) ? from : null, to);
                SetStart(side, to);
            }
            Push(new Entry(Nothing, Array.Empty<ulong>(), Array.Empty<ulong>(), Array.Empty<ulong>(), starts: starts));
            return Reply(true, Array.Empty<ulong>(), history);
        }

        // Turns exactly the given research of a side on or off, with no
        // requirement checked, as one undo entry. Research that acts on one
        // building or once (C3EconomyRules.Grantable) is not the side's to set.
        internal C3ObjectEditReply EditResearch(EntityManager entities, PlayerSlotId side,
            IReadOnlyCollection<C3ResearchId> research, bool completed)
        {
            joinable = null;
            var system = entities.World.GetExistingSystemManaged<C3ResearchSystem>();
            C3ResearchCatalog catalog = C3WorldCatalogAccess.Get(entities).Research;
            C3ResearchId[] from = system.Completed(side.Value);
            var set = new HashSet<C3ResearchId>(from);
            foreach (C3ResearchId id in research)
                if (catalog.TryGet(id, out C3Research? definition) && C3EconomyRules.Grantable(definition))
                {
                    if (completed) set.Add(id);
                    else set.Remove(id);
                }
            C3ResearchId[] to = set.ToArray();
            if (to.Length == from.Length && !to.Except(from).Any()) return Reply(false, Array.Empty<ulong>(), history);
            system.SetCompleted(side.Value, to);
            Push(new Entry(Nothing, Array.Empty<ulong>(), Array.Empty<ulong>(), Array.Empty<ulong>(),
                research: new[] { (side, from, to) }));
            return Reply(true, Array.Empty<ulong>(), history);
        }

        private void Push(Entry entry)
        {
            history.Undo.Add(entry);
            if (history.Undo.Count > MaximumHistory)
            {
                Forget(history.Undo[0]);
                history.Undo.RemoveAt(0);
            }
            foreach (Entry dropped in history.Redo) Forget(dropped);
            history.Redo.Clear();
        }

        private static C3ObjectEditReply Reply(bool applied, ulong[] ids, (List<Entry> Undo, List<Entry> Redo) history) =>
            new(applied, ids, history.Undo.Count > 0, history.Redo.Count > 0);

        // Places what it can: a unit or building of a side of the match the
        // palette offers, or scenery the catalog names, inside the map.
        // Returns each one's id, 0 for one it could not place. Like objects
        // (one definition and side, or one scenery object) are made
        // together: the first whole, the rest its copies.
        private ulong[] Place(EntityManager entities, WorldBootstrap bootstrap, IReadOnlyList<C3EditedObject> items)
        {
            C3WorldCatalogs catalogs = bootstrap.Catalogs;
            var objects = (C3ObjectCatalog)catalogs.Objects;
            WorldTerrainBlueprint terrain = bootstrap.Blueprint.Terrain;
            float2 half = new float2(terrain.Width, terrain.Height) * 0.5f;
            var placed = new ulong[items.Count];
            var owned = new Dictionary<(PlayerSlotId Owner, string Country, string Sid), List<int>>();
            var sceneryKinds = new Dictionary<string, (ContentId? Content, bool Resource, C3ResourceKind? Surface)>();
            var scenery = new Dictionary<(string Sid, bool Gatherable), List<(int Index, C3EditedObject Item)>>();
            using EntityQuery sequence = C3ObjectSpawner.IdSequence(entities);
            C3NationUnitId balloon = C3ObjectPalette.Balloon(catalogs);
            string balloonKind = balloon.NationSid.ToString(), balloonSid = balloon.ObjectSid.ToString();
            bootstrap.Catalog.TryResolve(new ContentKey(catalogs.Rules.Balloon.Content), out ContentId balloonContent);
            for (int index = 0; index < items.Count; index++)
            {
                C3EditedObject item = items[index];
                if (math.any(math.abs(item.Position) > half)) continue;
                if (balloon.IsValid && item.Country == balloonKind && item.Sid == balloonSid)
                {
                    using EntityQuery time = entities.CreateEntityQuery(typeof(C3MatchTime));
                    if (time.TryGetSingleton(out C3MatchTime state) && state.IsEditing != 0 &&
                        balloonContent.IsValid && Participates(bootstrap, item.Owner))
                        placed[index] = Id(entities, C3ObjectPlacementAuthority.MaterializeBalloon(entities, balloonContent, item));
                }
                else if (item.IsScenery)
                {
                    string sid = item.Sid.Trim().ToLowerInvariant();
                    if (!sceneryKinds.TryGetValue(sid, out var kind))
                    {
                        C3ResourceKind? surface = null;
                        bool bridge = bootstrap.Catalogs.Rules.Bridge.IsPiece(sid);
                        bool known = bootstrap.Catalog.TryResolve(new ContentKey(bootstrap.Catalogs.Rules.Bridge.ContentKey(sid)), out ContentId content) &&
                            objects.HasObject(bridge ? C3MapObjectKind.Building : C3MapObjectKind.Environment, sid);
                        bool resource = known && !bridge && C3CanonicalWorldImport.IsSceneryResource(objects, sid, out surface);
                        sceneryKinds.Add(sid, kind = (known ? content : null, resource, surface));
                    }
                    if (kind.Content == null) continue;
                    if (objects.Scenery.DepositKind(sid) != 0)
                    {
                        depositTerrain ??= new C3DepositTerrain(objects.Assets, C3TerrainSeason.Summer, objects.Scenery);
                        (float2 position, float yaw) = depositTerrain.Align(sid, item.Position, item.Yaw);
                        item = item.At(position, yaw);
                        if (math.any(math.abs(item.Position) > half)) continue;
                    }
                    var key = (sid, C3CanonicalWorldMaterializer.Gatherable(terrain, kind.Resource, kind.Surface,
                        new float3(item.Position.x, 0f, item.Position.y)));
                    if (!scenery.TryGetValue(key, out var alike)) scenery.Add(key, alike = new List<(int, C3EditedObject)>());
                    alike.Add((index, item));
                }
                else if (item.Wall is { } wall)
                {
                    if (!Participates(bootstrap, item.Owner) ||
                        !catalogs.NationUnits.TryGet(new C3NationUnitId(item.Country, item.Sid), out C3NationUnit definition))
                        continue;
                    C3ConstructionDefinition? family = WallFamily(catalogs, item);
                    if (family?.Wall == null || !family.Wall.TryPiece(wall.Sprite, out C3WallPieceDefinition piece)) continue;
                    if (piece.IsGate != definition.Definition.Gate) continue;
                    placed[index] = Id(entities, MaterializeWall(entities, bootstrap, sequence, item, family, piece));
                }
                else
                {
                    var key = (item.Owner, item.Country, item.Sid);
                    if (!owned.TryGetValue(key, out var alike)) owned.Add(key, alike = new List<int>());
                    alike.Add(index);
                }
            }

            foreach (((PlayerSlotId owner, string country, string sid), List<int> alike) in owned)
            {
                if (!Participates(bootstrap, owner) ||
                    !catalogs.NationUnits.TryGet(new C3NationUnitId(country, sid), out C3NationUnit definition) ||
                    !C3ObjectPalette.Contains(catalogs, definition))
                    continue;
                WorldNavigationObstacle? obstacle = definition.Definition.Building
                    ? C3CanonicalWorldImport.ImportNavigationObstacle(objects.ResolveBuildingNavigationMask(sid))
                    : null;
                Entity[] created = C3ObjectPlacementAuthority.Materialize(entities, bootstrap, definition, owner,
                    alike.ConvertAll(index => (items[index].Position, items[index].Yaw)), obstacle);
                // A mill put back sows nothing: its fields stayed (Sown).
                foreach (Entity each in created)
                    if (entities.HasBuffer<C3MillSeedRequest>(each)) entities.SetComponentEnabled<C3MillSeedRequest>(each, false);
                for (int index = 0; index < created.Length; index++) placed[alike[index]] = Id(entities, created[index]);
            }

            bool mines = false;
            foreach (((string sid, _), var alike) in scenery)
            {
                (ContentId? content, bool resource, C3ResourceKind? surface) = sceneryKinds[sid];
                Entity[] created = MaterializeScenery(entities, bootstrap, sequence, content!.Value, resource, surface, alike);
                mines |= entities.HasComponent<C3ResourceDeposit>(created[0]);
                for (int index = 0; index < created.Length; index++) placed[alike[index].Index] = Id(entities, created[index]);
            }

            // A deposit put back under a mine gives it its claim again.
            if (mines) C3CanonicalWorldMaterializer.BindExistingMineDeposits(entities,
                C3WorldCatalogAccess.Get(entities).Construction.Placement.DepositClearance);
            return placed;
        }

        private static ulong Id(EntityManager entities, Entity entity) =>
            entities.GetComponentData<WorldEntityIdentity>(entity).Id.Value;

        private static Entity[] MaterializeScenery(EntityManager entities, WorldBootstrap bootstrap, EntityQuery sequence,
            ContentId content,
            bool resource, C3ResourceKind? surface, List<(int Index, C3EditedObject Item)> items)
        {
            using EntityQuery clock = entities.CreateEntityQuery(typeof(C3SimulationClock));
            using EntityQuery terrainQuery = entities.CreateEntityQuery(typeof(C3CombatTerrain));
            ref C3CombatTerrainBlob ground = ref terrainQuery.GetSingleton<C3CombatTerrain>().Blob.Value;
            var declarations = new GenesisEntityDeclaration[items.Count];
            for (int index = 0; index < declarations.Length; index++)
            {
                C3EditedObject item = items[index].Item;
                // A bridge piece stands as a map's does: over the water, a building of nobody's.
                bool bridge = bootstrap.Catalogs.Rules.Bridge.IsPiece(item.Sid);
                var pose = new WorldPose(new float3(item.Position.x,
                        bridge ? bootstrap.Catalogs.Rules.Bridge.Height : C3CombatMath.StandHeight(ref ground, item.Position,
                            ((C3ObjectCatalog)bootstrap.Catalogs.Objects).Floats(item.Sid)), item.Position.y),
                    quaternion.RotateY(math.radians(item.Yaw)));
                declarations[index] = new SceneryGenesisEntity(C3ObjectSpawner.AllocateId(sequence), content,
                    bridge ? WorldObjectKind.Building : WorldObjectKind.Environment, pose, resource, surface, 0);
            }
            return C3ObjectPlacementAuthority.MaterializeAlike(entities, bootstrap, declarations,
                clock.GetSingleton<C3SimulationClock>().Tick);
        }

        private static bool Participates(WorldBootstrap bootstrap, PlayerSlotId owner)
        {
            if (owner == C3MercenaryPlayer.Slot) return false;
            foreach (WorldParticipant participant in bootstrap.Blueprint.Participants)
                if (participant.SlotId == owner) return true;
            return false;
        }

        // Takes the living units, buildings and scenery with these ids, and
        // the mines bound to a deposit it takes. Returns their ids and them as they
        // were.
        private (ulong[] Ids, C3EditedObject[] Items, Entity[] Kept) Remove(EntityManager entities, WorldBootstrap bootstrap,
            IReadOnlyList<ulong> ids, bool ownedOnly = false)
        {
            if (ids.Count == 0) return Nothing;
            var resourceDeposits = new Dictionary<ulong, Entity>();
            List<Entity> targets = Targets(entities, ids, ownedOnly, resourceDeposits);
            using EntityQuery clock = entities.CreateEntityQuery(typeof(C3SimulationClock));
            ulong tick = clock.GetSingleton<C3SimulationClock>().Tick;
            var removed = new List<C3EditedObject>(targets.Count);
            var removedIds = new List<ulong>(targets.Count);
            List<(Entity Entity, C3EditedObject Item)> taken = Capture(entities, bootstrap, targets);
            foreach ((Entity entity, C3EditedObject item) in taken)
            {
                Unbind(entities, entity, resourceDeposits);
                removed.Add(item);
                removedIds.Add(entities.GetComponentData<WorldEntityIdentity>(entity).Id.Value);
            }
            List<Entity> kept = taken.ConvertAll(each => each.Entity);
            Disable(entities, kept, tick);
            return (removedIds.ToArray(), removed.ToArray(), kept.ToArray());
        }

        // The objects with these ids, and the mines bound to a deposit among
        // them; every deposit by id goes into resourceDeposits.
        private static List<Entity> Targets(EntityManager entities, IReadOnlyList<ulong> ids, bool ownedOnly,
            Dictionary<ulong, Entity> resourceDeposits)
        {
            var wanted = new HashSet<ulong>(ids);
            var targets = new List<Entity>();
            var targeted = new HashSet<Entity>();
            using (EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityIdentity>(),
                       ComponentType.ReadOnly<LocalTransform>()))
            using (EntityQuery depositQuery = entities.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityIdentity>(),
                       ComponentType.ReadOnly<C3ResourceDeposit>()))
            using (NativeArray<Entity> all = query.ToEntityArray(Allocator.Temp))
            using (NativeArray<WorldEntityIdentity> identities = query.ToComponentDataArray<WorldEntityIdentity>(Allocator.Temp))
            using (NativeArray<Entity> depositEntities = depositQuery.ToEntityArray(Allocator.Temp))
            using (NativeArray<WorldEntityIdentity> depositIds = depositQuery.ToComponentDataArray<WorldEntityIdentity>(Allocator.Temp))
            {
                var deposits = new HashSet<ulong>();
                for (int index = 0; index < depositEntities.Length; index++)
                {
                    if (!entities.HasComponent<LocalTransform>(depositEntities[index])) continue;
                    ulong id = depositIds[index].Id.Value;
                    resourceDeposits[id] = depositEntities[index];
                    if (!ownedOnly && wanted.Contains(id)) deposits.Add(id);
                }
                for (int index = 0; index < all.Length; index++)
                {
                    Entity entity = all[index];
                    if (!wanted.Contains(identities[index].Id.Value)) continue;
                    if (ownedOnly && !entities.HasComponent<WorldEntityOwner>(entity)) continue;
                    targets.Add(entity);
                    targeted.Add(entity);
                }
                if (deposits.Count != 0)
                    foreach (Entity entity in all)
                        if (entities.HasComponent<C3ConstructionSite>(entity) && entities.HasComponent<C3MineRuntime>(entity) &&
                            deposits.Contains(entities.GetComponentData<C3ConstructionSite>(entity).BoundDepositEntityId) &&
                            targeted.Add(entity))
                            targets.Add(entity);
            }
            return targets;
        }

        // A mine's deposit, claimed by it, is free again. Returns the deposit.
        private static Entity Unbind(EntityManager entities, Entity mine, Dictionary<ulong, Entity> resourceDeposits)
        {
            if (!entities.HasComponent<C3MineRuntime>(mine) || !entities.HasComponent<C3ConstructionSite>(mine) ||
                !resourceDeposits.TryGetValue(entities.GetComponentData<C3ConstructionSite>(mine).BoundDepositEntityId,
                    out Entity deposit) || !entities.Exists(deposit)) return Entity.Null;
            C3ResourceDeposit resource = entities.GetComponentData<C3ResourceDeposit>(deposit);
            if (resource.ClaimedByEntityId == entities.GetComponentData<WorldEntityIdentity>(mine).Id.Value)
            {
                resource.ClaimedByEntityId = 0;
                entities.SetComponentData(deposit, resource);
            }
            return deposit;
        }

        // The objects as an edit records them: units and buildings with their
        // owners and wall state, scenery by name; dead ones (unless a move
        // takes them, as a sunk ship's wreck), dying ones and others left out.
        // Chunk by chunk: an entity's lookup searches its archetype's
        // hundred-odd types. Names are looked up once each.
        private static List<(Entity Entity, C3EditedObject Item)> Capture(EntityManager entities, WorldBootstrap bootstrap,
            IReadOnlyList<Entity> targets, bool dead = false)
        {
            var found = new Dictionary<Entity, C3EditedObject>(targets.Count);
            var chunks = new HashSet<ArchetypeChunk>();
            foreach (Entity target in targets) chunks.Add(entities.GetChunk(target));
            var units = new Dictionary<int, (string Country, string Sid)>();
            var contents = new Dictionary<ContentId, string>();
            var wanted = new HashSet<Entity>(targets);
            EntityTypeHandle entityHandle = entities.GetEntityTypeHandle();
            var poseHandle = entities.GetComponentTypeHandle<LocalTransform>(true);
            var lifeHandle = entities.GetComponentTypeHandle<C3LifeState>(true);
            var indexHandle = entities.GetComponentTypeHandle<C3NationUnitIndex>(true);
            var ownerHandle = entities.GetComponentTypeHandle<WorldEntityOwner>(true);
            var balloonHandle = entities.GetComponentTypeHandle<C3Balloon>(true);
            var wallHandle = entities.GetComponentTypeHandle<C3WallPiece>(true);
            var gateHandle = entities.GetComponentTypeHandle<C3Gate>(true);
            var contentHandle = entities.GetComponentTypeHandle<WorldContentReference>(true);
            BufferTypeHandle<C3LifeRequest> requestHandle = entities.GetBufferTypeHandle<C3LifeRequest>(true);
            foreach (ArchetypeChunk chunk in chunks)
            {
                NativeArray<Entity> chunkEntities = chunk.GetNativeArray(entityHandle);
                NativeArray<LocalTransform> poses = chunk.GetNativeArray(ref poseHandle);
                NativeArray<C3LifeState> lives = chunk.Has(ref lifeHandle) ? chunk.GetNativeArray(ref lifeHandle) : default;
                bool hasOwner = chunk.Has(ref ownerHandle);
                bool balloon = hasOwner && chunk.Has(ref balloonHandle);
                bool owned = hasOwner && chunk.Has(ref indexHandle);
                NativeArray<C3NationUnitIndex> indices = owned ? chunk.GetNativeArray(ref indexHandle) : default;
                NativeArray<WorldEntityOwner> owners = hasOwner ? chunk.GetNativeArray(ref ownerHandle) : default;
                BufferAccessor<C3LifeRequest> requests = owned ? chunk.GetBufferAccessor(ref requestHandle) : default;
                NativeArray<C3WallPiece> walls = chunk.Has(ref wallHandle) ? chunk.GetNativeArray(ref wallHandle) : default;
                NativeArray<C3Gate> gates = chunk.Has(ref gateHandle) ? chunk.GetNativeArray(ref gateHandle) : default;
                // Scenery, or a bridge piece: a building nobody owns.
                bool scenery = !owned && !balloon && chunk.Has(ref contentHandle);
                NativeArray<WorldContentReference> references = scenery ? chunk.GetNativeArray(ref contentHandle) : default;
                if (!owned && !scenery && !balloon) continue;
                C3NationUnitId balloonId = balloon ? C3ObjectPalette.Balloon(bootstrap.Catalogs) : default;
                for (int slot = 0; slot < chunk.Count; slot++)
                {
                    Entity entity = chunkEntities[slot];
                    if (!wanted.Contains(entity) || !dead && lives.IsCreated && !lives[slot].IsAlive) continue;
                    LocalTransform pose = poses[slot];
                    float3 forward = math.mul(pose.Rotation, new float3(0, 0, 1));
                    float yaw = math.degrees(math.atan2(forward.x, forward.z));
                    if (balloon)
                    {
                        found[entity] = new C3EditedObject(owners[slot].SlotId, balloonId.NationSid.ToString(), balloonId.ObjectSid.ToString(),
                            pose.Position.xz, yaw);
                        continue;
                    }
                    if (owned)
                    {
                        if (requests[slot].Length != 0) continue;
                        if (!units.TryGetValue(indices[slot].BlobArrayIndex, out var name))
                        {
                            C3NationUnitId id = C3WorldCatalogAccess.Get(entities).NationUnits.DefinitionAt(indices[slot]).Id;
                            units.Add(indices[slot].BlobArrayIndex, name = (id.NationSid.ToString(), id.ObjectSid.ToString()));
                        }
                        found[entity] = new C3EditedObject(owners[slot].SlotId, name.Country, name.Sid, pose.Position.xz, yaw,
                            walls.IsCreated ? new C3EditedWall(walls[slot].Sprite, gates.IsCreated && gates[slot].Open) : null);
                        continue;
                    }
                    if (!contents.TryGetValue(references[slot].Id, out string content))
                        contents.Add(references[slot].Id, content = bootstrap.Catalog.Content(references[slot].Id).Value);
                    if (content.StartsWith(SceneryPrefix, StringComparison.Ordinal))
                        found[entity] = new C3EditedObject(default, string.Empty, content[SceneryPrefix.Length..], pose.Position.xz, yaw);
                    else if (content.StartsWith(BridgePrefix, StringComparison.Ordinal) &&
                             bootstrap.Catalogs.Rules.Bridge.IsPiece(content[BridgePrefix.Length..]))
                        found[entity] = new C3EditedObject(default, string.Empty, content[BridgePrefix.Length..], pose.Position.xz, yaw);
                }
            }
            var captured = new List<(Entity, C3EditedObject)>(found.Count);
            foreach (Entity target in targets)
                if (found.TryGetValue(target, out C3EditedObject item)) captured.Add((target, item));
            return captured;
        }
    }
}
