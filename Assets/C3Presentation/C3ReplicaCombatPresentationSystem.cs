// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using C3Effects;
using C3Gameplay;
using C3Navigation;
using C3Objects;
using C3Runtime;
using C3Assets;
using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Rendering;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Rendering;
using C3Replication;

namespace C3Presentation
{
    // A flying projectile's original model, drawn by Entities Graphics. The
    // visual follows its replica and, once the replica despawns, finishes the
    // flight on the presentation timeline until the matching Impact event.
    internal struct C3ProjectileVisual : IComponentData
    {
        public Entity Replica;
        public ulong SourceEntityId;
        public int Weapon;
        public short Node;
        public byte WeaponSlot;
        public byte RotateToTangent;
        public byte Trail;
        public byte Stuck;
        public byte Debris;
        // A cannonball: it shakes the trees it flies low past or lands by.
        public byte ShakesTrees;
        public int Model;
        public float3 Position;
        public float3 Velocity;
        public float Gravity;
        public quaternion Rotation;
        public float Seconds;
        public uint Seed;
    }

    // Marks a replica projectile whose visual has been created.
    internal struct C3ProjectileVisualBound : IComponentData
    {
    }

    [InternalBufferCapacity(0)]
    internal struct C3ProjectileTrailPoint : IBufferElementData
    {
        public float3 Position;
        public float Time;
    }

    internal readonly struct C3CombatSoundCue
    {
        public C3CombatSoundCue(string sound, float3 position, ulong emitterId)
        {
            Sound = sound;
            Position = position;
            EmitterId = emitterId;
        }

        // The original's sound index; its sound library names the family.
        public string Sound { get; }
        public float3 Position { get; }
        public ulong EmitterId { get; }
    }

    // Presents authoritative combat: the original's projectile models and
    // trails, muzzle and impact effects, and the original's sound of each
    // projectile node.
    // It never writes gameplay state; a lost event loses only its effect.
    [DisableAutoCreation]
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [UpdateAfter(typeof(C3ReplicaEntitiesGraphicsSystem))]
    [UpdateAfter(typeof(UpdatePresentationSystemGroup))]
    [UpdateBefore(typeof(EntitiesGraphicsSystem))]
    internal partial class C3ReplicaCombatPresentationSystem : SystemBase, IC3WaterImpacts
    {
        private const float ImpactPairingDistance = 1.5f;
        private const int MaximumGraphDepth = 8;
        private static readonly ProfilerMarker BindMarker = new("C3.Presentation.Combat.Bind");
        private static readonly ProfilerMarker VisualsMarker = new("C3.Presentation.Combat.Visuals");
        private static readonly ProfilerMarker EventsMarker = new("C3.Presentation.Combat.Events");
        private static readonly ProfilerMarker TrailsMarker = new("C3.Presentation.Combat.Trails");
        private static readonly ProfilerMarker EffectsMarker = new("C3.Presentation.Combat.Effects");

        private readonly List<WeaponPresentation> weapons = new();
        private readonly Dictionary<int, int> weaponIndices = new();
        private Dictionary<string, int>? nodeIndices;
        private readonly List<ModelPresentation> models = new();
        private readonly Dictionary<string, int> modelIndices = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> trailNames = new();
        private readonly List<EffectInstance> effects = new();
        private readonly List<Entity> expired = new();
        private readonly List<Orphan> orphans = new();
        private readonly List<C3ReplicatedEvent> impacts = new();
        private EntityQuery newReplicas;
        private EntityQuery boundReplicas;
        private EntityQuery visuals;
        private EntityQuery trails;
        private EntityQuery terrains;
        private C3ClientReplicationReceiveSystem? receiver;
        private C3WorldCatalogs? catalogs;
        private C3EffectCatalog? effectCatalog;
        private C3EffectRenderer? effectRenderer;
        private Material? trailMaterial;
        private Texture2D? trailTexture;
        private Mesh? trailMesh;
        private NativeArray<float4x4> modelBases;
        private NativeArray<TrailStyle> trailStyles;
        private int flameEffect = -1;
        // The trail whose effect also draws a sprite: a flame following its
        // projectile, by its index among the trails plus one; 0 for none.
        private byte flameTrail;
        // The effect a simulated point landing in water splashes with.
        private string simulatedSplash = "";
        private Camera? camera;
        private const float MaximumStepSeconds = 0.25f;
        private float lastNow;
        private bool clockStarted;
        private ulong lastEventSequence;
        private uint eventRestarts;
        private uint randomState = 1;
        private bool active;
        private C3CombatScorch? scorch;
        // Null while the shot light enhancement is off.
        private C3ShotLights? shotLights;
        // Null while the tree sway enhancement is off.
        private C3TreeShakes? treeShakes;
        // Every cannonball's place this frame, kept between frames.
        private NativeQueue<TreePass> treePasses;
        private EntityQuery swayingTrees;
        private int swayingTreeCount = -1;
        private float treeTopsMeasured = float.NegativeInfinity;
        public int ScorchCount => scorch?.Count ?? 0;
        internal int ShotLightCount => shotLights?.Count ?? 0;
        internal int EffectCount => effects.Count;

        // How much longer smoke lingers and how much larger it draws, as a
        // script's screen.smoke asks: the shot, its flash and its sound keep their timing.
        internal (float Lifetime, float Scale) Smoke { get; set; } = (1f, 1f);

        public event Action<C3CombatSoundCue>? SoundCued;
        // A presented Shot event: its source entity, the effects it spawned
        // and where they spawned.
        public event Action<ulong, int, float3>? ShotPresented;

        // A shot or a fragment went into the water: where, how hard (1 for a
        // drawn shot), when (presented seconds) and a seed for its look.
        public event Action<float3, float, float, uint>? WaterImpacted;

        private C3Process? process;

        public async ValueTask ConfigureAsync(C3Process process, string gameRoot, C3ObjectVisualResolver visualResolver,
            C3ObjectSeason season, EntitiesGraphicsSystem graphics, C3FrameBudget? budget,
            CancellationToken cancellationToken, WorldBootstrap? bootstrap = null)
        {
            using var timing = C3LoadProfiler.Measure(budget?.Progress, "preload/combat effects and projectiles");
            this.process = process;
            process.Settings.Changed += FollowEnhancements;
            FollowEnhancements();
            receiver = World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
            catalogs = C3WorldCatalogAccess.Get(EntityManager);
            var decalNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> effectNames = new(StringComparer.OrdinalIgnoreCase);
            HashSet<string> modelNames = new(StringComparer.OrdinalIgnoreCase);
            HashSet<string> trailSet = new(StringComparer.OrdinalIgnoreCase);
            C3NationUnitCatalog definitions = catalogs.NationUnits;
            HashSet<C3NationUnitId>? reachable = null;
            if (bootstrap != null)
            {
                reachable = new HashSet<C3NationUnitId>();
                foreach (var tree in C3MatchVisualPlan.ReachableDefinitions(catalogs, bootstrap.Blueprint.Participants).Values)
                    reachable.UnionWith(tree);
                // An original battle places units its participants' nations
                // never produce: all of its players are the mission nation.
                List<C3NationUnitId> placed = new();
                foreach (GenesisEntityDeclaration declaration in bootstrap.Baseline.Entities)
                {
                    if (declaration is OwnedGenesisEntityDeclaration owned &&
                        C3NationUnitId.TryFromDefinitionKey(bootstrap.Catalog.Definition(owned.DefinitionId),
                            out C3NationUnitId id))
                        placed.Add(id);
                }
                // The cheat palette places any nation's objects at runtime.
                if (bootstrap.StartRules.Cheats)
                {
                    for (int offset = 0; offset < definitions.Count; offset++)
                    {
                        if (C3ObjectPalette.Contains(catalogs, definitions.DefinitionAt(offset)))
                            placed.Add(definitions.DefinitionAt(offset).Id);
                    }
                }
                reachable.UnionWith(C3MatchVisualPlan.Produced(catalogs, placed));
            }
            // A simulated point that lands in water splashes with its water
            // explosion's effect; the server sends only that it did.
            void FindSplash(IReadOnlyList<C3ProjectileNodeDefinition> graph)
            {
                if (simulatedSplash.Length != 0) return;
                foreach (C3ProjectileNodeDefinition node in graph)
                {
                    if (node.Propagation != C3ProjectilePropagation.Simulated ||
                        node.CustomExplosions.Count <= (int)C3ExplosionMedium.Water) continue;
                    foreach (int splash in node.CustomExplosions[(int)C3ExplosionMedium.Water].Nodes)
                    {
                        if (graph[splash].Presentation.Effect.Length == 0) continue;
                        simulatedSplash = graph[splash].Presentation.Effect;
                        effectNames.Add(simulatedSplash);
                        return;
                    }
                }
            }
            if (definitions.Explosions != null) FindSplash(definitions.Explosions.Graph);
            for (int offset = 0; offset < definitions.Count; offset++)
            {
                if (reachable != null && !reachable.Contains(definitions.DefinitionAt(offset).Id)) continue;
                foreach (C3WeaponMountDefinition weapon in definitions.DefinitionAt(offset).Definition.Combat.Weapons)
                {
                    FindSplash(weapon.ProjectileGraph);
                    foreach (C3ProjectileNodeDefinition node in weapon.ProjectileGraph)
                    {
                        C3ProjectilePresentationDefinition presentation = node.Presentation;
                        decalNames.UnionWith(presentation.ExplosionDecals);
                        if (node.LifetimeSeconds == 0)
                        {
                            string effect = presentation.UseOwnerEffect ? weapon.ShotEffect : presentation.Effect;
                            if (effect.Length != 0) effectNames.Add(effect);
                        }
                        else if (presentation.IsVisible)
                        {
                            modelNames.Add(presentation.Model);
                            if (presentation.TrailEffect.Length != 0) trailSet.Add(presentation.TrailEffect);
                        }
                    }
                }
            }

            scorch = await C3CombatScorch.CreateAsync(process, gameRoot, decalNames,
                C3ObjectSeasons.Decal(season), budget, cancellationToken);
            C3Assets.C3AssetSet sections = C3Assets.C3AssetSet.ForGameRoot(gameRoot, budget?.Progress);
            trailNames.AddRange(trailSet);
            C3Assets.C3AssetData effectData = sections.Of("effects");
            trailStyles = new NativeArray<TrailStyle>(Math.Max(1, trailNames.Count), Allocator.Persistent);
            for (int index = 0; index < trailNames.Count; index++)
            {
                C3TrailDefinition definition = budget == null ? C3TrailSource.Load(sections, trailNames[index]) :
                    await Task.Run(() => C3TrailSource.Load(sections, trailNames[index]), cancellationToken);
                trailStyles[index] = new TrailStyle(definition);
                if (trailMaterial == null)
                    (trailMaterial, trailTexture) = await C3TrailSource.CreateMaterialAsync(gameRoot, sections,
                        definition, budget, cancellationToken);
                // A trail effect that also has a sprite (firearrowtrail's
                // flame) loops it on its projectile.
                if (flameTrail == 0 && DrawsSprite(effectData, trailNames[index]))
                {
                    flameTrail = (byte)(index + 1);
                    effectNames.Add(trailNames[index]);
                }
            }

            List<string> loadedEffects = new(effectNames);
            effectCatalog = await C3EffectCatalog.LoadAsync(process.Settings.Current, gameRoot, budget, cancellationToken, loadedEffects.ToArray());
            effectRenderer = new C3EffectRenderer(effectCatalog);
            flameEffect = flameTrail != 0 && effectCatalog.TryGetEffect(trailNames[flameTrail - 1], out int flame) ? flame : -1;
            trailMesh = C3GeneratedObject.Mark(new Mesh { name = "C3 projectile trails", indexFormat = IndexFormat.UInt32 });
            trailMesh.MarkDynamic();

            modelBases = new NativeArray<float4x4>(Math.Max(1, modelNames.Count), Allocator.Persistent);
            foreach (string model in modelNames)
            {
                await LoadModelAsync(model, gameRoot, visualResolver, season, graphics, budget, cancellationToken);
            }
        }

        private static bool DrawsSprite(C3Assets.C3AssetData data, string effect)
        {
            foreach (C3EffectGroupRow group in data.Effects)
            {
                if (!group.EffectName.Equals(effect, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (C3EffectChildRow child in group.LibEffects)
                    foreach (C3EffectSourceRow source in data.EffectSources)
                        if (source.LibSourceName.Equals(child.SourceName, StringComparison.OrdinalIgnoreCase) && !source.IsTrail)
                            return true;
            }
            return false;
        }

        public void SetPresentationActive(bool value) => active = value;

        private void FollowEnhancements()
        {
            bool lit = process!.Settings.Current.Enhancement(C3Enhancements.ShotLight);
            if (lit != (shotLights != null))
            {
                shotLights?.Clear();
                shotLights = lit ? new C3ShotLights() : null;
            }
            C3TreeShakes? before = treeShakes;
            treeShakes = C3TreeShakes.Follow(treeShakes, process.Settings.Current);
            // Measured afresh for new shakes, whose tallest tree is unknown.
            if (treeShakes != null && before == null) swayingTreeCount = -1;
        }

        // Cannonballs are the projectiles that leave a crater; the original
        // gives one to its cannon, howitzer and mortar balls only.
        private static byte ShakesTrees(C3ProjectilePresentationDefinition presentation) =>
            presentation.ExplosionDecals.Count != 0 ? (byte)1 : (byte)0;

        internal void PrepareCapture(Vector3 origin)
        {
            if (effectRenderer == null) throw new InvalidOperationException("Combat presentation is not ready.");
            effectRenderer.Clear();
            effectRenderer.Add(new C3SmokePoint(Vector3.zero, Vector3.forward).SourceLocalToWorld(origin), .1f, 1);
            effectRenderer.Render();
            effectRenderer.Clear();
        }

        public void DestroyPresentation()
        {
            active = false;
            Smoke = (1f, 1f);
            if (process != null) process.Settings.Changed -= FollowEnhancements;
            shotLights?.Clear();
            shotLights = null;
            treeShakes?.Clear();
            treeShakes = null;
            if (World.IsCreated)
            {
                EntityManager.CompleteAllTrackedJobs();
                EntityManager.DestroyEntity(visuals);
                EntityManager.RemoveComponent<C3ProjectileVisualBound>(boundReplicas);
                foreach (ModelPresentation model in models)
                {
                    if (EntityManager.Exists(model.Prototype)) EntityManager.DestroyEntity(model.Prototype);
                }
            }

            foreach (ModelPresentation model in models) model.Resources.Dispose();
            models.Clear();
            modelIndices.Clear();
            flameTrail = 0;
            flameEffect = -1;
            simulatedSplash = "";
            weapons.Clear();
            weaponIndices.Clear();
            nodeIndices = null;
            effects.Clear();
            scorch?.Dispose();
            scorch = null;
            orphans.Clear();
            effectRenderer?.Dispose();
            effectCatalog?.Dispose();
            effectRenderer = null;
            effectCatalog = null;
            C3GeneratedObject.Destroy(trailMesh);
            C3GeneratedObject.Destroy(trailMaterial);
            C3GeneratedObject.Destroy(trailTexture);
            trailMesh = null;
            trailMaterial = null;
            trailTexture = null;
            if (modelBases.IsCreated) modelBases.Dispose();
            if (trailStyles.IsCreated) trailStyles.Dispose();
        }

        protected override void OnCreate()
        {
            newReplicas = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3ReplicaProjectile, C3ProjectileState, LocalTransform>()
                .WithNone<C3ProjectileVisualBound>()
                .Build(this);
            boundReplicas = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3ProjectileVisualBound>()
                .Build(this);
            visuals = new EntityQueryBuilder(Allocator.Temp)
                .WithAllRW<C3ProjectileVisual, LocalToWorld>()
                .WithAllRW<C3ProjectileTrailPoint>()
                .Build(this);
            trails = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3ProjectileVisual, C3ProjectileTrailPoint>()
                .Build(this);
            terrains = GetEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
            swayingTrees = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3SwayingTree, LocalToWorld>()
                .Build(this);
            treePasses = new NativeQueue<TreePass>(Allocator.Persistent);
        }

        protected override void OnDestroy()
        {
            DestroyPresentation();
            treePasses.Dispose();
        }

        // Where the camera looks on the ground, for the shakes to favour;
        // none while it looks at the sky.
        private float2? ViewFocus()
        {
            if (camera == null || terrains.IsEmpty) return null;
            Vector3 forward = camera.transform.forward;
            if (forward.y > -0.05f) return null;
            Vector3 origin = camera.transform.position;
            float ground = C3CombatMath.TerrainHeight(ref terrains.GetSingleton<C3CombatTerrain>().Blob.Value,
                new float2(origin.x, origin.z));
            Vector3 point = origin + forward * ((origin.y - ground) / -forward.y);
            return new float2(point.x, point.z);
        }

        // The map's tallest tree top for the shakes: measured again when
        // trees come or go, and every few seconds as the map editor scales
        // them. A tree's top stands the shader's reference height up its
        // trunk axis (C3_TREE_HEIGHT).
        private void MeasureTreeTops(float now)
        {
            int count = swayingTrees.CalculateEntityCount();
            if (count == swayingTreeCount && now - treeTopsMeasured < 5f) return;
            swayingTreeCount = count;
            treeTopsMeasured = now;
            using NativeReference<float> tallest = new(0f, Allocator.TempJob);
            // Another system's jobs may still be placing the trees.
            swayingTrees.CompleteDependency();
            new TallestTreeJob { Tallest = tallest }.Run(swayingTrees);
            treeShakes!.TreeTops = C3TreeShakes.TreeHeight * tallest.Value;
        }

        // The longest trunk axis among the trees: their tallest scale.
        [BurstCompile]
        [WithAll(typeof(C3SwayingTree))]
        private partial struct TallestTreeJob : IJobEntity
        {
            public NativeReference<float> Tallest;

            private void Execute(in LocalToWorld tree) =>
                Tallest.Value = math.max(Tallest.Value, math.length(tree.Value.c2.xyz));
        }

        protected override void OnUpdate()
        {
            if (SystemAPI.TryGetSingleton(out C3ClientEventTrackState track) && track.Restarts != eventRestarts)
                ResetTimeline();

            if (!active || effectCatalog == null || effectRenderer == null || receiver == null || !receiver.IsReady)
            {
                return;
            }

            // The presented simulation time: effects keep the match's pace,
            // stop while paused and wait while the server falls behind.
            // The first synchronised frame, a re-sync or a long hold steps a
            // few frames at most, never the whole presented time.
            bool synced = SystemAPI.TryGetSingleton(out C3ReplicaClock clock) && clock.IsSynchronized != 0;
            float now = synced ? (float)clock.PresentedSeconds : lastNow;
            float deltaTime = synced && clockStarted ? math.clamp(now - lastNow, 0f, MaximumStepSeconds) : 0f;
            lastNow = now;
            clockStarted |= synced;
            camera = Camera.main;
            effectRenderer.Clear();
            using (BindMarker.Auto()) BindNewProjectiles();
            using (VisualsMarker.Auto()) UpdateVisuals(now, deltaTime);
            using (EventsMarker.Auto())
            {
                PresentEvents(now, clock.TicksPerSecond);
                PairImpacts(now);
                DestroyExpired();
            }

            scorch?.Render(now);
            shotLights?.Render(now);
            if (treeShakes != null)
            {
                MeasureTreeTops(now);
                treeShakes.Focus = ViewFocus();
                treeShakes.Render(now);
            }
            using (TrailsMarker.Auto()) RenderTrails();
            using (EffectsMarker.Auto()) RenderEffects(now);
        }

        internal void ResetTimeline()
        {
            // Keep the loaded assets; only the retired timeline's instances go.
            EntityManager.CompleteAllTrackedJobs();
            EntityManager.DestroyEntity(visuals);
            EntityManager.RemoveComponent<C3ProjectileVisualBound>(boundReplicas);
            effects.Clear();
            expired.Clear();
            orphans.Clear();
            impacts.Clear();
            scorch?.Clear();
            shotLights?.Clear();
            treeShakes?.Clear();
            effectRenderer?.Clear();
            trailMesh?.Clear();
            clockStarted = false;
            lastNow = 0;
            lastEventSequence = 0;
            if (SystemAPI.TryGetSingleton(out C3ClientEventTrackState track)) eventRestarts = track.Restarts;
        }

        private void BindNewProjectiles()
        {
            if (newReplicas.IsEmpty)
            {
                return;
            }

            // Spawn-time work only: each replica projectile is resolved once.
            using NativeArray<Entity> replicas = newReplicas.ToEntityArray(Allocator.Temp);
            foreach (Entity replica in replicas)
            {
                C3ProjectileState state = EntityManager.GetComponentData<C3ProjectileState>(replica);
                int weapon = ResolveWeapon(state.OwnerDefinition, state.WeaponSlot);
                short node = weapon < 0 ? (short)-1 :
                    weapons[weapon].Nodes.GetValueOrDefault(state.Node, (short)-1);
                if (node < 0)
                {
                    continue;
                }

                C3ProjectilePresentationDefinition presentation =
                    weapons[weapon].Weapon.ProjectileGraph[node].Presentation;
                if (!presentation.IsVisible || !modelIndices.TryGetValue(presentation.Model, out int model))
                {
                    continue;
                }

                LocalTransform transform = EntityManager.GetComponentData<LocalTransform>(replica);
                bool debris = weapons[weapon].Weapon.ProjectileGraph[node].Propagation == C3ProjectilePropagation.Debris;
                Entity visual = EntityManager.Instantiate(models[model].Prototype);
                EntityManager.SetComponentData(visual, new C3ProjectileVisual
                {
                    Replica = replica,
                    SourceEntityId = state.SourceEntityId,
                    Weapon = weapon,
                    Node = node,
                    Debris = debris ? (byte)1 : (byte)0,
                    ShakesTrees = ShakesTrees(presentation),
                    WeaponSlot = state.WeaponSlot,
                    RotateToTangent = presentation.RotateToTangent ? (byte)1 : (byte)0,
                    Trail = (byte)(trailNames.IndexOf(presentation.TrailEffect) + 1),
                    Model = model,
                    Position = transform.Position,
                    Velocity = state.Velocity,
                    Gravity = state.Gravity,
                    Rotation = transform.Rotation
                });
            }

            EntityManager.AddComponent<C3ProjectileVisualBound>(newReplicas);
        }

        private void UpdateVisuals(float now, float deltaTime)
        {
            orphans.Clear();
            expired.Clear();
            if (visuals.IsEmpty)
            {
                return;
            }

            float orphanSeconds = 0.25f;
            if (SystemAPI.TryGetSingleton(out C3ReplicaClock clock) && clock.TicksPerSecond > 0)
            {
                // The despawn arrives ahead of the view timeline; the Impact
                // event is presented this many ticks later.
                orphanSeconds = (clock.PresentationDelayTicks + 4f) / clock.TicksPerSecond;
            }

            using NativeQueue<Entity> expiredQueue = new(Allocator.TempJob);
            using NativeQueue<Orphan> orphanQueue = new(Allocator.TempJob);
            using NativeQueue<float3> flameQueue = new(Allocator.TempJob);
            using NativeQueue<DebrisLanding> debrisLandings = new(Allocator.TempJob);
            treePasses.Clear();
            new UpdateProjectileVisualsJob
            {
                Transforms = GetComponentLookup<LocalTransform>(true),
                States = GetComponentLookup<C3ProjectileState>(true),
                ModelBases = modelBases,
                TrailStyles = trailStyles,
                Now = now,
                DeltaTime = deltaTime,
                OrphanSeconds = orphanSeconds,
                FlameTrail = flameTrail,
                Expired = expiredQueue.AsParallelWriter(),
                Orphans = orphanQueue.AsParallelWriter(),
                Terrain = terrains.GetSingleton<C3CombatTerrain>().Blob,
                Walkways = Walkways(),
                DebrisLandings = debrisLandings.AsParallelWriter(),
                Flames = flameQueue.AsParallelWriter(),
                ShakeTrees = treeShakes != null,
                TreePasses = treePasses.AsParallelWriter()
            }.ScheduleParallel(visuals, Dependency).Complete();

            while (treePasses.TryDequeue(out TreePass pass))
                treeShakes!.Pass(pass.Ball, pass.Position, pass.Height, now);

            while (debrisLandings.TryDequeue(out DebrisLanding landing))
            {
                if (landing.Medium == C3ExplosionMedium.Water)
                    WaterImpacted?.Invoke(landing.Position, 0.45f, now, landing.Seed);
                ExplodeNode(landing.Weapon, landing.Node, landing.Medium, landing.Position,
                    math.forward(), landing.SourceEntityId, now, 0, true, landing.Seed);
            }
            while (expiredQueue.TryDequeue(out Entity entity)) expired.Add(entity);
            while (orphanQueue.TryDequeue(out Orphan orphan)) orphans.Add(orphan);
            while (flameQueue.TryDequeue(out float3 flame))
            {
                effectRenderer!.Add(flameEffect, EffectBasis(flame, math.forward()), now,
                    math.hash(flame));
            }
        }

        private void PresentEvents(float now, ushort ticksPerSecond)
        {
            impacts.Clear();
            if (!SystemAPI.HasSingleton<C3ClientEventTrackState>())
            {
                return;
            }

            Entity track = SystemAPI.GetSingletonEntity<C3ClientEventTrackState>();
            DynamicBuffer<C3VisualEvent> events = EntityManager.GetBuffer<C3VisualEvent>(track);
            bool recorded = events.Length != 0 && World.GetExistingSystemManaged<C3ClientReplicaClockSystem>()?.RecordedTick != null;
            for (int index = 0; index < events.Length; index++)
            {
                C3ReplicatedEvent value = events[index].Value;
                if (value.Sequence <= lastEventSequence)
                {
                    continue;
                }

                lastEventSequence = value.Sequence;
                if (value.Kind == C3ReplicatedEventKind.Shot)
                {
                    // A replay can deliver several ticks in one batch. Light
                    // and smoke start at the shot, not when the batch arrived.
                    PresentShot(value, recorded && ticksPerSecond != 0 ? (float)(value.Tick / (double)ticksPerSecond) : now);
                }
                else if (value.Kind == C3ReplicatedEventKind.Impact)
                {
                    impacts.Add(value);
                }
            }
        }

        // Every node spawned at release (the root and its sync closure) plays
        // its original sound; play-once nodes spawn their fx or the owner's fx_shot.
        private void PresentShot(C3ReplicatedEvent value, float now)
        {
            int weapon = ResolveWeapon(value.SourceEntityId, value.WeaponSlot);
            if (weapon < 0)
            {
                return;
            }

            WeaponPresentation presentation = weapons[weapon];
            if (!value.TryShotHeading(out float3 forward)) forward = Facing(value.SourceEntityId);
            float3 position = value.Position;

            int spawned = 0;
            foreach ((int effect, float offscreenSkipChance) in presentation.ShotEffects)
            {
                if (SkipOffscreen(position, offscreenSkipChance))
                {
                    continue;
                }

                effects.Add(new EffectInstance(effect, EffectBasis(position, forward), now,
                    (uint)value.Sequence));
                spawned++;
            }

            if (presentation.Light is { } light) shotLights?.Add(position, forward, light, now);
            ShotPresented?.Invoke(value.SourceEntityId, spawned, position);

            foreach (string sound in presentation.ShotSounds)
            {
                SoundCued?.Invoke(new C3CombatSoundCue(sound, value.Position, value.SourceEntityId));
            }
        }

        // A server Impact event is emitted for every exploding node. Only the
        // landing of a drawn flying node pairs with a visual; muzzle-time
        // play-once impacts and invisible pellets pair with nothing.
        private void PairImpacts(float now)
        {
            foreach (C3ReplicatedEvent impact in impacts)
            {
                if ((impact.Data & 0x200u) != 0)
                {
                    if (effectCatalog!.TryGetEffect(simulatedSplash, out int splash))
                        effects.Add(new EffectInstance(splash, EffectBasis(impact.Position, math.forward()), now, impact.Seed));
                    WaterImpacted?.Invoke(impact.Position, 0.45f, now, impact.Seed);
                    continue;
                }
                int best = -1;
                float bestDistance = ImpactPairingDistance;
                for (int index = 0; index < orphans.Count; index++)
                {
                    Orphan orphan = orphans[index];
                    float distance = math.distance(orphan.Position, impact.Position);
                    // A shooter the connection does not hold arrives cleared.
                    if ((impact.SourceEntityId == 0 || orphan.SourceEntityId == impact.SourceEntityId) &&
                        orphan.WeaponSlot == impact.WeaponSlot && distance < bestDistance)
                    {
                        best = index;
                        bestDistance = distance;
                    }
                }

                if (best < 0)
                {
                    continue;
                }

                Orphan landed = orphans[best];
                orphans.RemoveAt(best);
                expired.Add(landed.Entity);
                if (ShakesTrees(weapons[landed.Weapon].Weapon.ProjectileGraph[landed.Node].Presentation) != 0)
                    treeShakes?.Land(impact.Position, now);
                uint seed = math.hash(new uint2((uint)impact.Sequence, (uint)(impact.Sequence >> 32)));
                randomState = seed == 0 ? 1 : seed;
                C3ExplosionMedium medium = (C3ExplosionMedium)(impact.Data & 0xffu);
                if (medium == C3ExplosionMedium.Water) WaterImpacted?.Invoke(impact.Position, 1f, now, impact.Seed);
                ulong emitter = impact.TargetEntityId != 0 ? impact.TargetEntityId : impact.SourceEntityId;
                ExplodeNode(landed.Weapon, landed.Node, medium, impact.Position,
                    Facing(impact.SourceEntityId), emitter, now, 0, (impact.Data & 0x100u) != 0, impact.Seed, impact.TargetEntityId != 0);
            }
        }

        // Custom explosions for the medium, children, and sync nodes spawn at
        // the landing point.
        private void ExplodeNode(int weapon, int nodeIndex, C3ExplosionMedium medium, float3 position,
            float3 facing, ulong emitter, float now, int depth, bool terrainContact = false, uint seed = 1, bool liveTarget = false)
        {
            if (depth > MaximumGraphDepth)
            {
                return;
            }

            IReadOnlyList<C3ProjectileNodeDefinition> graph = weapons[weapon].Weapon.ProjectileGraph;
            C3ProjectileNodeDefinition node = graph[nodeIndex];
            var selection = new Unity.Mathematics.Random(seed == 0 ? 1u : seed);
            IReadOnlyList<string> decals = node.Presentation.ExplosionDecals;
            if (decals.Count != 0 && (medium == C3ExplosionMedium.Grass || terrainContact))
            {
                float angle = NextFloat() * 360f;
                scorch!.Add(decals[NextInt(0, decals.Count)], position, angle, now);
            }
            Spawn(node.CustomExplosions[(int)medium]);
            Spawn(node.Children);
            foreach (int sync in node.SyncNodes)
            {
                SpawnNode(sync, selection.NextUInt(1, uint.MaxValue));
            }

            void Spawn(C3ProjectileChildrenDefinition children)
            {
                if (children.Nodes.Count == 0)
                {
                    return;
                }

                int count = selection.NextInt(children.Minimum, children.Maximum + 1);
                for (int pick = 0; pick < count; pick++)
                {
                    int childIndex = children.Nodes[selection.NextInt(children.Nodes.Count)];
                    SpawnNode(childIndex, selection.NextUInt(1, uint.MaxValue));
                }
            }

            void SpawnNode(int childIndex, uint childSeed)
            {
                C3ProjectileNodeDefinition child = graph[childIndex];
                C3ProjectilePresentationDefinition presentation = child.Presentation;
                if (presentation.Sound.Length > 0)
                {
                    SoundCued?.Invoke(new C3CombatSoundCue(presentation.Sound, position, emitter));
                }

                if (child.LifetimeSeconds == 0)
                {
                    string effect = presentation.UseOwnerEffect
                        ? weapons[weapon].Weapon.ShotEffect
                        : presentation.Effect;
                    if (effect.Length != 0 && effectCatalog!.TryGetEffect(effect, out int effectIndex) &&
                        !SkipOffscreen(position, presentation.OffscreenSkipChance))
                    {
                        effects.Add(new EffectInstance(effectIndex,
                            EffectBasis(position, math.forward()), now, NextUInt()));
                    }

                    ExplodeNode(weapon, childIndex, medium, position, facing, emitter, now, depth + 1, terrainContact,
                        liveTarget && child.Propagation == C3ProjectilePropagation.Immediate
                            ? childSeed : new Unity.Mathematics.Random(childSeed).state, liveTarget);
                }
                else if (child.Propagation == C3ProjectilePropagation.Debris && presentation.IsVisible &&
                    modelIndices.TryGetValue(presentation.Model, out int model))
                {
                    float3 origin = position;
                    var terrain = terrains.GetSingleton<C3CombatTerrain>();
                    origin.y = math.max(origin.y, C3CombatMath.SurfaceHeight(ref terrain.Blob.Value, Walkways(), origin.xz) + 0.0025f);
                    Entity visual = EntityManager.Instantiate(models[model].Prototype);
                    float3 velocity = C3DeathExplosions.DebrisVelocity(childSeed, child.Speed);
                    EntityManager.SetComponentData(visual, new C3ProjectileVisual
                    {
                        Weapon = weapon, Node = (short)childIndex, Debris = 1, Model = model,
                        Position = origin, Velocity = velocity, Gravity = child.Gravity,
                        SourceEntityId = emitter, Seed = new Unity.Mathematics.Random(childSeed).state,
                        Rotation = C3ProjectileFlight.Rotation(velocity),
                        Trail = (byte)(trailNames.IndexOf(presentation.TrailEffect) + 1)
                    });
                }
                else if (child.Propagation == C3ProjectilePropagation.Stand && presentation.IsVisible &&
                    modelIndices.TryGetValue(presentation.Model, out int stuck))
                {
                    SpawnStuckArrow(weapon, childIndex, stuck, position, facing, child.LifetimeSeconds);
                }

                // Other flying children arrive as their own replicas.
            }
        }

        // STRELDEZ: the original's arrow left standing in the ground with the
        // shooter's orientation, pitched -(30..60) degrees and raised
        // 0..0.125.
        private void SpawnStuckArrow(int weapon, int node, int model, float3 position, float3 facing, float lifetime)
        {
            if (terrains.CalculateEntityCount() != 1)
            {
                return;
            }

            C3CombatTerrain terrain = terrains.GetSingleton<C3CombatTerrain>();
            position.y = C3CombatMath.SurfaceHeight(ref terrain.Blob.Value, Walkways(), position.xz) +
                NextFloat() * 0.125f;
            float pitch = math.radians(30f + NextFloat() * 30f);
            Entity visual = EntityManager.Instantiate(models[model].Prototype);
            EntityManager.SetComponentData(visual, new C3ProjectileVisual
            {
                Weapon = weapon,
                Node = (short)node,
                Stuck = 1,
                Model = model,
                Position = position,
                Rotation = math.mul(quaternion.LookRotationSafe(facing, math.up()), quaternion.RotateX(pitch)),
                Seconds = lifetime
            });
        }

        private BlobAssetReference<C3NavigationMapBlob> Walkways() =>
            SystemAPI.TryGetSingleton(out C3NavigationMap map) ? map.Blob : default;

        private void DestroyExpired()
        {
            if (expired.Count == 0)
            {
                return;
            }

            using NativeArray<Entity> entities = new(expired.ToArray(), Allocator.Temp);
            EntityManager.DestroyEntity(entities);
            expired.Clear();
        }

        private void RenderTrails()
        {
            if (trailMesh == null || trailMaterial == null || trails.IsEmpty)
            {
                return;
            }

            using NativeList<TrailVertex> vertices = new(1024, Allocator.TempJob);
            using NativeList<uint> indices = new(1536, Allocator.TempJob);
            using NativeReference<MinMaxAABB> bounds = new(new MinMaxAABB
            {
                Min = new float3(float.MaxValue),
                Max = new float3(float.MinValue)
            }, Allocator.TempJob);
            new BuildTrailMeshJob
            {
                TrailStyles = trailStyles,
                Vertices = vertices,
                Indices = indices,
                Bounds = bounds
            }.Schedule(trails, Dependency).Complete();
            if (indices.Length == 0)
            {
                return;
            }

            trailMesh.SetVertexBufferParams(vertices.Length, TrailVertexLayout);
            trailMesh.SetVertexBufferData(vertices.AsArray(), 0, 0, vertices.Length, 0, MeshUpdates);
            trailMesh.SetIndexBufferParams(indices.Length, IndexFormat.UInt32);
            trailMesh.SetIndexBufferData(indices.AsArray(), 0, 0, indices.Length, MeshUpdates);
            trailMesh.subMeshCount = 1;
            Bounds worldBounds = new();
            worldBounds.SetMinMax(bounds.Value.Min, bounds.Value.Max);
            worldBounds.Expand(0.5f);
            trailMesh.SetSubMesh(0, new SubMeshDescriptor(0, indices.Length) { bounds = worldBounds }, MeshUpdates);
            trailMesh.bounds = worldBounds;
            Graphics.RenderMesh(new RenderParams(trailMaterial)
            {
                worldBounds = worldBounds,
                shadowCastingMode = ShadowCastingMode.Off,
                receiveShadows = false,
                lightProbeUsage = LightProbeUsage.Off
            }, trailMesh, 0, Matrix4x4.identity);
        }

        private void RenderEffects(float now)
        {
            for (int index = effects.Count - 1; index >= 0; index--)
            {
                EffectInstance effect = effects[index];
                float age = now - effect.StartTime;
                float duration = effectCatalog!.Duration(effect.Effect);
                if (effectCatalog.IsSmoke(effect.Effect)) duration *= Smoke.Lifetime;
                if (age >= duration)
                {
                    effects[index] = effects[^1];
                    effects.RemoveAt(effects.Count - 1);
                    continue;
                }

                effectRenderer!.Add(effect.Effect, effect.SourceLocalToWorld, age, effect.Seed, Smoke.Lifetime, Smoke.Scale);
            }

            effectRenderer!.Render();
        }

        private int ResolveWeapon(ulong sourceEntityId, byte slot)
        {
            if (sourceEntityId == 0 || !receiver!.TryGetReplicaEntity(sourceEntityId, out Entity source) ||
                !EntityManager.HasComponent<C3NationUnitIndex>(source))
            {
                return -1;
            }

            return ResolveWeapon(EntityManager.GetComponentData<C3NationUnitIndex>(source), slot);
        }

        private int ResolveWeapon(C3NationUnitIndex owner, byte slot)
        {
            if (!owner.IsResolved || owner.BlobArrayIndex > catalogs!.NationUnits.Count) return -1;
            int offset = owner.BlobArrayIndex - 1;
            int key = offset << 8 | slot;
            if (weaponIndices.TryGetValue(key, out int existing))
            {
                return existing;
            }

            int result = -1;
            foreach (C3WeaponMountDefinition weapon in catalogs!.NationUnits.DefinitionAt(offset).Definition.Combat.Weapons)
            {
                if (weapon.SourceSlot == slot && weapon.ProjectileGraph.Count != 0)
                {
                    result = weapons.Count;
                    weapons.Add(CreateWeapon(weapon));
                    break;
                }
            }

            weaponIndices.Add(key, result);
            return result;
        }

        private WeaponPresentation CreateWeapon(C3WeaponMountDefinition weapon)
        {
            WeaponPresentation result = new(weapon);
            nodeIndices ??= C3ProjectileGraphBlobBuilder.NodeIndices(catalogs!.NationUnits);
            for (int index = 0; index < weapon.ProjectileGraph.Count; index++)
            {
                result.Nodes.Add(nodeIndices[weapon.ProjectileGraph[index].Sid], (short)index);
            }

            HashSet<int> visited = new();
            bool muzzle = false;
            AddReleaseNode(0);
            // Powder lights the ground only where the release plays a muzzle
            // effect: a grenade is thrown, so its slot shares the mortar's kind
            // but plays none.
            if (muzzle)
            {
                result.Light = weapon.Kind switch
                {
                    C3WeaponKind.Bullet => C3ShotLightKind.Musket,
                    C3WeaponKind.Canister or C3WeaponKind.Cannonball or C3WeaponKind.MortarShell => C3ShotLightKind.Cannon,
                    _ => null
                };
            }
            return result;

            void AddReleaseNode(int index)
            {
                if (!visited.Add(index))
                {
                    return;
                }

                C3ProjectileNodeDefinition node = weapon.ProjectileGraph[index];
                if (node.Presentation.Sound.Length > 0) result.ShotSounds.Add(node.Presentation.Sound);
                if (node.LifetimeSeconds != 0)
                {
                    return;
                }

                string effect = node.Presentation.UseOwnerEffect ? weapon.ShotEffect : node.Presentation.Effect;
                muzzle |= effect.Length != 0;
                if (effect.Length != 0 && effectCatalog!.TryGetEffect(effect, out int effectIndex))
                {
                    result.ShotEffects.Add((effectIndex, node.Presentation.OffscreenSkipChance));
                }

                foreach (int sync in node.SyncNodes) AddReleaseNode(sync);
            }
        }

        private async ValueTask LoadModelAsync(string name, string gameRoot, C3ObjectVisualResolver visualResolver,
            C3ObjectSeason season, EntitiesGraphicsSystem graphics, C3FrameBudget? budget, CancellationToken cancellationToken)
        {
            C3ResolvedObject definition = budget == null ? visualResolver.Resolve(C3MapObjectKind.Miscellaneous, name, season) :
                await visualResolver.ResolveAsync(C3MapObjectKind.Miscellaneous, name, season, null, null, cancellationToken,
                    budget.Progress);
            if (definition.Parts.Count != 1)
            {
                throw new InvalidOperationException(
                    $"Native projectile {name} has {definition.Parts.Count} render parts.");
            }

            C3ObjectRenderResources resources = models.Count != 0
                ? new C3ObjectRenderResources(models[0].Resources.Source)
                : budget == null
                ? new(process!, gameRoot, C3MapObjectBuilder.ResolveShader(null), new[] { Color.white })
                : await C3ObjectRenderResources.CreateAsync(process!, gameRoot, C3MapObjectBuilder.ResolveShader(null),
                    new[] { Color.white }, budget, cancellationToken);
            C3RenderResourceGroup group;
            C3ObjectRenderAsset asset;
            try
            {
                asset = budget == null ? resources.Resolve(definition.Parts[0], playerIndex: 0) :
                    await resources.ResolveAsync(definition.Parts[0], 0, budget, cancellationToken);
                resources.MarkGenerated();
                group = budget == null ? new C3RenderResourceGroup(resources, graphics) :
                    await C3RenderResourceGroup.CreateAsync(resources, graphics, budget, cancellationToken);
            }
            catch
            {
                resources.Destroy();
                throw;
            }

            Entity prototype = EntityManager.CreateEntity();
            RenderMeshUtility.AddComponents(prototype, EntityManager,
                new RenderMeshDescription(ShadowCastingMode.On, receiveShadows: false),
                group.MaterialMeshInfo(asset.MaterialIndex, asset.MeshIndex));
            if (!EntityManager.HasComponent<LocalToWorld>(prototype))
            {
                EntityManager.AddComponent<LocalToWorld>(prototype);
            }

            EntityManager.AddComponent<C3ProjectileVisual>(prototype);
            EntityManager.AddBuffer<C3ProjectileTrailPoint>(prototype);
            EntityManager.AddComponent<Prefab>(prototype);
            EntityManager.SetName(prototype, "C3 Projectile " + name);
            // The arrow tip is at the original's -Y; point it along Unity +Z, the
            // flight direction before the flight rotation.
            Matrix4x4 basis = definition.Basis.ModelToWorld(Vector3.zero, new Vector2(0f, 1f));
            modelBases[models.Count] = basis;
            modelIndices.Add(name, models.Count);
            models.Add(new ModelPresentation(prototype, group));
        }

        // The original spawns a clipped effect when (volumeclippedfreq <= 0)
        // or (volumeclippedfreq < random) or the object is in the frustum.
        private bool SkipOffscreen(float3 position, float chance)
        {
            if (chance <= 0f || NextFloat() >= chance || camera == null)
            {
                return false;
            }

            Vector3 viewport = camera.WorldToViewportPoint(position);
            return viewport.z <= 0f || viewport.x < 0f || viewport.x > 1f || viewport.y < 0f || viewport.y > 1f;
        }

        // The facing of the drawn model: the sampled pose turned by the
        // render binding's visual rotation.
        private float3 Facing(ulong entityId)
        {
            if (!receiver!.TryGetReplicaEntity(entityId, out Entity entity) ||
                !EntityManager.HasComponent<LocalTransform>(entity))
            {
                return math.forward();
            }

            LocalTransform pose = EntityManager.GetComponentData<LocalTransform>(entity);
            if (EntityManager.HasComponent<C3EntitiesGraphicsBinding>(entity))
                pose = EntityManager.GetComponentData<C3EntitiesGraphicsBinding>(entity).GroundedTransform(pose);
            float3 forward = math.rotate(pose.Rotation, math.forward());
            return math.normalizesafe(new float3(forward.x, 0f, forward.z), math.forward());
        }

        // Unit-mounted original effects use Up = -facing and Direction = world up.
        private static Matrix4x4 EffectBasis(float3 position, float3 forward)
        {
            float3 facing = math.normalizesafe(new float3(forward.x, 0f, forward.z), math.forward());
            return new C3SmokePoint(Vector3.zero, -(Vector3)facing).SourceLocalToWorld(position);
        }

        private uint NextUInt()
        {
            randomState ^= randomState << 13;
            randomState ^= randomState >> 17;
            randomState ^= randomState << 5;
            return randomState;
        }

        private float NextFloat() => (NextUInt() >> 8) * (1f / (1 << 24));

        private int NextInt(int minimum, int maximumExclusive) =>
            maximumExclusive <= minimum ? minimum : minimum + (int)(NextUInt() % (uint)(maximumExclusive - minimum));

        private static readonly VertexAttributeDescriptor[] TrailVertexLayout =
        {
            new(VertexAttribute.Position, VertexAttributeFormat.Float32, 3),
            new(VertexAttribute.Normal, VertexAttributeFormat.Float32, 3),
            new(VertexAttribute.Color, VertexAttributeFormat.Float32, 4),
            new(VertexAttribute.TexCoord0, VertexAttributeFormat.Float32, 2),
            new(VertexAttribute.TexCoord1, VertexAttributeFormat.Float32, 2)
        };

        private const MeshUpdateFlags MeshUpdates = MeshUpdateFlags.DontValidateIndices |
            MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontNotifyMeshUsers;

        [BurstCompile]
        private partial struct UpdateProjectileVisualsJob : IJobEntity
        {
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            [ReadOnly] public ComponentLookup<C3ProjectileState> States;
            [ReadOnly] public NativeArray<float4x4> ModelBases;
            [ReadOnly] public NativeArray<TrailStyle> TrailStyles;
            public float Now;
            public float DeltaTime;
            public float OrphanSeconds;
            public byte FlameTrail;
            public NativeQueue<Entity>.ParallelWriter Expired;
            public NativeQueue<Orphan>.ParallelWriter Orphans;
            public NativeQueue<float3>.ParallelWriter Flames;
            public BlobAssetReference<C3CombatTerrainBlob> Terrain;
            public BlobAssetReference<C3NavigationMapBlob> Walkways;
            public NativeQueue<DebrisLanding>.ParallelWriter DebrisLandings;
            public bool ShakeTrees;
            public NativeQueue<TreePass>.ParallelWriter TreePasses;

            private void Execute(Entity entity, ref C3ProjectileVisual visual, ref LocalToWorld localToWorld,
                ref DynamicBuffer<C3ProjectileTrailPoint> trail)
            {
                if (visual.Stuck != 0)
                {
                    visual.Seconds -= DeltaTime;
                    if (visual.Seconds <= 0f) Expired.Enqueue(entity);
                }
                else if (visual.Debris != 0 && visual.Replica == Entity.Null)
                {
                    visual.Seconds += DeltaTime;
                    while (visual.Seconds + 0.000001f >= C3ProjectileFlight.Quantum)
                    {
                        visual.Seconds = math.max(0, visual.Seconds - C3ProjectileFlight.Quantum);
                        float3 velocity = visual.Velocity;
                        float3 end = C3ProjectileFlight.Step(visual.Position, ref visual.Velocity, visual.Gravity);
                        float walkwayProgress = 0f;
                        bool onWalkway = Walkways.IsCreated && C3CombatMath.TryWalkwayImpact(ref Terrain.Value,
                            ref Walkways.Value, visual.Position, end, C3ProjectileFlight.CollisionRadius, out walkwayProgress);
                        float3 impact = default;
                        if (onWalkway) impact = math.lerp(visual.Position, end, walkwayProgress);
                        if (onWalkway || C3CombatMath.TryTerrainImpact(ref Terrain.Value, visual.Position, velocity,
                                visual.Gravity, C3ProjectileFlight.CollisionRadius, out _, out impact))
                        {
                            visual.Position = impact;
                            bool water = C3CombatMath.TouchesWater(ref Terrain.Value, impact, C3ProjectileFlight.CollisionRadius);
                            DebrisLandings.Enqueue(new DebrisLanding
                            {
                                Weapon = visual.Weapon, Node = visual.Node, Seed = visual.Seed,
                                SourceEntityId = visual.SourceEntityId, Position = impact,
                                Medium = water ? C3ExplosionMedium.Water : C3ExplosionMedium.Grass
                            });
                            Expired.Enqueue(entity);
                            break;
                        }
                        visual.Position = end;
                    }
                    visual.Rotation = math.mul(visual.Rotation, quaternion.RotateX(4f * DeltaTime));
                }
                else if (visual.Replica != Entity.Null && Transforms.HasComponent(visual.Replica))
                {
                    LocalTransform replica = Transforms[visual.Replica];
                    C3ProjectileState state = States[visual.Replica];
                    visual.Position = replica.Position;
                    visual.Velocity = state.Velocity;
                    visual.Gravity = state.Gravity;
                    if (visual.Debris != 0)
                        visual.Rotation = math.mul(visual.Rotation, quaternion.RotateX(4f * DeltaTime));
                    else if (visual.RotateToTangent != 0) visual.Rotation = replica.Rotation;
                }
                else
                {
                    // Finish the ballistic flight until the Impact event lands it.
                    visual.Replica = Entity.Null;
                    visual.Seconds += DeltaTime;
                    visual.Position += visual.Velocity * DeltaTime +
                        new float3(0f, -0.5f * visual.Gravity * DeltaTime * DeltaTime, 0f);
                    visual.Velocity.y -= visual.Gravity * DeltaTime;
                    if (visual.RotateToTangent != 0 && math.lengthsq(visual.Velocity) > 0.000001f)
                        visual.Rotation = quaternion.LookRotationSafe(math.normalize(visual.Velocity), math.up());
                    if (visual.Seconds > OrphanSeconds) Expired.Enqueue(entity);
                    else Orphans.Enqueue(new Orphan
                    {
                        Entity = entity,
                        SourceEntityId = visual.SourceEntityId,
                        WeaponSlot = visual.WeaponSlot,
                        Weapon = visual.Weapon,
                        Node = visual.Node,
                        Position = visual.Position
                    });
                }

                // Every point of a ball's flight: the shaders decide, tree by
                // tree, whether it passed low enough to shake it.
                if (ShakeTrees && visual.ShakesTrees != 0 && visual.Stuck == 0)
                {
                    float overGround = visual.Position.y - C3CombatMath.TerrainHeight(ref Terrain.Value, visual.Position.xz);
                    TreePasses.Enqueue(new TreePass
                    {
                        Ball = (ulong)(uint)entity.Index | (ulong)(uint)entity.Version << 32,
                        Position = visual.Position,
                        Height = math.max(0f, overGround)
                    });
                }

                localToWorld.Value = math.mul(float4x4.TRS(visual.Position, visual.Rotation, 1f),
                    ModelBases[visual.Model]);
                if (visual.Trail != 0)
                {
                    TrailStyle style = TrailStyles[visual.Trail - 1];
                    int expired = 0;
                    while (expired < trail.Length && Now - trail[expired].Time > style.TimeLimit) expired++;
                    if (expired != 0) trail.RemoveRange(0, expired);
                    if (trail.Length == 0 ||
                        math.distance(visual.Position, trail[trail.Length - 1].Position) >= style.MinDistance)
                    {
                        if (trail.Length == style.MaximumPoints) trail.RemoveAt(0);
                        trail.Add(new C3ProjectileTrailPoint { Position = visual.Position, Time = Now });
                    }

                    if (visual.Trail == FlameTrail) Flames.Enqueue(visual.Position);
                }
            }
        }

        // TOSWTrail camera-facing strip; alpha is rebuilt by history index.
        [BurstCompile]
        private partial struct BuildTrailMeshJob : IJobEntity
        {
            [ReadOnly] public NativeArray<TrailStyle> TrailStyles;
            public NativeList<TrailVertex> Vertices;
            public NativeList<uint> Indices;
            public NativeReference<MinMaxAABB> Bounds;

            private void Execute(in C3ProjectileVisual visual, in DynamicBuffer<C3ProjectileTrailPoint> points)
            {
                if (visual.Trail == 0 || points.Length < 3)
                {
                    return;
                }

                TrailStyle style = TrailStyles[visual.Trail - 1];
                MinMaxAABB bounds = Bounds.Value;
                uint first = (uint)Vertices.Length;
                for (int sample = 0; sample < points.Length; sample++)
                {
                    float3 point = points[sample].Position;
                    float3 tangent = math.normalizesafe(points[math.min(sample + 1, points.Length - 1)].Position -
                        points[math.max(sample - 1, 0)].Position);
                    float4 color = style.Color;
                    color.w = style.AlphaFade ? sample * style.Alpha / points.Length : style.Alpha;
                    if (sample == 0 || sample == points.Length - 1) color.w = 0f;
                    float u = (float)sample / (points.Length - 1) * style.UVScale;
                    bounds.Min = math.min(bounds.Min, point);
                    bounds.Max = math.max(bounds.Max, point);
                    for (int side = 0; side < 2; side++)
                    {
                        Vertices.Add(new TrailVertex
                        {
                            Position = point,
                            Tangent = tangent,
                            Color = color,
                            Uv = new float2(u, side),
                            Offset = new float2((side * 2 - 1) * style.Width, 0f)
                        });
                    }

                    if (sample == 0)
                    {
                        continue;
                    }

                    uint current = first + (uint)sample * 2;
                    Indices.Add(current - 2);
                    Indices.Add(current - 1);
                    Indices.Add(current);
                    Indices.Add(current);
                    Indices.Add(current - 1);
                    Indices.Add(current + 1);
                }

                Bounds.Value = bounds;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TrailVertex
        {
            public float3 Position;
            public float3 Tangent;
            public float4 Color;
            public float2 Uv;
            public float2 Offset;
        }

        private struct TrailStyle
        {
            public TrailStyle(C3TrailDefinition definition)
            {
                TimeLimit = definition.TimeLimit;
                MinDistance = definition.MinDistance;
                MaximumPoints = definition.VertLimit / 2;
                Alpha = definition.Alpha;
                AlphaFade = definition.AlphaFade;
                UVScale = definition.UVScale;
                Width = definition.MarkWidth;
                Color = definition.UseDiff ? (float4)definition.Diffuse : new float4(1f);
            }

            public float TimeLimit;
            public float MinDistance;
            public int MaximumPoints;
            public float Alpha;
            public bool AlphaFade;
            public float UVScale;
            public float Width;
            public float4 Color;
        }

        private struct MinMaxAABB
        {
            public float3 Min;
            public float3 Max;
        }

        // A cannonball's place this frame.
        private struct TreePass
        {
            public ulong Ball;
            public float3 Position;
            // Metres over the ground.
            public float Height;
        }

        private struct DebrisLanding
        {
            public int Weapon;
            public short Node;
            public uint Seed;
            public ulong SourceEntityId;
            public float3 Position;
            public C3ExplosionMedium Medium;
        }

        private struct Orphan
        {
            public Entity Entity;
            public ulong SourceEntityId;
            public byte WeaponSlot;
            public int Weapon;
            public short Node;
            public float3 Position;
        }

        private sealed class WeaponPresentation
        {
            public WeaponPresentation(C3WeaponMountDefinition weapon)
            {
                Weapon = weapon;
            }

            public C3WeaponMountDefinition Weapon { get; }
            // The flash its powder lights the ground with; none for blades, bows and grenades.
            public C3ShotLightKind? Light { get; set; }
            // Blob node index, as replicated, to this weapon's graph index.
            public Dictionary<int, short> Nodes { get; } = new();
            public List<(int Effect, float OffscreenSkipChance)> ShotEffects { get; } = new();
            public List<string> ShotSounds { get; } = new();
        }

        private readonly struct ModelPresentation
        {
            public ModelPresentation(Entity prototype, C3RenderResourceGroup resources)
            {
                Prototype = prototype;
                Resources = resources;
            }

            public Entity Prototype { get; }
            public C3RenderResourceGroup Resources { get; }
        }

        private readonly struct EffectInstance
        {
            public EffectInstance(int effect, Matrix4x4 sourceLocalToWorld, float startTime, uint seed)
            {
                Effect = effect;
                SourceLocalToWorld = sourceLocalToWorld;
                StartTime = startTime;
                Seed = seed;
            }

            public int Effect { get; }
            public Matrix4x4 SourceLocalToWorld { get; }
            public float StartTime { get; }
            public uint Seed { get; }
        }
    }
}
