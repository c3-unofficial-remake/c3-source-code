// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using C3Effects;
using C3Gameplay;
using C3Objects;
using C3Runtime;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Transforms;
using UnityEngine;

namespace C3Presentation
{
    [DisableAutoCreation]
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [UpdateAfter(typeof(C3ReplicaEntitiesGraphicsSystem))]
    [UpdateAfter(typeof(Unity.Rendering.UpdatePresentationSystemGroup))]
    [UpdateBefore(typeof(Unity.Rendering.EntitiesGraphicsSystem))]
    internal partial class C3ReplicaBuildingEffectsSystem : SystemBase
    {
        private readonly Dictionary<Entity, BuildingEmitters> buildings = new();
        private readonly List<Entity> stale = new();
        private EntityQuery candidates;
        private C3BuildingSmokeCatalog? smoke;
        private C3EffectCatalog? effects;
        private C3EffectRenderer? renderer;
        private C3NationUnitCatalog? definitions;
        private double nextRefresh;
        private double scanSeconds;
        private double lastNow;
        private bool active;

        public async ValueTask ConfigureAsync(C3Process process, string gameRoot, C3NationUnitCatalog gameplay,
            C3FrameBudget? budget, CancellationToken cancellationToken)
        {
            using var timing = C3LoadProfiler.Measure(budget?.Progress, "preload/building effects");
            definitions = gameplay;
            // A damaged building is looked for as often as the quickest
            // building's state machine passes.
            scanSeconds = double.PositiveInfinity;
            for (int index = 0; index < gameplay.Count; index++)
            {
                C3GameplayDefinition definition = gameplay.DefinitionAt(index).Definition;
                if (definition.Building && definition.Combat.DecisionIntervalMilliseconds > 0)
                    scanSeconds = System.Math.Min(scanSeconds, definition.Combat.DecisionIntervalMilliseconds / 1000d);
            }
            smoke = budget == null ? new C3BuildingSmokeCatalog(gameRoot) :
                await Task.Run(() => new C3BuildingSmokeCatalog(gameRoot), cancellationToken);
            effects = await C3EffectCatalog.LoadAsync(process.Settings.Current, gameRoot, budget, cancellationToken,
                C3Assets.C3AssetSet.ForGameRoot(gameRoot).NamedValue("building smoke"));
            renderer = new C3EffectRenderer(effects);
        }

        public void SetPresentationActive(bool value) => active = value;

        internal void ResetTimeline()
        {
            buildings.Clear();
            stale.Clear();
            nextRefresh = 0;
            lastNow = 0;
            renderer?.Clear();
        }

        protected override void OnCreate()
        {
            candidates = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3Building, C3Health, C3NationUnitIndex,
                    C3EntitiesGraphicsBinding, LocalTransform>()
                .Build(this);
        }

        protected override void OnUpdate()
        {
            if (!active || renderer == null || smoke == null || definitions == null) return;
            // The presented simulation time, as unit animation. It starts at
            // the first synchronised frame; if it ever steps back (a re-sync),
            // the smoke restarts from the buildings' state rather than freezing.
            if (!SystemAPI.TryGetSingleton(out C3ReplicaClock clock) || clock.IsSynchronized == 0) return;
            double now = clock.PresentedSeconds;
            if (now < lastNow)
            {
                buildings.Clear();
                nextRefresh = now;
            }

            lastNow = now;
            if (now >= nextRefresh) nextRefresh = RefreshBuildings(now);
            renderer.Clear();
            stale.Clear();
            foreach ((Entity entity, BuildingEmitters building) in buildings)
            {
                if (!EntityManager.Exists(entity) || !EntityManager.HasComponent<C3EntitiesGraphicsBinding>(entity))
                {
                    stale.Add(entity);
                    continue;
                }
                if (EntityManager.HasComponent<C3LifeState>(entity) &&
                    !EntityManager.GetComponentData<C3LifeState>(entity).IsAlive)
                {
                    stale.Add(entity);
                    continue;
                }
                LocalTransform transform = EntityManager.GetComponentData<LocalTransform>(entity);
                C3EntitiesGraphicsBinding binding = EntityManager.GetComponentData<C3EntitiesGraphicsBinding>(entity);
                Vector3 origin = binding.GroundedTransform(transform).Position;
                Quaternion turn = Quaternion.Euler(0f, 90f * C3BuildingTurn.Of(EntityManager, entity), 0f);
                for (int index = 0; index < building.StartTimes.Count; index++)
                {
                    C3SmokePoint point = building.Points[index];
                    renderer.Add(point.SourceLocalToWorld(origin, turn),
                        (float)(now - building.StartTimes[index]), building.Seed + (uint)index);
                }
            }
            foreach (Entity entity in stale) buildings.Remove(entity);
            renderer.Render();
        }

        // Each building's smoke follows its state machine, which passes at
        // its prop's interval; the next refresh is the soonest pass due.
        private double RefreshBuildings(double now)
        {
            double next = double.PositiveInfinity;
            using NativeArray<Entity> entities = candidates.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in entities)
            {
                C3Health health = EntityManager.GetComponentData<C3Health>(entity);
                if (health.CurrentHitPoints >= health.MaximumHitPoints && !buildings.ContainsKey(entity)) continue;
                C3NationUnitId id = C3WorldCatalogAccess.IdOf(EntityManager, entity);
                if (!definitions!.TryGet(id, out C3NationUnit? definition)) continue;
                int interval = definition.Definition.Combat.DecisionIntervalMilliseconds;
                if (interval <= 0) continue;
                if (buildings.TryGetValue(entity, out BuildingEmitters due) && now < due.NextProgress)
                {
                    next = System.Math.Min(next, due.NextProgress);
                    continue;
                }
                next = System.Math.Min(next, now + interval / 1000d);
                bool complete = !EntityManager.HasComponent<C3ConstructionSite>(entity) ||
                    EntityManager.GetComponentData<C3ConstructionSite>(entity).Status == C3ConstructionStatus.Complete;
                if (!buildings.TryGetValue(entity, out BuildingEmitters building))
                {
                    // Below the smoke threshold a new entry is dropped again
                    // further down; creating it on every refresh was garbage
                    // every frame.
                    if (!complete || C3BuildingSmokeCatalog.TargetPointIndex(health.CurrentHitPoints,
                            health.MaximumHitPoints, definition.Definition.SlowDeath, 1, definitions!.Death.SlowDeathHitPoints) < 0) continue;
                    IReadOnlyList<C3SmokePoint> points = smoke!.Resolve(id.ObjectSid.ToString());
                    if (points.Count == 0) continue;
                    uint seed = EntityManager.HasComponent<WorldEntityIdentity>(entity)
                        ? (uint)EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id.Value : (uint)entity.Index;
                    building = new BuildingEmitters(points, seed);
                    buildings.Add(entity, building);
                }
                int targetIndex = complete ? C3BuildingSmokeCatalog
                    .TargetPointIndex(health.CurrentHitPoints,
                        health.MaximumHitPoints, definition.Definition.SlowDeath,
                        building.Points.Count, definitions!.Death.SlowDeathHitPoints) : -1;
                int target = Mathf.Clamp(targetIndex + 1, 0,
                    building.Points.Count);
                int progressTick = building.ProgressTick++;
                building.NextProgress = now + interval / 1000d;
                if (building.StartTimes.Count > target && building.Random.NextFloat() > 0.5f)
                    building.StartTimes.RemoveAt(building.StartTimes.Count - 1);
                // The original's building state creates one point on every seventh
                // progress tick when the random gate accepts it.
                if (building.StartTimes.Count < target &&
                    C3BuildingSmokeCatalog.IsCreationTick(progressTick))
                {
                    float rejectionChance = C3BuildingSmokeCatalog
                        .CreationRejectionThreshold(building.StartTimes.Count,
                            targetIndex + 1, building.Points.Count);
                    if (building.Random.NextFloat() > rejectionChance)
                        building.StartTimes.Add(now);
                }
                if (target == 0 && building.StartTimes.Count == 0) buildings.Remove(entity);
            }
            return System.Math.Min(next, now + scanSeconds);
        }

        protected override void OnDestroy()
        {
            renderer?.Dispose();
            effects?.Dispose();
            renderer = null;
            effects = null;
            buildings.Clear();
        }

        private sealed class BuildingEmitters
        {
            public BuildingEmitters(IReadOnlyList<C3SmokePoint> points, uint seed)
            {
                Points = points;
                Seed = seed;
                Random = new Unity.Mathematics.Random(seed == 0 ? 1 : seed);
            }
            public IReadOnlyList<C3SmokePoint> Points { get; }
            public List<double> StartTimes { get; } = new();
            public uint Seed { get; }
            public Unity.Mathematics.Random Random;
            public int ProgressTick;
            public double NextProgress;
        }
    }
}
