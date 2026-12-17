// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Gameplay;
using C3Terrain;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

namespace C3Audio
{
    internal sealed class C3AmbientDirector : IDisposable
    {
        private const float InnerRadius = 20f;
        private const float OuterRadius = 60f;
        private const float WindmillBaseGain = 0.3f;
        private const float SeaBaseGain = 0.5f;
        private const float WaterSampleSpacing = 4f;
        private const int WaterCoverageRows = 12;
        private const int WaterCoverageColumns = 20;
        // The scene target keeps a clearance above the terrain.
        private const float SceneTargetClearance = 5f;
        private const float RefreshSeconds = 0.25f;
        private readonly C3SoundCatalog catalog;
        private readonly C3AudioChannel atmosphere;
        private readonly C3AudioChannel wind;
        private readonly C3AudioChannel town;
        private readonly C3AudioChannel windmill;
        private readonly C3AudioChannel sea;
        private readonly EntityManager entities;
        private readonly EntityQuery buildings;
        private readonly EntityQuery terrain;
        private readonly C3AudioCueResolver cueResolver;
        private float nextRefresh;
        private float townGain;
        private float windmillGain;
        private float seaGain;
        private float currentTownGain;
        private float currentWindmillGain;
        private float currentSeaGain;
        private bool started;

        public C3AmbientDirector(
            C3SoundCatalog sourceCatalog,
            C3AudioVoicePool voices,
            EntityManager entityManager,
            EntityQuery buildingQuery,
            EntityQuery terrainQuery,
            C3AudioCueResolver resolver)
        {
            catalog = sourceCatalog;
            atmosphere = voices.Ambient(0);
            wind = voices.Ambient(1);
            town = voices.Ambient(2);
            windmill = voices.Ambient(3);
            sea = voices.Ambient(4);
            entities = entityManager;
            buildings = buildingQuery;
            terrain = terrainQuery;
            cueResolver = resolver;
        }

        public void Start()
        {
            if (started)
            {
                return;
            }

            started = true;
            atmosphere.Play(
                catalog.ResolveRole("ambient atmosphere"),
                shouldLoop: true,
                volumeScale: 1f);
            wind.Play(
                catalog.ResolveRole("ambient wind"),
                shouldLoop: true,
                volumeScale: 0.2f);
            town.Play(
                catalog.ResolveRole("ambient town"),
                shouldLoop: true,
                volumeScale: 0f);
            windmill.Play(
                catalog.ResolveRole("ambient windmill"),
                shouldLoop: true,
                volumeScale: 0f);
            sea.Play(
                catalog.ResolveRole("ambient sea"),
                shouldLoop: true,
                volumeScale: 0f);
        }

        public void Update(Camera? camera, C3GroundProjection? ground)
        {
            if (!started || camera == null)
            {
                return;
            }

            if (Time.time >= nextRefresh)
            {
                nextRefresh = Time.time + RefreshSeconds;
                BlobAssetReference<C3CombatTerrainBlob> surface = terrain.TryGetSingleton(out C3CombatTerrain combatTerrain)
                    ? combatTerrain.Blob
                    : default;
                if (C3ClientAudioPresentationSystem.TryGetListener(camera, ground, out Vector3 centre, surface))
                {
                    RefreshBuildingGains(BuildingListener(camera, centre));
                    seaGain = SeaGain(camera, centre, surface);
                }
                else
                {
                    townGain = windmillGain = seaGain = 0f;
                }
            }

            float smoothing = 1f - Mathf.Exp(-Time.deltaTime * 2.5f);
            currentTownGain = Mathf.Lerp(currentTownGain, townGain, smoothing);
            currentWindmillGain = Mathf.Lerp(
                currentWindmillGain,
                windmillGain,
                smoothing);
            currentSeaGain = Mathf.Lerp(currentSeaGain, seaGain, smoothing);
            town.SetGain(currentTownGain);
            windmill.SetGain(currentWindmillGain);
            sea.SetGain(currentSeaGain);
        }

        public void Dispose()
        {
            atmosphere.Stop();
            wind.Stop();
            town.Stop();
            windmill.Stop();
            sea.Stop();
            started = false;
        }

        private void RefreshBuildingGains(Vector3 listener)
        {
            townGain = 0f;
            windmillGain = 0f;
            using NativeArray<Entity> matches = buildings.ToEntityArray(
                Allocator.Temp);
            foreach (Entity entity in matches)
            {
                C3ConstructionSite construction = entities.GetComponentData<
                    C3ConstructionSite>(entity);
                C3LifeState life = entities.GetComponentData<C3LifeState>(
                    entity);
                if (construction.Status != C3ConstructionStatus.Complete ||
                    !life.IsAlive)
                {
                    continue;
                }

                C3AmbientEmitterKind kind = cueResolver.Ambience(
                    entities.GetComponentData<C3NationUnitIndex>(entity)
                        .Value);
                if (kind == C3AmbientEmitterKind.None)
                {
                    continue;
                }

                float3 emitter = entities.GetComponentData<LocalTransform>(
                    entity).Position;
                float gain = BuildingGain(listener, emitter, kind);
                if (kind == C3AmbientEmitterKind.Town)
                {
                    townGain = Mathf.Max(townGain, gain);
                }
                else if (kind == C3AmbientEmitterKind.Windmill)
                {
                    windmillGain = Mathf.Max(windmillGain, gain);
                }
            }
        }

        // The view's ground point is nudged toward its scene target.
        internal static Vector3 BuildingListener(Camera camera, Vector3 centre)
        {
            Vector3 towardCamera = camera.transform.position - centre;
            if (towardCamera.y <= 0f)
                return centre;

            Vector3 towardTarget = towardCamera * Mathf.Min(1f, SceneTargetClearance / towardCamera.y);
            return centre + Vector3.Scale(towardTarget, new Vector3(0.1f, 0.3f, 0.1f));
        }

        // The mill keeps its quieter mix even at the same distance as a town.
        internal static float BuildingGain(Vector3 listener, float3 emitter, C3AmbientEmitterKind kind) =>
            ProximityGain(math.distance(listener, emitter)) *
            (kind == C3AmbientEmitterKind.Windmill ? WindmillBaseGain : 1f);

        private static float ProximityGain(float distance) =>
            1f - Mathf.InverseLerp(InnerRadius, OuterRadius, distance);

        // Sea needs both water close enough to hear and water in the view.
        // Sample coverage across the viewport so the closest zoom can still
        // represent a view full of water.
        internal static float SeaGain(Camera camera, Vector3 centre, BlobAssetReference<C3CombatTerrainBlob> terrain)
        {
            if (!terrain.IsCreated || terrain.Value.WaterBounds.Length == 0)
                return 0f;

            ref C3CombatTerrainBlob surface = ref terrain.Value;
            Vector3 listener = centre + Vector3.Scale(camera.transform.position - centre, new Vector3(0.1f, 0.3f, 0.1f));
            float2 horizontal = new(listener.x, listener.z);
            float2 lower = horizontal - OuterRadius;
            float2 upper = horizontal + OuterRadius;
            Vector3 forward = camera.transform.forward;
            float depth = camera.farClipPlane - camera.nearClipPlane;
            float nearestSquared = OuterRadius * OuterRadius;
            int visibleSamples = 0;
            for (int row = 0; row < WaterCoverageRows; row++)
            {
                for (int column = 0; column < WaterCoverageColumns; column++)
                {
                    Ray ray = camera.ViewportPointToRay(new Vector3(
                        (column + 0.5f) / WaterCoverageColumns, (row + 0.5f) / WaterCoverageRows));
                    if (!C3GroundProjection.TryIntersectAxis(ray.origin.x, ray.direction.x, lower.x, upper.x,
                            out float xEntry, out float xExit) ||
                        !C3GroundProjection.TryIntersectAxis(ray.origin.z, ray.direction.z, lower.y, upper.y,
                            out float zEntry, out float zExit))
                        continue;

                    float entry = Mathf.Max(0f, Mathf.Max(xEntry, zEntry));
                    float exit = Mathf.Min(depth / Vector3.Dot(ray.direction, forward), Mathf.Min(xExit, zExit));
                    if (entry < exit && surface.TryIntersectWater(ray.GetPoint(entry), ray.GetPoint(exit), out float3 sample))
                    {
                        visibleSamples++;
                        nearestSquared = math.min(nearestSquared, math.distancesq(listener, sample));
                    }
                }
            }

            if (visibleSamples == 0)
                return 0f;

            // Nearby water can set the falloff even when only a farther part
            // of the same shore is in the view.
            int2 first = (int2)math.ceil(lower / WaterSampleSpacing);
            int2 last = (int2)math.floor(upper / WaterSampleSpacing);
            for (int z = first.y; z <= last.y; z++)
            {
                for (int x = first.x; x <= last.x; x++)
                {
                    float2 point = new float2(x, z) * WaterSampleSpacing;
                    if (!surface.TryWaterSurfaceHeight(point, out float height) || height <= surface.GroundHeight(point))
                        continue;

                    nearestSquared = math.min(nearestSquared, math.distancesq(listener, new float3(point.x, height, point.y)));
                }
            }

            float coverage = (float)visibleSamples / (WaterCoverageColumns * WaterCoverageRows);
            return ProximityGain(Mathf.Sqrt(nearestSquared)) * SeaBaseGain * coverage;
        }
    }
}
