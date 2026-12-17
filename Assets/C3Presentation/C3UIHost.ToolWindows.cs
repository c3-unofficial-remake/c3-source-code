// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Audio;
using C3Gameplay;
using C3Lobby;
using C3MapGenerator;
using C3Objects;
using C3Runtime;
using C3Terrain;
using C3UI;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.CustomGame;
using C3UI.Screens.Lobby;
using C3UI.Screens.Menu;
using C3UI.Screens.Settings;
using C3UI.Screens.Statistics;
using C3UI.Screens.UnitControl;
using C3Bot;
using C3World;
using Unity.Entities;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;
using C3Net;
using C3Replication;

namespace C3Presentation
{
    // The editor's tool windows: scenery, Landscape templates, terrain,
    // the Inspector and research.
    public sealed partial class C3UIHost
    {
        internal void OpenScenery()
        {
            if (MatchClient() is not { } client || MatchHud() is not { } hud || CheatsBar == null) return;
            var catalogs = C3WorldCatalogAccess.Get(client.World.EntityManager);
            C3CellSeason shown = MapSeason;
            thumbnails ??= new C3ObjectThumbnails();
            var graphics = client.World.GetExistingSystemManaged<C3ReplicaEntitiesGraphicsSystem>();
            var view = new C3SceneryPaletteView(SceneryGroups(session.Text, catalogs, shown), sid => thumbnails.Picture(sid,
                graphics?.RequestPicture(new ContentKey(catalogs.Rules.Bridge.ContentKey(sid)),
                    catalogs.Rules.Bridge.IsPiece(sid) ? WorldObjectKind.Building : WorldObjectKind.Environment)));
            view.Chosen += client.Editing.BeginScenery;
            view.Random.SetValueWithoutNotify(client.Editing.RandomScenery);
            view.Random.RegisterValueChangedCallback(evt => client.Editing.RandomScenery = evt.newValue);
            view.SetSelected(client.Editing.PlacementScenery);
            view.Mode.SetValueWithoutNotify(sceneryMode.ToString());
            view.Mode.RegisterValueChangedCallback(evt =>
            {
                sceneryMode = Enum.Parse<C3SceneryBrushMode>(evt.newValue);
                if (focusedToolWindow == CheatsScenery) client.Editing.Scattering = Scattering;
            });
            view.Radius.SetValueWithoutNotify(client.Editing.BrushRadius);
            view.Radius.RegisterValueChangedCallback(evt => client.Editing.BrushRadius = evt.newValue);
            view.Density.SetValueWithoutNotify(client.Editing.SceneryDensity);
            view.Density.RegisterValueChangedCallback(evt => client.Editing.SceneryDensity = evt.newValue);
            view.ShowReadings();
            CheatsScenery = new C3CheatsPanel("cheats-scenery", "ui.cheats.scenery", "Scenery", view);
            CheatsScenery.SelectionCancelled += client.Editing.CancelPlacement;
            CheatsScenery.Closed += CloseScenery;
            CheatsBar.Scenery.Checked = true;
            RememberFold(CheatsScenery);
            hud.ShowWindow(CheatsScenery);
            ShowEditorToolsAvailable();
        }

        private C3SceneryBrushMode sceneryMode;
        private C3SceneryBrushMode? Scattering => sceneryMode == C3SceneryBrushMode.Place ? null : sceneryMode;

        internal void CloseScenery()
        {
            if (CheatsScenery == null) return;
            MatchHud()?.HideWindow(CheatsScenery);
            CheatsScenery.RemoveFromHierarchy();
            CheatsScenery = null;
            if (CheatsBar != null) CheatsBar.Scenery.Checked = false;
        }

        // The season the edited map shows (C3Terrain.C3Heightmap.Shown).
        private C3CellSeason MapSeason => session.MapEditor.Open?.Source switch
        {
            C3GeneratedWorldSource generated => (C3CellSeason)(generated.Generated.Season + 1),
            C3MatchWorldSource map => (C3CellSeason)(map.World.Scene.Season + 1),
            _ => C3CellSeason.Summer
        };

        internal void OpenTemplates()
        {
            if (MatchClient() is not { } client || MatchHud() is not { } hud || CheatsBar == null) return;
            var view = new C3PatternPaletteView(session.Text, client.Editing.PatternGroups());
            view.Chosen += client.Editing.BeginPatterns;
            C3Terrain.C3Heightmap? shown = session.Match.Current?.Presentation?.Terrain?.Heightmap;
            client.Editing.SeasonAt = shown == null ? null : at => shown.ShownAt(at.x, at.y);
            view.Terrain.SetValueWithoutNotify(client.Editing.PatternTerrain);
            view.Terrain.RegisterValueChangedCallback(evt => client.Editing.PatternTerrain = evt.newValue);
            view.SetSelected(client.Editing.PlacementPattern);
            CheatsTemplates = new C3CheatsPanel("cheats-templates", "ui.cheats.templates", "Landscape templates", view);
            CheatsTemplates.SelectionCancelled += client.Editing.CancelPlacement;
            CheatsTemplates.Closed += CloseTemplates;
            CheatsBar.Templates.Checked = true;
            RememberFold(CheatsTemplates);
            hud.ShowWindow(CheatsTemplates);
            ShowEditorToolsAvailable();
        }

        internal void CloseTemplates()
        {
            if (CheatsTemplates == null) return;
            MatchHud()?.HideWindow(CheatsTemplates);
            CheatsTemplates.RemoveFromHierarchy();
            CheatsTemplates = null;
            if (CheatsBar != null) CheatsBar.Templates.Checked = false;
        }

        // Each window keeps its choice; focus decides which tool takes the map.
        internal void OpenTerrain()
        {
            if (MatchClient() is not { } client || MatchHud() is not { } hud || CheatsBar == null) return;
            C3Terrain.C3TerrainInstance? terrain = session.Match.Current?.Presentation?.Terrain;
            var tiles = terrain?.PaintableMaterials() ?? Array.Empty<(int, string)>();
            // The first tile until one is chosen.
            if (tiles.Count != 0 && client.Editing.PaintMaterials.Equals(default(Unity.Mathematics.uint4)))
                client.Editing.PaintMaterials = C3TerrainPage.Pick(tiles[0].Index);
            var page = new C3TerrainPage(session.Text, terrainMode,client.Editing.BrushRadius, client.Editing.BrushStrength, tiles,
                index => terrain?.TilePreview(index), client.Editing.PaintMaterials, client.Editing.PaintHeights,
                client.Editing.PaintSlopes, client.Editing.WaterDepth, client.Editing.WaterDepthAbsolute, client.Editing.PaintsShore,
                client.Editing.PaintSeason);
            page.SeasonChanged += season => client.Editing.PaintSeason = season;
            page.WaterChanged += (depth, absolute, shore) =>
            {
                client.Editing.WaterDepth = depth;
                client.Editing.WaterDepthAbsolute = absolute;
                client.Editing.PaintsShore = shore;
            };
            page.MaterialsChanged += materials => client.Editing.PaintMaterials = materials;
            page.FiltersChanged += (heights, slopes) =>
            {
                client.Editing.PaintHeights = heights;
                client.Editing.PaintSlopes = slopes;
            };
            page.ModeChanged += mode =>
            {
                terrainMode = mode;
                if (focusedToolWindow == CheatsTerrain) client.Editing.Sculpting = mode;
            };
            page.RadiusChanged += radius => client.Editing.BrushRadius = radius;
            page.StrengthChanged += strength => client.Editing.BrushStrength = strength;
            CheatsTerrain = new C3CheatsPanel("cheats-terrain", "ui.cheats.terrain", "Terrain", page);
            CheatsTerrain.Closed += CloseTerrain;
            CheatsBar.Terrain.Checked = true;
            RememberFold(CheatsTerrain);
            hud.ShowWindow(CheatsTerrain);
            ShowEditorToolsAvailable();
        }

        // The Inspector: the editor's selection by kind, owners editable for
        // all at once through the undoable owner edit; it follows the
        // selection and the replicas a few times a second. In Play it reads
        // the game's selection and edits nothing: the edits are the paused
        // editor's.
        internal void OpenInspector()
        {
            if (session.MapEditor.Play is { Mode: not (C3EditorPlayMode.Edit or C3EditorPlayMode.Play) } || MatchClient() is not { } client ||
                MatchHud() is not { } hud || CheatsBar == null) return;
            var page = new C3ObjectInspectorPage(CheatSides(client)
                .Select(side => (side.SlotId.Value.ToString(CultureInfo.InvariantCulture), side.DisplayName)).ToList(),
                session.Editor);
            page.OwnerChanged += (group, side) =>
            {
                var owner = new PlayerSlotId(uint.Parse(side, CultureInfo.InvariantCulture));
                // A start given to another side is that side's, at the same place.
                if (group.Kind == C3InspectedKind.Starts && group.Ids.Count == 1)
                {
                    var from = new PlayerSlotId((uint)group.Ids[0]);
                    if (from != owner && client.Editing.Starts.TryGetValue(from, out Unity.Mathematics.float2 at))
                        client.Editing.EditStarts(new (PlayerSlotId, Unity.Mathematics.float2?)[] { (from, null), (owner, at) });
                }
                else if (group.Kind != C3InspectedKind.Starts) client.Editing.ChangeOwner(group.Ids.ToArray(), owner);
            };
            // A slider's newest value, sent a few times a second; one drag of
            // one state over the same objects is one undo entry.
            (C3InspectedGroup Group, C3ObjectStateField Field, float Value)? pending = null;
            (C3ObjectStateField Field, string Ids, float At)? dragging = null;
            page.StateChanged += (group, field, value) =>
            {
                if (group.Kind != C3InspectedKind.Starts)
                {
                    pending = (group, field, value);
                    return;
                }
                // Starts move by one offset, their centre to the value typed.
                float? now = group.Fields.First(each => each.Field == field).Value;
                if (now is not { } centre) return;
                var by = new Unity.Mathematics.float2(field == C3ObjectStateField.X ? value - centre : 0f,
                    field == C3ObjectStateField.Z ? value - centre : 0f);
                client.Editing.EditStarts(group.Ids.Select(id => new PlayerSlotId((uint)id))
                    .Where(client.Editing.Starts.ContainsKey)
                    .Select(start => (start, (Unity.Mathematics.float2?)(client.Editing.Starts[start] + by))).ToList());
            };
            void Send()
            {
                if (pending is not { } edit) return;
                pending = null;
                // Play sets the states it allows on the running server, with no
                // undo: Play's undo is the return to Edit.
                if (page.Playing)
                {
                    if (edit.Field is C3ObjectStateField.HitPoints or C3ObjectStateField.Amount or C3ObjectStateField.Stage
                        or C3ObjectStateField.Regrowths)
                        client.Editing.SetState(edit.Group.Ids.ToArray(), edit.Field, edit.Value, joins: false, record: false);
                    return;
                }
                // A pose moves them all by one offset or turn, which snaps
                // walls to their cells: the centre to the value, or the first's yaw.
                if (edit.Field is C3ObjectStateField.X or C3ObjectStateField.Z or C3ObjectStateField.Yaw)
                {
                    var replication = client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
                    float? now = edit.Group.Fields.First(field => field.Field == edit.Field).Value;
                    if (now == null && replication != null && replication.TryGetReplicaEntity(edit.Group.Ids[0], out Entity first))
                        now = C3ObjectInspection.Pose(client.World.EntityManager, first).Yaw;
                    if (now is not { } from) return;
                    float by = edit.Value - from;
                    client.Editing.Move(edit.Group.Ids.ToArray(), edit.Field switch
                    {
                        C3ObjectStateField.X => new Unity.Mathematics.float2(by, 0f),
                        C3ObjectStateField.Z => new Unity.Mathematics.float2(0f, by),
                        _ => default
                    }, edit.Field == C3ObjectStateField.Yaw ? by : 0f);
                    return;
                }
                string ids = string.Join(",", edit.Group.Ids);
                bool joins = dragging is { } last && last.Field == edit.Field && last.Ids == ids &&
                    Time.realtimeSinceStartup - last.At < DragSeconds;
                client.Editing.SetState(edit.Group.Ids.ToArray(), edit.Field, edit.Value, joins);
                dragging = (edit.Field, ids, Time.realtimeSinceStartup);
            }
            // Every component is read again for a new selection; in Edit, whose
            // match is paused, after an edit once its replicas have it; in Play,
            // where the simulation runs, every few seconds.
            string? componentsOf = null;
            float componentsDue = 0f;
            void Edited(C3ObjectEditReply _) => componentsDue = Time.realtimeSinceStartup + ComponentsAfterEdit;
            client.Editing.ObjectsEdited += Edited;
            page.RegisterCallback<DetachFromPanelEvent>(_ => client.Editing.ObjectsEdited -= Edited);
            IReadOnlyCollection<ulong> selected = Array.Empty<ulong>();
            page.GateRequested += group => client.Editing.MakeGate(group.Ids.ToArray());
            page.ComponentFieldChanged += (component, path, value) =>
            {
                if (!page.Playing && component.Tag is Type type) client.Editing.SetField(selected, type, path, value);
            };
            void Refresh()
            {
                page.Playing = session.MapEditor.Play?.Mode != C3EditorPlayMode.Edit;
                selected = page.Playing ? GameSelection(client)
                    : MatchHud()?.EditorSelection?.Invoke() ?? Array.Empty<ulong>();
                string of = string.Join(",", selected);
                float now = Time.realtimeSinceStartup;
                bool due = of != componentsOf || now >= componentsDue;
                if (due)
                {
                    componentsOf = of;
                    componentsDue = page.Playing ? now + ComponentsInPlay : float.PositiveInfinity;
                }
                var groups = C3ObjectInspection.Inspected(session.Text, client, selected).ToList();
                if (!page.Playing && StartsInspected(client) is { } starts) groups.Add(starts);
                page.Show(groups, due ? C3ObjectInspection.Components(client, selected) : null);
            }
            Refresh();
            page.schedule.Execute(Refresh).Every(250);
            page.schedule.Execute(Send).Every(100);
            CheatsInspector = new C3CheatsPanel("cheats-inspector", "ui.cheats.inspector", "Inspector", page);
            CheatsInspector.Closed += CloseInspector;
            CheatsBar.Inspector.Checked = true;
            RememberFold(CheatsInspector);
            hud.ShowWindow(CheatsInspector);
        }

        // The editor's selected starts: their side, alone, and their centre.
        private C3InspectedGroup? StartsInspected(C3ClientSession client)
        {
            List<PlayerSlotId> sides = (MatchHud()?.EditorStartSelection?.Invoke() ?? Array.Empty<PlayerSlotId>())
                .Where(client.Editing.Starts.ContainsKey).OrderBy(side => side.Value).ToList();
            if (sides.Count == 0) return null;
            Unity.Mathematics.float2 centre = sides.Aggregate(Unity.Mathematics.float2.zero,
                (sum, side) => sum + client.Editing.Starts[side]) / sides.Count;
            return new C3InspectedGroup(C3InspectedKind.Starts, sides.Select(side => (ulong)side.Value).ToList(),
                sides.Count == 1 ? sides[0].Value.ToString(CultureInfo.InvariantCulture) : null,
                Array.Empty<(string, string, string)>(), new[]
                {
                    new C3InspectedField(C3ObjectStateField.X, "ui.cheats.inspector_x", "X", centre.x, null),
                    new C3InspectedField(C3ObjectStateField.Z, "ui.cheats.inspector_z", "Z", centre.y, null)
                });
        }

        // The ids of the replicas the game's selection holds.
        private static ulong[] GameSelection(C3ClientSession client)
        {
            using EntityQuery query = client.World.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3Selected>(),
                ComponentType.ReadOnly<WorldEntityIdentity>());
            using Unity.Collections.NativeArray<WorldEntityIdentity> selected =
                query.ToComponentDataArray<WorldEntityIdentity>(Unity.Collections.Allocator.Temp);
            return selected.Select(identity => identity.Id.Value).ToArray();
        }

        internal void CloseInspector()
        {
            if (CheatsInspector == null) return;
            MatchHud()?.HideWindow(CheatsInspector);
            CheatsInspector.RemoveFromHierarchy();
            CheatsInspector = null;
            if (CheatsBar != null) CheatsBar.Inspector.Checked = false;
        }

        // When the components section reads the selection again: a moment
        // after an edit, for its replicas, and in Play every few seconds.
        private const float ComponentsAfterEdit = 0.5f, ComponentsInPlay = 3f;
        // A slider's steps that come this soon after each other are one drag.
        private const float DragSeconds = 1f;

        internal void CloseTerrain()
        {
            if (CheatsTerrain == null) return;
            MatchHud()?.HideWindow(CheatsTerrain);
            CheatsTerrain.RemoveFromHierarchy();
            CheatsTerrain = null;
            if (CheatsBar != null) CheatsBar.Terrain.Checked = false;
        }

        // The editor's research window on a side (Players > Research, Player
        // settings); open, it shows that side.
        private void OpenResearch(PlayerSlotId side)
        {
            if (CheatsBar is not { } bar) return;
            researchSide = side;
            if (cheatsDialogs.TryGetValue(bar.Research, out C3CheatsDialog? open))
                open.Q<C3UI.Screens.Menu.C3ResearchPage>()?.Show(side);
            else ToggleCheatsDialog(bar.Research);
        }

        private PlayerSlotId researchSide;

        // The editor's selection for the research window: each object's id,
        // definition and own research level, as the replicas hold them.
        private IReadOnlyList<(ulong Id, C3NationUnitId Definition, int Level)> ResearchSelection(C3ClientSession client)
        {
            EntityManager entities = client.World.EntityManager;
            var replication = client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
            var selected = new List<(ulong, C3NationUnitId, int)>();
            if (replication == null || session.MapEditor.Play is { Mode: not C3EditorPlayMode.Edit }) return selected;
            foreach (ulong id in MatchHud()?.EditorSelection?.Invoke() ?? Array.Empty<ulong>())
            {
                if (!replication.TryGetReplicaEntity(id, out Entity entity) || !entities.HasComponent<C3NationUnitIndex>(entity) ||
                    !entities.HasComponent<WorldEntityOwner>(entity)) continue;
                int level = C3ClientReplicationReceiveSystem.EconomyOf(entities, entities.GetComponentData<WorldEntityOwner>(entity).SlotId.Value)
                    ?.Hosts.TryGetValue(id, out C3ResearchHostState host) == true ? host.IndividualLevel : 0;
                selected.Add((id, C3WorldCatalogAccess.IdOf(entities, entity), level));
            }
            return selected;
        }
    }
}
