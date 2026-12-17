// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Effects;
using C3Gameplay;
using C3Objects;
using C3Runtime;
using C3Terrain;
using C3Water;
using C3World;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;

namespace C3Presentation
{
    // The original's explosion of buildings and ships.
    [DisableAutoCreation]
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [UpdateAfter(typeof(C3ReplicaEntitiesGraphicsSystem))]
    [UpdateAfter(typeof(Unity.Rendering.UpdatePresentationSystemGroup))]
    [UpdateBefore(typeof(Unity.Rendering.EntitiesGraphicsSystem))]
    internal partial class C3ReplicaBuildingDeathEffectsSystem : SystemBase
    {
        private static readonly C3SmokePoint EffectOrigin = new(
            Vector3.zero,
            Vector3.forward);

        // An effect the deaths play, with the instances it shows.
        private sealed class EffectSlot
        {
            public EffectSlot(C3EffectCatalog catalog) => (Catalog, Renderer) = (catalog, new C3EffectRenderer(catalog));
            public C3EffectCatalog Catalog { get; }
            public C3EffectRenderer Renderer { get; }
            public readonly List<EffectInstance> Instances = new();
        }

        // A debris projectile's model, its trail and what its landing plays:
        // its children's effect on the ground, its water explosion's on water.
        private sealed class DebrisKind
        {
            public C3DebrisMeshRenderer Renderer = null!;
            // The debris of the other season, for buildings on ground of it.
            public C3DebrisMeshRenderer OtherRenderer = null!;
            public C3FragmentTrailRenderer? Trail;
            public EffectSlot? Impact;
            public EffectSlot? Splash;
        }

        private readonly Dictionary<string, EffectSlot> effectSlots = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, C3FragmentTrailRenderer> trails = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, DebrisKind> debrisKinds = new(StringComparer.OrdinalIgnoreCase);
        // The death nodes by their index among the world's projectiles.
        private readonly Dictionary<int, C3ProjectileNodeDefinition> deathNodes = new();
        private readonly List<DebrisInstance> debris = new();
        private EffectSlot? flash;
        private EntityQuery deaths;
        private C3ConstructionCatalog? construction;
        private C3ExplosionCatalog? explosionCatalog;
        private C3ObjectSeason season;
        private C3GroundProjection? ground;
        private C3NationUnitCatalog? gameplay;
        private C3WaterInstance? water;
        private double lastNow;
        private bool active;
        private C3MatchPlayersClient? players;

        // The water splashes debris landings show now.
        internal int SplashCount
        {
            get
            {
                int count = 0;
                var seen = new HashSet<EffectSlot>();
                foreach (DebrisKind kind in debrisKinds.Values)
                    if (kind.Splash != null && seen.Add(kind.Splash)) count += kind.Splash.Instances.Count;
                return count;
            }
        }

        public async ValueTask ConfigureAsync(C3Process process, string gameRoot, C3ConstructionCatalog constructionCatalog,
            C3NationUnitCatalog gameplayCatalog, C3ObjectVisualResolver visualResolver,
            C3ObjectSeason season, C3GroundProjection groundProjection, C3FrameBudget? budget,
            CancellationToken cancellationToken)
        {
            using var timing = C3LoadProfiler.Measure(budget?.Progress, "preload/death effects");
            construction = constructionCatalog;
            gameplay = gameplayCatalog;
            C3ExplosionCatalog explosions = gameplayCatalog.Explosions ??
                throw new System.IO.InvalidDataException("The gameplay data has no death explosions.");
            explosionCatalog = explosions;
            this.season = season;
            C3ObjectSeason other = season == C3ObjectSeason.Winter ? C3ObjectSeason.Summer : C3ObjectSeason.Winter;

            async ValueTask<EffectSlot> Slot(string effect)
            {
                if (effectSlots.TryGetValue(effect, out EffectSlot? known)) return known;
                var slot = new EffectSlot(await C3EffectCatalog.LoadAsync(process.Settings.Current, gameRoot, budget,
                    cancellationToken, effect));
                effectSlots.Add(effect, slot);
                return slot;
            }

            // The effect the first node of a landing's burst with one plays.
            async ValueTask<EffectSlot?> Landing(C3ProjectileChildrenDefinition burst)
            {
                foreach (int node in burst.Nodes)
                {
                    string effect = explosions.Graph[node].Presentation.Effect;
                    if (effect.Length != 0) return await Slot(effect);
                }
                return null;
            }

            flash = await Slot(explosions.DeathFlash);
            foreach (int index in explosions.BuildingNodes.Concat(explosions.ShipNodes))
            {
                C3ProjectileNodeDefinition node = explosions.Graph[index];
                if (node.Propagation != C3ProjectilePropagation.Debris)
                {
                    if (node.Presentation.Effect.Length != 0) await Slot(node.Presentation.Effect);
                    continue;
                }
                string model = node.Presentation.Model;
                if (debrisKinds.ContainsKey(model)) continue;
                var kind = new DebrisKind
                {
                    Renderer = await C3DebrisMeshRenderer.CreateAsync(process, gameRoot, visualResolver, season,
                        model, budget, cancellationToken),
                    OtherRenderer = await C3DebrisMeshRenderer.CreateAsync(process, gameRoot, visualResolver, other,
                        model, budget, cancellationToken),
                    Impact = await Landing(node.Children),
                    Splash = node.CustomExplosions.Count > (int)C3ExplosionMedium.Water
                        ? await Landing(node.CustomExplosions[(int)C3ExplosionMedium.Water]) : null,
                };
                string trail = node.Presentation.TrailEffect;
                if (trail.Length != 0)
                {
                    if (!trails.TryGetValue(trail, out C3FragmentTrailRenderer? renderer))
                        trails.Add(trail, renderer = await C3FragmentTrailRenderer.CreateAsync(gameRoot, trail, budget, cancellationToken));
                    kind.Trail = renderer;
                }
                debrisKinds.Add(model, kind);
            }
            ground = groundProjection;
        }

        public void SetPresentationActive(bool value) => active = value;

        internal void ResetTimeline()
        {
            foreach (EffectSlot slot in effectSlots.Values)
            {
                slot.Instances.Clear();
                slot.Renderer.Clear();
            }
            debris.Clear();
            lastNow = 0;
            foreach (DebrisKind kind in debrisKinds.Values)
            {
                kind.Renderer.Clear();
                kind.OtherRenderer.Clear();
            }
            foreach (C3FragmentTrailRenderer trail in trails.Values) trail.Clear();
        }

        public void SetPlayers(C3MatchPlayersClient matchPlayers) => players = matchPlayers;

        // The map's water, where debris splashes instead of raising dust.
        public void SetWater(C3WaterInstance? mapWater) => water = mapWater;

        internal Bounds CaptureBounds(Bounds subject)
        {
            foreach (DebrisInstance fragment in debris)
                subject.Encapsulate(new Bounds(fragment.Trajectory.PositionAt((float)(lastNow - fragment.StartTime)), Vector3.one * 2));
            foreach (DebrisKind kind in debrisKinds.Values)
                if (kind.Splash != null)
                    foreach (EffectInstance splash in kind.Splash.Instances)
                        subject.Encapsulate(new Bounds(splash.SourceLocalToWorld.GetColumn(3), Vector3.one * 4));
            return subject;
        }

        // Exercise the resident effect meshes before a proof starts. No gameplay
        // events are injected and the real effect lists remain untouched.
        internal void PrepareCapture(Vector3 origin)
        {
            foreach (EffectSlot slot in effectSlots.Values)
            {
                C3EffectRenderer renderer = slot.Renderer;
                renderer.Clear();
                renderer.Add(EffectOrigin.SourceLocalToWorld(origin), .1f, 1);
                renderer.Render();
                renderer.Clear();
            }
            foreach (DebrisKind kind in debrisKinds.Values)
            {
                foreach (C3DebrisMeshRenderer renderer in new[] { kind.Renderer, kind.OtherRenderer })
                {
                    renderer.Clear();
                    for (int variant = 0; variant < renderer.VariantCount; variant++)
                        renderer.Add(variant, origin, Quaternion.identity, 1);
                    renderer.Render();
                    renderer.Clear();
                }
            }
            foreach (C3FragmentTrailRenderer trailRenderer in trails.Values)
            {
                trailRenderer.Clear();
                var trail = new C3FragmentTrail();
                for (int sample = 0; sample < 4; sample++)
                    trailRenderer.Add(trail, origin + Vector3.right * sample, sample * C3AuthoredTime.SecondsPerAuthoredFrame);
                trailRenderer.Render();
                trailRenderer.Clear();
            }
        }

        protected override void OnCreate()
        {
            deaths = GetEntityQuery(ComponentType.ReadWrite<C3ReplicaExplosiveDeath>());
        }

        protected override void OnUpdate()
        {
            if (!active || construction == null || flash == null || explosionCatalog == null || ground == null || gameplay == null)
            {
                return;
            }

            // The presented simulation time, as unit animation. It starts at
            // the first synchronised frame; a step back (a re-sync) drops the
            // effects in flight, whose start times it no longer matches.
            if (!SystemAPI.TryGetSingleton(out C3ReplicaClock clock) || clock.IsSynchronized == 0) return;
            double now = clock.PresentedSeconds;
            if (now < lastNow)
                ResetTimeline();

            lastNow = now;
            ObserveDeaths(clock);
            RenderDebris(now);
            foreach (EffectSlot slot in effectSlots.Values) Render(slot.Renderer, slot.Catalog, slot.Instances, now);
        }

        private void ObserveDeaths(C3ReplicaClock clock)
        {
            if (deaths.IsEmpty) return;
            DynamicBuffer<C3ReplicaExplosiveDeath> pending = deaths.GetSingletonBuffer<C3ReplicaExplosiveDeath>();
            int retained = 0;
            for (int index = 0; index < pending.Length; index++)
            {
                C3ReplicaExplosiveDeath death = pending[index];
                Entity entity = death.Value;
                if (!EntityManager.Exists(entity) ||
                    !EntityManager.HasComponent<C3NationUnitIndex>(entity) ||
                    !EntityManager.HasComponent<LocalTransform>(entity) ||
                    !EntityManager.HasComponent<C3LifeState>(entity)) continue;
                C3LifeState life = EntityManager.GetComponentData<C3LifeState>(entity);
                if (life.IsAlive) continue;
                if (!EntityManager.HasComponent<C3EntitiesGraphicsBinding>(entity))
                {
                    pending[retained++] = death;
                    continue;
                }
                CreateDeathEffects(entity, life, life.DeathTick / (double)clock.TicksPerSecond);
            }
            pending.ResizeUninitialized(retained);
        }

        private void CreateDeathEffects(Entity entity, C3LifeState life, double now)
        {
            var id = C3WorldCatalogAccess.IdOf(EntityManager, entity);
            if (!gameplay!.TryGet(id, out C3NationUnit? unit)) return;
            bool ship = unit.Definition.Medium == C3ObjectMedium.Water;
            if (unit.Definition.Usage is C3ObjectUsage.WeakWall or C3ObjectUsage.Fisher) return;
            if (unit.Definition.Usage == C3ObjectUsage.HardWall && players != null)
                foreach (var result in players.Results)
                    if (result.Result == C3PlayerResult.Victorious) return;
            if (EntityManager.HasComponent<C3ConstructionSite>(entity))
            {
                var site = EntityManager.GetComponentData<C3ConstructionSite>(entity);
                if (site.Status == C3ConstructionStatus.Unfinished && site.VisualStage < 2) return;
            }
            var transform = EntityManager.GetComponentData<LocalTransform>(entity);
            uint seed = life.CorpseSeed;
            using var catalogs = EntityManager.CreateEntityQuery(typeof(C3NationUnitCatalogReference));
            var catalog = catalogs.GetSingleton<C3NationUnitCatalogReference>();
            ref var data = ref catalog.Blob.Value;
            using var terrainQuery = EntityManager.CreateEntityQuery(typeof(C3CombatTerrain));
            var terrain = terrainQuery.GetSingleton<C3CombatTerrain>();
            float2 halfMap = new float2(terrain.Blob.Value.Width, terrain.Blob.Value.Height) * 0.5f;
            using var emissions = new Unity.Collections.NativeList<C3DeathExplosionEmission>(Unity.Collections.Allocator.Temp);
            if (ship) C3DeathExplosions.Ship(emissions, transform.Position, seed, ref data, halfMap);
            else
            {
                if (!construction!.TryGetDefinition(id, out C3ConstructionDefinition? definition)) return;
                var index = EntityManager.GetComponentData<C3NationUnitIndex>(entity);
                ref var gameplayDefinition = ref data.DefinitionAt(index.BlobArrayIndex);
                C3DeathExplosions.Building(emissions, transform.Position, definition, C3BuildingTurn.Of(EntityManager, entity),
                    C3DeathExplosions.BoundsHeight(ref gameplayDefinition, transform.Scale), seed, ref data, halfMap);
            }
            if (deathNodes.Count == 0)
            {
                // The world's death lists hold the catalog's in its order.
                for (int index = 0; index < data.BuildingDeathNodes.Length; index++)
                    deathNodes[data.BuildingDeathNodes[index]] = explosionCatalog!.Graph[explosionCatalog.BuildingNodes[index]];
                for (int index = 0; index < data.ShipDeathNodes.Length; index++)
                    deathNodes[data.ShipDeathNodes[index]] = explosionCatalog!.Graph[explosionCatalog.ShipNodes[index]];
            }
            foreach (var emission in emissions)
            {
                ref var node = ref data.Projectiles[emission.Node];
                if (!deathNodes.TryGetValue(emission.Node, out C3ProjectileNodeDefinition? definition)) continue;
                if (node.Propagation != C3ProjectilePropagation.Debris)
                {
                    if (effectSlots.TryGetValue(definition.Presentation.Effect, out EffectSlot? effect))
                        effect.Instances.Add(new EffectInstance(EffectOrigin.SourceLocalToWorld(emission.Position), now, emission.Seed));
                }
                else if (debrisKinds.TryGetValue(definition.Presentation.Model, out DebrisKind? kind))
                    CreateDebris(emission, kind, now, node.Gravity);
            }
            flash!.Instances.Add(new EffectInstance(EffectOrigin.SourceLocalToWorld(transform.Position), now, seed));
        }
        private void CreateDebris(C3DeathExplosionEmission emission, DebrisKind kind, double now, float gravity)
        {
            Vector3 position = emission.Position;
            Vector3 velocity = emission.Velocity;
            var random = new Unity.Mathematics.Random(emission.Seed);
            Vector3 up = random.NextFloat3(-1f, 1f);
            Vector3 direction = random.NextFloat3(-1f, 1f);
            up.z = -up.z;
            direction.z = -direction.z;
            debris.Add(new DebrisInstance
            {
                Trajectory = new C3DebrisTrajectory(position, velocity, gravity),
                StartTime = now,
                Rotation = Quaternion.LookRotation(direction, up),
                RotationSpeed = random.NextFloat(2f, 10f),
                RotationAxis = Vector3.Cross(new Vector3(velocity.x, 0, velocity.z), Vector3.up).normalized,
                Scale = random.NextFloat(1f, 1.6f),
                Kind = kind,
                // The season of the ground the building stood on.
                OtherSeason = ground != null && C3EntitiesGraphicsWorldPresentation.ObjectSeasonAt(ground.Heightmap, season,
                    position.x, position.z) != season,
                Variant = random.NextInt(0, kind.Renderer.VariantCount),
                Seed = random.NextUInt(),
                Trail = new C3FragmentTrail()
            });
        }

        private void RenderDebris(double now)
        {
            foreach (DebrisKind kind in debrisKinds.Values)
            {
                kind.Renderer.Clear();
                kind.OtherRenderer.Clear();
            }
            foreach (C3FragmentTrailRenderer trail in trails.Values) trail.Clear();
            float surface = water is { HasWater: true } ? water.ReflectionHeight : float.MinValue;
            for (int index = debris.Count - 1; index >= 0; index--)
            {
                DebrisInstance fragment = debris[index];
                float age = (float)(now - fragment.StartTime);
                bool landed = false;
                float previous = fragment.PreviousAge;
                // Sweep the arc in authored-frame intervals so a slow render
                // frame cannot carry a fragment through a ridge.
                while (previous < age)
                {
                    float next = Mathf.Min(age, previous + C3AuthoredTime.SecondsPerAuthoredFrame);
                    Vector3 point = fragment.Trajectory.PositionAt(next);
                    if (!ground!.TrySample(point.x, point.z, out float height))
                    {
                        landed = true;
                        break;
                    }
                    if (point.y <= Mathf.Max(height, surface))
                    {
                        float low = previous;
                        float high = next;
                        for (int iteration = 0; iteration < 8; iteration++)
                        {
                            float middle = (low + high) * 0.5f;
                            Vector3 sample = fragment.Trajectory.PositionAt(middle);
                            if (sample.y <= Mathf.Max(ground.Height(sample.x, sample.z), surface)) high = middle;
                            else low = middle;
                        }
                        Vector3 impact = fragment.Trajectory.PositionAt(high);
                        float bottom = ground.Height(impact.x, impact.z);
                        impact.y = Mathf.Max(bottom, surface);
                        (surface > bottom ? fragment.Kind.Splash : fragment.Kind.Impact)?.Instances.Add(new EffectInstance(
                            EffectOrigin.SourceLocalToWorld(impact), fragment.StartTime + high, fragment.Seed));
                        landed = true;
                        break;
                    }
                    previous = next;
                }
                if (landed)
                {
                    debris[index] = debris[^1];
                    debris.RemoveAt(debris.Count - 1);
                    continue;
                }
                fragment.PreviousAge = age;
                debris[index] = fragment;
                Quaternion rotation = Quaternion.AngleAxis(
                    age * fragment.RotationSpeed * Mathf.Rad2Deg, fragment.RotationAxis) * fragment.Rotation;
                (fragment.OtherSeason ? fragment.Kind.OtherRenderer : fragment.Kind.Renderer).Add(
                    fragment.Variant, fragment.Trajectory.PositionAt(age), rotation, fragment.Scale);
                fragment.Kind.Trail?.Add(fragment.Trail, fragment.Trajectory.PositionAt(age), age);
            }
            foreach (DebrisKind kind in debrisKinds.Values)
            {
                kind.Renderer.Render();
                kind.OtherRenderer.Render();
            }
            foreach (C3FragmentTrailRenderer trail in trails.Values) trail.Render();
        }

        private static void Render(
            C3EffectRenderer renderer,
            C3EffectCatalog catalog,
            List<EffectInstance> effects,
            double now)
        {
            renderer.Clear();
            for (int index = effects.Count - 1; index >= 0; index--)
            {
                EffectInstance effect = effects[index];
                float age = (float)(now - effect.StartTime);
                if (age >= catalog.MaximumDuration)
                {
                    effects.RemoveAt(index);
                    continue;
                }

                renderer.Add(effect.SourceLocalToWorld, age, effect.Seed);
            }

            renderer.Render();
        }

        protected override void OnDestroy()
        {
            foreach (EffectSlot slot in effectSlots.Values)
            {
                slot.Renderer.Dispose();
                slot.Catalog.Dispose();
            }
            foreach (DebrisKind kind in debrisKinds.Values)
            {
                kind.Renderer.Dispose();
                kind.OtherRenderer.Dispose();
            }
            foreach (C3FragmentTrailRenderer trail in trails.Values) trail.Dispose();
            effectSlots.Clear();
            debrisKinds.Clear();
            trails.Clear();
            deathNodes.Clear();
            flash = null;
            debris.Clear();
        }

        internal readonly struct EffectInstance
        {
            public EffectInstance(
                Matrix4x4 sourceLocalToWorld,
                double startTime,
                uint seed)
            {
                SourceLocalToWorld = sourceLocalToWorld;
                StartTime = startTime;
                Seed = seed;
            }

            public Matrix4x4 SourceLocalToWorld { get; }
            public double StartTime { get; }
            public uint Seed { get; }
        }

        private struct DebrisInstance
        {
            public C3DebrisTrajectory Trajectory;
            public double StartTime;
            public float PreviousAge;
            public Quaternion Rotation;
            public float RotationSpeed;
            public Vector3 RotationAxis;
            public float Scale;
            public DebrisKind Kind;
            public bool OtherSeason;
            public int Variant;
            public uint Seed;
            public C3FragmentTrail Trail;
        }
    }

}
