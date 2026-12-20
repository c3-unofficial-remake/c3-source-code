// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3Lua;
using C3Navigation;
using C3World;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Scripting
{
    // One step of the editor's terrain brush (C3TerrainBrush): its mode
    // (C3TerrainBrushMode) around a point within a radius, by an amount;
    // level is Flatten's height and Water's floor.
    [C3LuaRecord(Read = true)]
    internal sealed class C3ScriptBrush
    {
        public C3TerrainBrushMode Mode;
        public float X;
        public float Z;
        public float Radius;
        public float Amount;
        public float Level;
    }

    // A road server.terrain.road paints: the terrain tile it lays, by its
    // name in the summer palette, which the editor's Paint window lists on
    // a summer map (a map of another season shows that season's tile in its
    // place, as the palettes share their numbering), the radius of the
    // paint brush that lays it in metres, and the points it runs through,
    // in order.
    [C3LuaRecord(Read = true)]
    internal sealed class C3ScriptRoad
    {
        public string Tile = string.Empty;
        public float Radius;
        public List<float2> Points = new();
    }

    internal sealed partial class C3ServerScripts
    {
        // Paints a road at once as the editor's paint brush does, dragged
        // along the line through its points: one undo entry, saved with the
        // map and sent to every client as the editor's paint is.
        [C3ScriptFunction("terrain.road")]
        private void Road(C3ScriptRoad road)
        {
            Action<C3TerrainPatch> patched = Patched ?? throw new C3LuaException("server.terrain.road: this match's clients are not in its process.");
            if (road.Points.Count < 2 || !(road.Radius > 0) || road.Radius > C3TerrainBrush.MaximumRadius)
                throw new C3LuaException($"server.terrain.road takes two points at least and a radius up to {C3TerrainBrush.MaximumRadius}.");
            string root = Server.Options.Install?.ResolveGameRoot() ?? throw new C3LuaException("server.terrain.road: this server has no game installation.");
            int tile = PaintableTile(C3Terrain.C3TerrainMaterialRegistry.Load(
                C3Assets.C3AssetSet.ForContent(root, C3MatchAddons.Of(Server)), C3Terrain.C3TerrainSeason.Summer), road.Tile);
            if (tile < 0) throw new C3LuaException($"server.terrain.road: the summer palette has no tile {road.Tile} the editor paints.");
            var materials = new uint4();
            materials[tile / 32] = 1u << tile % 32;
            bool joins = false;
            foreach (float2 centre in RoadSteps(road.Points, road.Radius))
            {
                Server.Editing.Stroke(new C3TerrainBrush(C3TerrainBrushMode.Paint, centre, road.Radius, 1f, 0f, materials,
                    new float2(float.NegativeInfinity, float.PositiveInfinity), new float2(0f, 90f), joins), patched);
                joins = true;
            }
        }

        // The summer palette's index of the tile the editor's Paint window
        // lists by that name, the base game's and its addons'; -1 for none.
        private static int PaintableTile(C3Terrain.C3TerrainMaterialRegistry registry, string name)
        {
            int offset = registry.Offset(C3Terrain.C3TerrainSeason.Summer);
            for (int index = 0; index < registry.MapSize && index < C3TerrainBrush.Materials; index++)
                if (registry.Palette[offset + index] is { Paintable: true } tile && tile.Name == name) return index;
            return -1;
        }

        // Where the brush steps along the line through the points: from the
        // first, a step at most spacing apart on each leg, to the last.
        internal static List<float2> RoadSteps(IReadOnlyList<float2> points, float spacing)
        {
            var steps = new List<float2>();
            for (int leg = 1; leg < points.Count; leg++)
            {
                int count = Math.Max(1, (int)Math.Ceiling(math.distance(points[leg - 1], points[leg]) / spacing));
                for (int step = 0; step < count; step++) steps.Add(math.lerp(points[leg - 1], points[leg], step / (float)count));
            }
            if (points.Count > 0) steps.Add(points[^1]);
            return steps;
        }

        // One step of the editor's terrain brush, at once: heights, water
        // and navigation cells change from the next tick on.
        [C3ScriptFunction("terrain.brush")]
        private void Brush(C3ScriptBrush brush)
        {
            Action<C3TerrainPatch> patched = Patched ?? throw new C3LuaException("server.terrain.brush: this match's clients are not in its process.");
            if (!Enum.IsDefined(typeof(C3TerrainBrushMode), brush.Mode) || brush.Radius <= 0 || brush.Radius > C3TerrainBrush.MaximumRadius)
                throw new C3LuaException($"server.terrain.brush takes a mode and a radius up to {C3TerrainBrush.MaximumRadius}.");
            Server.Editing.Stroke(new C3TerrainBrush(brush.Mode,
                new Unity.Mathematics.float2(brush.X, brush.Z), brush.Radius, brush.Amount, brush.Level), patched);
        }

        // The ground's height at a point.
        [C3ScriptFunction("terrain.height")]
        private double Height(float2 at) => Server.Editing.Ground(at);

        // The height a shot meets at a point: the water's surface over
        // water, else the ground's.
        [C3ScriptFunction("terrain.surface")]
        private double Surface(float2 at)
        {
            EntityManager entities = Entities;
            entities.CompleteAllTrackedJobs();
            using EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
            return C3CombatMath.SurfaceHeight(ref query.GetSingleton<C3CombatTerrain>().Blob.Value, at);
        }

        // Whether a body of the medium (C3ObjectMedium) may stand at the
        // point now, buildings and walls counted: false off the map.
        [C3ScriptFunction("terrain.passable")]
        private bool Passable(float2 point, C3ObjectMedium medium)
        {
            EntityManager entities = Entities;
            entities.CompleteAllTrackedJobs();
            ref C3NavigationMapBlob map = ref maps.GetSingleton<C3NavigationMap>().Blob.Value;
            C3NavigationDynamicTags tags = Server.World.GetExistingSystemManaged<C3NavigationObstacleSystem>().DynamicTags;
            C3NavigationTraversalProfile profile = medium == C3ObjectMedium.Water
                ? C3NavigationTraversalProfiles.Water
                : C3NavigationTraversalProfiles.Land;
            return C3NavigationMapQueries.TryWorldToCell(ref map, new float3(point.x, 0f, point.y), out C3NavigationCell cell) &&
                !C3NavigationMapQueries.IsBlocked(ref map, tags, cell, profile);
        }

        // Whether the map's navigation cell at the point is open water, as
        // its terrain lies, objects not counted: false on the shore band.
        [C3ScriptFunction("terrain.water")]
        private bool Water(float2 point)
        {
            _ = Entities;
            ref C3NavigationMapBlob map = ref maps.GetSingleton<C3NavigationMap>().Blob.Value;
            return C3NavigationMapQueries.TryWorldToCell(ref map, new float3(point.x, 0f, point.y), out C3NavigationCell cell) &&
                C3NavigationMapQueries.GetTag(ref map, cell) == C3NavigationTraversalProfiles.WaterTag;
        }

        // The land navigation zone the point's cell belongs to, as paths
        // between zones are found: two points in one zone connect. Nil off
        // the map or for a cell in no zone.
        // The centre of the land navigation zone holding the point, as the
        // zones' graph places it; nil where terrain.zone is.
        [C3ScriptFunction("terrain.zone_centre")]
        private float2? ZoneCentre(float2 point)
        {
            if (Zone(point) is not { } zone) return null;
            EntityManager entities = Entities;
            using EntityQuery topologies = entities.CreateEntityQuery(ComponentType.ReadOnly<C3NavigationTopologyRuntime>());
            return entities.GetComponentData<C3NavigationTopologyRuntime>(topologies.GetSingletonEntity()).Snapshot.Zones[zone].Center;
        }

        [C3ScriptFunction("terrain.zone")]
        private int? Zone(float2 point)
        {
            EntityManager entities = Entities;
            entities.CompleteAllTrackedJobs();
            using EntityQuery topologies = entities.CreateEntityQuery(ComponentType.ReadOnly<C3NavigationMap>(),
                ComponentType.ReadOnly<C3NavigationTopologyRuntime>());
            ref C3NavigationMapBlob map = ref topologies.GetSingleton<C3NavigationMap>().Blob.Value;
            C3NavigationTopologySnapshot topology = entities.GetComponentData<C3NavigationTopologyRuntime>(topologies.GetSingletonEntity()).Snapshot;
            if (!C3NavigationMapQueries.TryWorldToCell(ref map, new float3(point.x, 0f, point.y), out C3NavigationCell cell)) return null;
            int zone = topology.ZoneByCell[cell.Row * map.Width + cell.Column];
            return zone < 0 ? null : zone;
        }

        // Why the "country/object" building may not stand unturned at the
        // point, as the placement rule judges the ground and the buildings
        // there, units not counted (C3ConstructionPlacementResult); Valid
        // where it may.
        [C3ScriptFunction("terrain.placement")]
        private string Placement(string definition, float2 point) =>
            PlacementVerdict(Server.World, definition, point, "server.terrain.placement");

        internal static string PlacementVerdict(World world, string name, float2 point, string call)
        {
            EntityManager entities = world.EntityManager;
            entities.CompleteAllTrackedJobs();
            if (!C3Bot.C3BotNames.TryParse(name, out C3NationUnitId id) ||
                !C3WorldCatalogAccess.Get(entities).Construction.TryGetDefinition(id, out C3ConstructionDefinition? definition))
                throw new C3LuaException($"{call}: nobody builds \"{name}\".");
            using EntityQuery maps = entities.CreateEntityQuery(ComponentType.ReadOnly<C3NavigationMap>());
            using EntityQuery terrains = entities.CreateEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
            return C3ConstructionPlacement.Validate(definition, point, 0, ref maps.GetSingleton<C3NavigationMap>().Blob.Value,
                world.GetExistingSystemManaged<C3NavigationObstacleSystem>().DynamicTags,
                ref terrains.GetSingleton<C3CombatTerrain>().Blob.Value, Array.Empty<C3ConstructionPlacementBlocker>()).ToString();
        }
    }
}
