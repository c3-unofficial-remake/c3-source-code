// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Gameplay;
using C3Objects;
using C3Runtime;
using C3Water;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

namespace C3Presentation
{
    // Shots and fragments landing in water, as the client presents them:
    // where, how hard (1 for a drawn shot), when (presented seconds) and a
    // seed for the splash's look.
    internal interface IC3WaterImpacts
    {
        event System.Action<float3, float, float, uint>? WaterImpacted;
    }

    // The wakes enhancement (C3Enhancements.Wakes): the ships the client
    // sees stamp their wakes into the foam buffer around the view
    // (C3WakeFoam), and the shots that land in water splash
    // (C3WaterSplashes). Off, it keeps nothing and draws nothing. A ship fog
    // hides from the local view stamps nothing, or its course would show
    // through the fog.
    [DisableAutoCreation]
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [UpdateAfter(typeof(C3ReplicaEntitiesGraphicsSystem))]
    [UpdateAfter(typeof(C3ReplicaCombatPresentationSystem))]
    // The pose drawn this frame, interpolated between ticks, not the last
    // tick's: the stamps keep to the hull at every frame.
    [UpdateAfter(typeof(C3Replication.C3ClientTemporalSamplingSystem))]
    internal partial class C3ShipWakeSystem : SystemBase
    {
        // Ships come and go far less often than frames pass.
        private const double ScanSeconds = 0.25;
        public const string SampleName = "C3 Ship Wakes";
        private static readonly Unity.Profiling.ProfilerMarker UpdateMarker = new(SampleName);

        private readonly List<Entity> ships = new();
        // Each ship's wake as last stamped. A ship fog hides loses its
        // entry and starts afresh when it shows again, so no stroke joins
        // where it was to where it shows across the fog.
        private readonly Dictionary<Entity, C3WakeFoam.Wake> emitting = new();
        private readonly List<Entity> hidden = new();
        private readonly List<Entity> stamped = new();
        private readonly List<Entity> sailing = new();
        private readonly Plane[] frustum = new Plane[6];
        private EntityQuery terrains;
        private readonly Dictionary<int, Hull?> hulls = new();
        private EntityQuery units;
        private C3Process? process;
        private C3NationUnitCatalog? definitions;
        private IC3WaterImpacts? combat;
        private C3WaterInstance? water;
        private WakeWater? given;
        private C3WakeFoam? foam;
        private C3WaterSplashes? splashes;
        private Vector2 focus;
        private bool enabled;
        private bool active;
        private double nextScan;
        private double lastNow;

        internal C3WakeFoam? Foam => foam;

        internal C3WaterSplashes? Splashes => splashes;

        internal IReadOnlyCollection<Entity> Emitting => emitting.Keys;

        // A ship's wake as last stamped: where its stern stroke ends.
        internal bool TryGetWake(Entity ship, out C3WakeFoam.Wake wake) => emitting.TryGetValue(ship, out wake);

        // The ships that stamped foam this frame.
        internal IReadOnlyList<Entity> Stamped => stamped;

        // Where the foam buffer centres in a world with no camera on it.
        internal Vector2? Focus { get; set; }

        public void Configure(C3Process owner, C3NationUnitCatalog gameplay, IC3WaterImpacts shots)
        {
            process = owner;
            definitions = gameplay;
            combat = shots;
            combat.WaterImpacted += OnWaterImpacted;
            process.Settings.Changed += ApplySettings;
            ApplySettings();
        }

        public void SetWater(C3WaterInstance? mapWater)
        {
            water = mapWater;
            given = null;
            ReleaseWakes();
        }

        // The water a world without a drawn map draws its splashes on: the
        // noise their foam dissolves, the rendering layers, how far above a
        // field's level the surface lies and the level where no field is.
        internal void SetWater(Texture waveMap, uint renderingLayers, float surfaceOffset, float level)
        {
            water = null;
            given = new WakeWater(waveMap, renderingLayers, surfaceOffset, level);
            ReleaseWakes();
        }

        private bool TryGetWater(out WakeWater look)
        {
            if (given is { } fixedLook)
            {
                look = fixedLook;
                return true;
            }

            look = default;
            if (water is not { HasWater: true } || water.Material?.GetTexture("_WaveMap") is not { } waveMap) return false;
            look = new WakeWater(waveMap, water.RenderingLayerMask, water.SurfaceOffset, water.ReflectionHeight);
            return true;
        }

        private readonly struct WakeWater
        {
            public WakeWater(Texture waveMap, uint renderingLayers, float surfaceOffset, float level)
            {
                WaveMap = waveMap;
                RenderingLayers = renderingLayers;
                SurfaceOffset = surfaceOffset;
                Level = level;
            }

            public Texture WaveMap { get; }
            public uint RenderingLayers { get; }
            public float SurfaceOffset { get; }
            public float Level { get; }
        }

        public void SetPresentationActive(bool value)
        {
            active = value;
            if (!active) ClearWakes();
        }

        protected override void OnCreate()
        {
            units = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3NationUnitIndex, LocalTransform>()
                .WithNone<C3Building>()
                .Build(this);
            terrains = GetEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
        }

        protected override void OnDestroy()
        {
            if (combat != null) combat.WaterImpacted -= OnWaterImpacted;
            if (process != null) process.Settings.Changed -= ApplySettings;
            ReleaseWakes();
        }

        protected override void OnUpdate()
        {
            if (!enabled || !active) return;
            using Unity.Profiling.ProfilerMarker.AutoScope sample = UpdateMarker.Auto();
            if (!SystemAPI.TryGetSingleton(out C3ReplicaClock clock) || clock.IsSynchronized == 0) return;
            double now = clock.PresentedSeconds;
            if (now < lastNow) ClearWakes();
            float seconds = (float)(now - lastNow);
            lastNow = now;
            if (now >= nextScan)
            {
                Scan();
                nextScan = now + ScanSeconds;
            }

            SelectEmitting();
            if (!TryGetWater(out WakeWater look) || !Prepare(look)) return;
            // A world without a drawn map has no view of it to cull against.
            Camera? camera = given == null ? Camera.main : null;
            sailing.Clear();
            sailing.AddRange(emitting.Keys);
            if (Focus is { } fixedFocus) focus = fixedFocus;
            else if (camera != null && ViewOnWater(camera, look.Level) is { } seen) focus = seen;
            else if (camera == null && sailing.Count != 0) focus = Centre(sailing);
            foam!.Begin(focus, seconds);
            stamped.Clear();
            foreach (Entity ship in sailing)
            {
                if (hulls[EntityManager.GetComponentData<C3NationUnitIndex>(ship).BlobArrayIndex] is not { } hull) continue;
                // The hull as drawn: its selection box fits the hull alone.
                if (EntityManager.HasComponent<C3Selectable>(ship))
                {
                    C3Selectable box = EntityManager.GetComponentData<C3Selectable>(ship);
                    if (box.LocalBoundsExtents.z > 0.1f && box.LocalBoundsExtents.x > 0.05f)
                        hull = new Hull(box.LocalBoundsExtents.z * 2f, math.min(box.LocalBoundsExtents.x * 2f, box.LocalBoundsExtents.z),
                            box.LocalBoundsCenter.z);
                }
                LocalTransform pose = EntityManager.GetComponentData<LocalTransform>(ship);
                float3 forward = math.rotate(pose.Rotation, math.forward());
                float2 heading = math.normalizesafe(forward.xz, new float2(0f, 1f));
                float2 middle = pose.Position.xz + heading * hull.Middle;
                C3WakeFoam.Wake wake = emitting[ship];
                int before = foam.Stamps.Count;
                foam.Ship(ref wake, pose.Position.xz, middle, heading, hull.Length, hull.Beam, seconds);
                emitting[ship] = wake;
                if (foam.Stamps.Count != before) stamped.Add(ship);
            }

            foam.End();
            if (camera != null) GeometryUtility.CalculateFrustumPlanes(camera, frustum);
            splashes!.Render(now, camera != null ? frustum : null);
        }

        // The middle of the ships a world with no view sails.
        private Vector2 Centre(List<Entity> fleet)
        {
            float2 low = new(float.MaxValue), high = new(float.MinValue);
            foreach (Entity ship in fleet)
            {
                float2 at = EntityManager.GetComponentData<LocalTransform>(ship).Position.xz;
                low = math.min(low, at);
                high = math.max(high, at);
            }

            float2 centre = (low + high) * 0.5f;
            return new Vector2(centre.x, centre.y);
        }

        // Where the camera's centre ray meets the water: the foam buffer
        // covers the water the view looks at.
        private static Vector2? ViewOnWater(Camera camera, float level)
        {
            Transform view = camera.transform;
            Vector3 forward = view.forward;
            if (forward.y > -1e-3f) return null;
            float distance = (view.position.y - level) / -forward.y;
            Vector3 point = view.position + forward * distance;
            return new Vector2(point.x, point.z);
        }

        private void SelectEmitting()
        {
            C3ClientFogView fog = World.GetExistingSystemManaged<C3ClientFogSystem>()?.View ?? default;
            hidden.Clear();
            foreach (Entity ship in emitting.Keys)
                if (!Afloat(ship) || !fog.IsVisible(EntityManager.GetComponentData<LocalTransform>(ship).Position.xz))
                    hidden.Add(ship);
            foreach (Entity ship in hidden) emitting.Remove(ship);
            foreach (Entity ship in ships)
                if (!emitting.ContainsKey(ship) && Afloat(ship) &&
                    fog.IsVisible(EntityManager.GetComponentData<LocalTransform>(ship).Position.xz))
                    emitting.Add(ship, default);
        }

        private bool Afloat(Entity ship) =>
            EntityManager.Exists(ship) && EntityManager.HasComponent<LocalTransform>(ship) &&
            EntityManager.HasComponent<C3NationUnitIndex>(ship) &&
            (!EntityManager.HasComponent<C3LifeState>(ship) || EntityManager.GetComponentData<C3LifeState>(ship).IsAlive);

        // The surface of the water field under a point, as the water draws
        // it; a map's fields may lie at different heights.
        private float WaterLevel(in WakeWater look, float2 position) =>
            terrains.TryGetSingleton(out C3CombatTerrain terrain) &&
            C3CombatMath.TryWaterHeight(ref terrain.Blob.Value, position, out float level)
                ? level + look.SurfaceOffset
                : look.Level;

        private void ApplySettings()
        {
            bool next = process!.Settings.Current.Enhancement(C3Enhancements.Wakes);
            if (next == enabled) return;
            enabled = next;
            if (!enabled) ReleaseWakes();
        }

        private void OnWaterImpacted(float3 position, float strength, float now, uint seed)
        {
            if (!enabled || !active || !TryGetWater(out WakeWater look)) return;
            // A splash fog hides would show where the shot fell.
            C3ClientFogView fog = World.GetExistingSystemManaged<C3ClientFogSystem>()?.View ?? default;
            if (!fog.IsVisible(position.xz)) return;
            if (!Prepare(look)) return;
            splashes!.Splash(new Vector3(position.x, WaterLevel(look, position.xz), position.z), strength, now, seed);
            // The churned water a splash leaves lingers in the foam buffer
            // after its rings have run out.
            foam!.Disc(position.xz, 0.9f * math.sqrt(math.clamp(strength, 0.2f, 1.5f)), 0.25f * strength);
        }

        private bool Prepare(in WakeWater look)
        {
            if (foam != null) return true;
            Shader buffer = Shader.Find("C3/Wake Foam");
            Shader rings = Shader.Find("C3/Water Foam");
            Shader spray = Shader.Find("C3/Water Spray");
            if (buffer == null || rings == null || spray == null)
            {
                Debug.LogError("C3 wakes: the wake shaders are missing; wakes stay off.");
                enabled = false;
                return false;
            }

            foam = new C3WakeFoam(buffer);
            splashes = new C3WaterSplashes(rings, spray, look.WaveMap, look.RenderingLayers);
            return true;
        }

        internal void ClearWakes()
        {
            foam?.Clear();
            splashes?.Clear();
            emitting.Clear();
            nextScan = 0;
        }

        private void ReleaseWakes()
        {
            foam?.Dispose();
            foam = null;
            splashes?.Dispose();
            splashes = null;
            ships.Clear();
            emitting.Clear();
            nextScan = 0;
        }

        private void Scan()
        {
            ships.Clear();
            using NativeArray<Entity> entities = units.ToEntityArray(Allocator.Temp);
            using NativeArray<C3NationUnitIndex> indices = units.ToComponentDataArray<C3NationUnitIndex>(Allocator.Temp);
            for (int index = 0; index < entities.Length; index++)
            {
                C3NationUnitIndex unit = indices[index];
                if (!unit.IsResolved) continue;
                if (!hulls.TryGetValue(unit.BlobArrayIndex, out Hull? hull))
                {
                    hull = HullOf(definitions!.DefinitionAt(unit).Definition);
                    hulls.Add(unit.BlobArrayIndex, hull);
                }

                if (hull != null) ships.Add(entities[index]);
            }
        }

        // A ship without a hull box of its own is sized by its bounding radius.
        private static Hull? HullOf(C3GameplayDefinition definition)
        {
            if (definition.Combat.CorpseProfile != C3CorpseProfile.Ship) return null;
            C3ShotObstacleBounds box = definition.ShotObstacleBounds;
            float length = box.Maximum.z - box.Minimum.z;
            float beam = box.Maximum.x - box.Minimum.x;
            if (length > 0.1f && beam > 0.05f)
            {
                float middle = (box.Maximum.z + box.Minimum.z) * 0.5f;
                // A transformed box faces the other way along both axes.
                return new Hull(length, math.min(beam, length * 0.5f), box.Transformed ? -middle : middle);
            }

            float radius = math.max(definition.BoundingRadius, 0.5f);
            return new Hull(radius * 2f, radius * 0.6f, 0f);
        }

        private readonly struct Hull
        {
            public Hull(float length, float beam, float middle)
            {
                Length = length;
                Beam = beam;
                Middle = middle;
            }

            public float Length { get; }
            public float Beam { get; }
            public float Middle { get; }
        }
    }
}
