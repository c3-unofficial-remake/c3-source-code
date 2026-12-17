// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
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

    internal sealed partial class C3ServerScripts
    {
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
