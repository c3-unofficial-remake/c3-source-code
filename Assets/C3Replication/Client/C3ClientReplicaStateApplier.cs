// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3Navigation;
using C3Objects;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;
using C3World;

namespace C3Replication
{
    internal sealed partial class C3ClientReplicaStateApplier
    {
        private readonly World world;
        private readonly EntityManager entityManager;
        private readonly Dictionary<ulong, Entity> entitiesById;
        private readonly C3ClientGameplayReplicaStateApplier gameplay;
        // A replay seek's replicas from before it, by id, until the target's
        // records spawn them again or the target is applied without them.
        private readonly Dictionary<ulong, Entity> retired = new();
        // Replicas a seek kept, with what they showed before it, until the
        // target's state is applied (Settle).
        private readonly Dictionary<Entity, Shown> keptShown = new();
        private readonly EntityQuery sites;
        private readonly EntityQuery deposits;
        private readonly EntityQuery outOfInterest;
        // A deposit spawned or a seek moved the sites: claims are computed
        // anew (ClaimDeposits).
        private bool claimsDirty;
        private C3NationUnitCatalog? gameplayDefinitions;

        public C3ClientReplicaStateApplier(
            World world,
            EntityManager entityManager,
            Dictionary<ulong, Entity> entitiesById)
        {
            this.world = world;
            this.entityManager = entityManager;
            this.entitiesById = entitiesById;
            gameplay = new C3ClientGameplayReplicaStateApplier(
                entityManager);
            sites = entityManager.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityIdentity>(),
                ComponentType.ReadOnly<C3ConstructionSite>(), ComponentType.ReadOnly<C3LifeState>());
            deposits = entityManager.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityIdentity>(),
                ComponentType.ReadWrite<C3ResourceDeposit>());
            outOfInterest = entityManager.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityIdentity>(),
                ComponentType.ReadOnly<C3ReplicaOutOfInterest>());
        }

        // The presentation draws fog and lets a building that leaves interest
        // stay until the fog closes over it (C3ReplicaOutOfInterest).
        public bool KeepsBuildingsOutOfInterest { get; set; }

        [C3Runtime.C3ProcessShared("profiler markers, created once")]
        private static readonly ProfilerMarker[] ApplyMarkers = CreateApplyMarkers();

        private static ProfilerMarker[] CreateApplyMarkers()
        {
            var markers = new ProfilerMarker[(int)C3ReplicaStateRecordKind.LeaveInterest + 1];
            foreach (C3ReplicaStateRecordKind kind in Enum.GetValues(typeof(C3ReplicaStateRecordKind)))
                markers[(int)kind] = new ProfilerMarker("C3.ClientReplication.Apply." + kind);
            return markers;
        }

        // tick: the replication frame the record belongs to.
        public void ApplyStateRecord(C3ReplicaStateRecord record, ulong tick)
        {
            using var profile = ApplyMarkers[(int)record.Kind].Auto();
            switch (record.Kind)
            {
                case C3ReplicaStateRecordKind.Spawn:
                    ApplySpawn(record, tick);
                    break;
                // Leaving interest is not death: the replica goes silently, and
                // a later Spawn brings it back with its state at that moment.
                case C3ReplicaStateRecordKind.Despawn:
                    ApplyEntityRemoval(record.EntityId);
                    break;
                case C3ReplicaStateRecordKind.LeaveInterest:
                    ApplyLeaveInterest(record.EntityId);
                    break;
                case C3ReplicaStateRecordKind.UnitActivity:
                {
                    Entity entity = RequireEntity(record.EntityId);
                    gameplay.ApplyActivity(entity, record.Activity);
                    if (record.Activity.ProductionExitCompleted != 0 &&
                        entityManager.HasComponent<C3ReplicaProductionExitBirth>(entity))
                    {
                        entityManager.RemoveComponent<C3ReplicaProductionExitBirth>(
                            entity);
                    }
                    break;
                }
                case C3ReplicaStateRecordKind.UnitCargo:
                {
                    Entity entity = RequireEntity(record.EntityId);
                    C3RenderedAnimationKind previousAnimation =
                        C3AnimationStateDirtyCommands.Resolve(entityManager, entity);
                    gameplay.ApplyCargo(entity, record.Cargo);
                    C3AnimationStateDirtyCommands.MarkIfChanged(
                        world,
                        entityManager,
                        entity,
                        previousAnimation);
                    break;
                }
                case C3ReplicaStateRecordKind.Ownership:
                    ApplyOwnership(
                        RequireEntity(record.EntityId),
                        record.Ownership);
                    break;
                case C3ReplicaStateRecordKind.NavigationObstacle:
                    ApplyNavigationObstacle(
                        RequireEntity(record.EntityId),
                        record.NavigationObstacle);
                    break;
                case C3ReplicaStateRecordKind.CombatState:
                    ApplyCombatState(
                        RequireEntity(record.EntityId),
                        record.Combat);
                    break;
                case C3ReplicaStateRecordKind.CombatStateRemoved:
                    ClearCombatState(RequireEntity(record.EntityId));
                    break;
                case C3ReplicaStateRecordKind.ProjectileSpawn:
                    ApplyProjectileSpawn(record);
                    break;
                case C3ReplicaStateRecordKind.ProjectileState:
                    gameplay.ApplyProjectileState(
                        RequireEntity(record.EntityId),
                        record.Projectile);
                    break;
                case C3ReplicaStateRecordKind.ConstructionState:
                    ApplyConstructionState(
                        RequireEntity(record.EntityId),
                        record.Construction,
                        tick);
                    break;
                case C3ReplicaStateRecordKind.SurfaceResourceState:
                    ApplySurfaceResourceState(
                        RequireEntity(record.EntityId),
                        record.SurfaceResource);
                    break;
                case C3ReplicaStateRecordKind.FieldGrowthState:
                    ApplyFieldGrowthState(
                        RequireEntity(record.EntityId),
                        record.FieldGrowth);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(record));
            }
        }

        public C3ReplicaBootstrap ValidateCatalogIds(C3ReplicatedEntityBaseline baseline)
        {
            C3ReplicaBootstrap? bootstrap = world.GetExistingSystemManaged<
                C3ClientContentStreamingSystem>()?.Bootstrap;
            if (bootstrap == null ||
                baseline.ContentId > bootstrap.Catalog.ContentCount ||
                ((baseline.Fields & C3EntityBaselineFields.Definition) != 0 &&
                 baseline.Definition.Value > C3WorldCatalogAccess.Get(entityManager).NationUnits.Count))
            {
                throw new C3WireFormatException(
                    "The replica baseline references an unknown catalog ID.");
            }

            return bootstrap;
        }

        public void SampleActivity(
            Entity entity,
            DynamicBuffer<C3UnitActivityHistoryElement> history,
            double viewTick)
        {
            C3RenderedAnimationKind previousAnimation =
                C3AnimationStateDirtyCommands.Resolve(entityManager, entity);
            C3UnitActivityKind previousActivity = entityManager.HasComponent<
                    C3UnitActivity>(entity)
                ? entityManager.GetComponentData<C3UnitActivity>(entity).Kind
                : C3UnitActivityKind.Idle;
            if (gameplay.SampleActivity(entity, history, viewTick))
            {
                C3AnimationStateDirtyCommands.MarkIfChanged(
                    world,
                    entityManager,
                    entity,
                    previousAnimation);
                C3UnitActivityKind nextActivity = entityManager.GetComponentData<
                    C3UnitActivity>(entity).Kind;
                if (C3ClientGameplayReplicaStateApplier.InsideHost(previousActivity) !=
                    C3ClientGameplayReplicaStateApplier.InsideHost(nextActivity) ||
                    (previousActivity == C3UnitActivityKind.Interior) !=
                    (nextActivity == C3UnitActivityKind.Interior))
                {
                    C3PresentationDirtyQueueCommands.EnqueueTransform(
                        world,
                        entityManager,
                        entity);
                }
            }
        }

        public void ApplyPresentationCue(
            Entity entity,
            C3ReplicatedEvent value)
        {
            C3RenderedAnimationKind previousAnimation =
                C3AnimationStateDirtyCommands.Resolve(entityManager, entity);
            gameplay.ApplyPresentationCue(entity, value);
            C3AnimationStateDirtyCommands.MarkIfChanged(
                world,
                entityManager,
                entity,
                previousAnimation);
        }

        private void ApplySpawn(C3ReplicaStateRecord record, ulong tick)
        {
            C3ReplicatedEntityBaseline baseline = record.Baseline;
            C3ReplicaBootstrap bootstrap = ValidateCatalogIds(baseline);
            RemoveOutOfInterest(baseline.EntityId);
            if (entitiesById.ContainsKey(baseline.EntityId))
            {
                throw new C3WireFormatException(
                    $"Replica entity {baseline.EntityId} already exists.");
            }

            // Predicted sites stamp obstacles under ids above the floor.
            if (baseline.EntityId > C3CommandPredictionSystem.PredictedIdFloor)
            {
                throw new C3WireFormatException(
                    $"Replica entity {baseline.EntityId} is in the predicted id range.");
            }

            C3NationUnit? definition = null;
            C3NationUnitIndex definitionIndex = default;
            if ((baseline.Fields & C3EntityBaselineFields.Definition) != 0)
            {
                gameplayDefinitions ??= C3WorldCatalogAccess.Get(entityManager)
                    .NationUnits;
                definitionIndex = baseline.Definition;
                if (!definitionIndex.IsResolved || definitionIndex.Value > gameplayDefinitions.Count)
                {
                    throw new C3WireFormatException(
                        $"Replica gameplay definition {definitionIndex.Value} is unavailable.");
                }

                definition = gameplayDefinitions.DefinitionAt(definitionIndex);
            }

            bool kept = false;
            Entity entity = Entity.Null;
            if (retired.Remove(baseline.EntityId, out Entity previous))
            {
                if (Unchanged(previous, record))
                {
                    entitiesById.Add(baseline.EntityId, previous);
                    // Its ownership revision is of the feed before the seek:
                    // one after it, or a continued server's, numbers anew.
                    if (entityManager.HasComponent<C3ReplicatedOwnershipState>(previous))
                    {
                        C3ReplicatedOwnershipState ownership =
                            entityManager.GetComponentData<C3ReplicatedOwnershipState>(previous);
                        ownership.Revision = default;
                        entityManager.SetComponentData(previous, ownership);
                    }

                    // Its claim follows the sites, which the seek changes.
                    claimsDirty |= entityManager.HasComponent<C3ResourceDeposit>(previous);
                    return;
                }

                kept = Keepable(previous, record);
                if (kept)
                {
                    entity = previous;
                    Keep(entity);
                }
                else
                {
                    entityManager.DestroyEntity(previous);
                }
            }

            bool hasCollision = (baseline.Fields & C3EntityBaselineFields.CollisionShape) != 0;
            bool fights = record.HasCombat &&
                gameplay.CanFight(baseline.Kind, definition != null, definitionIndex);
            bool corpse = record.HasCombat &&
                C3ClientGameplayReplicaStateApplier.LosesSelectionAndCollision(record.Combat.LifeKind);
            SpawnParts parts = SpawnParts.None;
            if ((baseline.Fields & C3EntityBaselineFields.Owner) != 0) parts |= SpawnParts.Owner;
            // The server withholds WorldEntitySelectable from a production
            // exit birth until the exit corridor is complete. Its replica
            // carries it from the spawn so its render and selection
            // components are ready while the marker blocks picking, because
            // the later completion is a track update rather than a spawn.
            if (((baseline.Fields & C3EntityBaselineFields.Selectable) != 0 || baseline.IsProductionExitBirth != 0) &&
                !corpse) parts |= SpawnParts.Selectable;
            if (baseline.IsProductionExitBirth != 0) parts |= SpawnParts.ProductionExitBirth;
            if ((baseline.Fields & C3EntityBaselineFields.EnvironmentResource) != 0) parts |= SpawnParts.EnvironmentResource;
            if ((baseline.Fields & C3EntityBaselineFields.SurfaceResource) != 0) parts |= SpawnParts.SurfaceResource;
            if ((baseline.Fields & C3EntityBaselineFields.FieldGrowth) != 0) parts |= SpawnParts.FieldGrowth;
            if ((baseline.Fields & C3EntityBaselineFields.Balloon) != 0) parts |= SpawnParts.Balloon;
            if (hasCollision && !corpse &&
                !(record.HasActivity && C3ClientGameplayReplicaStateApplier.InsideHost(record.Activity.Kind)))
                parts |= SpawnParts.CollisionShape;
            if (definition != null) parts |= SpawnParts.Definition | SpawnParts.Health;
            parts |= baseline.Kind switch
            {
                WorldObjectKind.Unit => SpawnParts.Unit,
                WorldObjectKind.Building => SpawnParts.Building,
                WorldObjectKind.Environment => SpawnParts.Environment,
                WorldObjectKind.Miscellaneous => SpawnParts.None,
                _ => throw new ArgumentOutOfRangeException(nameof(baseline.Kind))
            };

            C3WallPiece wall = default;
            if (baseline.Kind == WorldObjectKind.Building && definition != null &&
                (definition.Definition.Wall || definition.Definition.Gate))
            {
                string content = bootstrap.Catalog.Content(new ContentId(baseline.ContentId)).Value;
                if (C3WorldCatalogAccess.Get(entityManager).Construction.TryGetWallPiece(content[(content.LastIndexOf('/') + 1)..], out var piece))
                {
                    wall = new C3WallPiece { Sprite = (byte)piece.Sprite };
                    parts |= SpawnParts.WallPiece;
                }
            }
            C3ResourceDepositKind depositKind = default;
            if (baseline.Kind == WorldObjectKind.Environment &&
                C3WorldCatalogAccess.Get(entityManager).Construction.Scenery.TryDepositKind(
                    bootstrap.Catalog.Content(new ContentId(baseline.ContentId)),
                    out depositKind))
            {
                parts |= SpawnParts.Deposit;
            }

            // The shared catalog supplies collision inertia locally; no wire fields.
            C3UnitCollisionBody? collisionBody = record.Movement != null
                ? definition?.Definition.UnitCollision : null;
            if (collisionBody != null) parts |= SpawnParts.CollisionBody;
            if (record.Movement != null) parts |= SpawnParts.Walker;
            if (record.HasActivity)
            {
                parts |= SpawnParts.Activity;
                // A unit inside a mine or ferry, on a ferry's ramp or boarding
                // one spawns with what ties it to its host.
                if (record.Activity.Kind == C3UnitActivityKind.Interior) parts |= SpawnParts.Interior;
                else if (record.Activity.HostEntityId != 0) parts |= SpawnParts.RampWalker;
                if (record.Activity.BoardingEntityId != 0) parts |= SpawnParts.Boarding;
            }
            if (record.HasCargoTrack) parts |= SpawnParts.Cargo;
            if (record.HasCombat) parts |= SpawnParts.Combat | SpawnParts.Health;
            if (fights) parts |= SpawnParts.Fighting;

            // One structural change: a new replica is created whole, a kept
            // one takes back what Keep stripped.
            SpawnShape shape = Shape(parts);
            if (kept)
            {
                foreach (ComponentTypeSet types in shape.Sets) entityManager.AddComponent(entity, types);
            }
            else
            {
                entity = entityManager.CreateEntity(shape.Archetype);
            }

            entitiesById.Add(baseline.EntityId, entity);

            entityManager.SetComponentData(entity, new WorldEntityIdentity
            {
                Id = new WorldEntityId(baseline.EntityId)
            });
            entityManager.SetComponentData(entity, new WorldContentReference
            {
                Id = new ContentId(baseline.ContentId)
            });
            entityManager.SetComponentData(entity, new WorldEntityType
            {
                Kind = baseline.Kind
            });
            LocalTransform transform = LocalTransform.FromPositionRotationScale(
                baseline.Position,
                baseline.Rotation,
                baseline.Scale);
            entityManager.SetComponentData(entity, transform);
            entityManager.SetComponentData(entity, new C3NetworkPose
            {
                Position = baseline.Position,
                Rotation = baseline.Rotation
            });
            SetOptionalBaselineComponents(entity, baseline, parts);
            if (definition != null)
            {
                entityManager.SetComponentData(entity, definitionIndex);
                entityManager.SetComponentData(entity, new C3Health
                {
                    CurrentHitPoints = definition.Definition.MaxHitPoints,
                    MaximumHitPoints = definition.Definition.MaxHitPoints,
                    CurrentShield = definition.Definition.Shield
                });
            }

            if (baseline.Kind == WorldObjectKind.Unit)
            {
                entityManager.SetComponentData(entity, new C3UnitNavigationTraversal
                {
                    Kind = definition?.Definition.Medium == C3ObjectMedium.Water
                        ? C3NavigationTraversalKind.Water
                        : C3NavigationTraversalKind.Land
                });
            }

            if ((parts & SpawnParts.WallPiece) != 0) entityManager.SetComponentData(entity, wall);
            if ((parts & SpawnParts.Deposit) != 0)
            {
                entityManager.SetComponentData(entity, new C3ResourceDeposit
                {
                    Kind = depositKind
                });
                claimsDirty = true;
            }

            if (record.Movement != null)
            {
                if (collisionBody is C3UnitCollisionBody body) entityManager.SetComponentData(entity, body);
                C3ClientMovement.Begin(entityManager, entity, record.Movement);
            }
            entityManager.SetComponentEnabled<C3ActivitySamplingActive>(
                entity,
                false);
            // A kept replica's queued transform stays queued.
            if (!kept)
            {
                entityManager.SetComponentEnabled<C3PresentationTransformDirty>(
                    entity,
                    false);
            }

            gameplay.ApplySpawn(entity, record, hasCollision);
            if (record.HasCombat)
            {
                C3RenderedAnimationKind previousAnimation =
                    C3AnimationStateDirtyCommands.Resolve(entityManager, entity);
                gameplay.SpawnCombat(entity, record.Combat, fights);
                // Keep stripped what the replica showed: its new combat
                // starts from nothing, as a new replica's does.
                CombatStateApplied(entity, record.Combat, previousAnimation, default, 0);
            }
            if (record.HasConstruction)
            {
                ApplyConstructionState(entity, record.Construction, tick);
            }

            if (!kept) entityManager.SetName(entity, "C3 Replica");
        }

        [Flags]
        private enum SpawnParts : uint
        {
            None = 0,
            Owner = 1 << 0,
            Selectable = 1 << 1,
            ProductionExitBirth = 1 << 2,
            EnvironmentResource = 1 << 3,
            SurfaceResource = 1 << 4,
            FieldGrowth = 1 << 5,
            Balloon = 1 << 6,
            CollisionShape = 1 << 7,
            Definition = 1 << 8,
            Health = 1 << 9,
            Unit = 1 << 10,
            Building = 1 << 11,
            Environment = 1 << 12,
            WallPiece = 1 << 13,
            Deposit = 1 << 14,
            CollisionBody = 1 << 15,
            Walker = 1 << 16,
            Activity = 1 << 17,
            Cargo = 1 << 18,
            Combat = 1 << 19,
            Fighting = 1 << 20,
            Interior = 1 << 21,
            RampWalker = 1 << 22,
            Boarding = 1 << 23
        }

        // What a replica of a spawn's parts is made of: the archetype a new
        // one is created in, and the same types in sets a kept one takes.
        private readonly struct SpawnShape
        {
            public SpawnShape(EntityArchetype archetype, ComponentTypeSet[] sets)
            {
                Archetype = archetype;
                Sets = sets;
            }

            public EntityArchetype Archetype { get; }
            public ComponentTypeSet[] Sets { get; }
        }

        private readonly Dictionary<SpawnParts, SpawnShape> shapes = new();

        private SpawnShape Shape(SpawnParts parts)
        {
            if (shapes.TryGetValue(parts, out SpawnShape shape)) return shape;
            var types = new List<ComponentType>
            {
                typeof(WorldEntityIdentity), typeof(WorldContentReference), typeof(WorldEntityType),
                typeof(LocalTransform), typeof(LocalToWorld), typeof(C3NetworkPose),
                typeof(C3ActivitySamplingActive), typeof(C3PresentationTransformDirty),
                typeof(C3UnitActivityHistoryElement)
            };
            void Add(SpawnParts part, params ComponentType[] partTypes)
            {
                if ((parts & part) != 0) types.AddRange(partTypes);
            }

            Add(SpawnParts.Owner, typeof(WorldEntityOwner), typeof(C3ReplicatedOwnershipState));
            Add(SpawnParts.Selectable, typeof(WorldEntitySelectable));
            Add(SpawnParts.ProductionExitBirth, typeof(C3ReplicaProductionExitBirth));
            Add(SpawnParts.EnvironmentResource, typeof(C3EnvironmentResource));
            Add(SpawnParts.SurfaceResource, typeof(C3SurfaceResource), typeof(C3SurfaceResourceVisualDirty));
            Add(SpawnParts.FieldGrowth, typeof(C3FieldGrowth), typeof(C3FieldVisualDirty));
            Add(SpawnParts.Balloon, typeof(C3Balloon));
            Add(SpawnParts.CollisionShape, typeof(C3ReplicatedCollisionShape));
            Add(SpawnParts.Definition, typeof(C3NationUnitIndex));
            Add(SpawnParts.Health, typeof(C3Health));
            Add(SpawnParts.Unit, typeof(C3Unit), typeof(C3UnitNavigationTraversal));
            Add(SpawnParts.Building, typeof(C3Building));
            Add(SpawnParts.Environment, typeof(C3Environment));
            Add(SpawnParts.WallPiece, typeof(C3WallPiece));
            Add(SpawnParts.Deposit, typeof(C3ResourceDeposit));
            Add(SpawnParts.CollisionBody, typeof(C3UnitCollisionBody));
            Add(SpawnParts.Walker, C3ClientMovement.Walker);
            Add(SpawnParts.Activity, C3ClientGameplayReplicaStateApplier.ActivityTypes);
            Add(SpawnParts.Cargo, C3ClientGameplayReplicaStateApplier.CargoTypes);
            Add(SpawnParts.Combat, C3ClientGameplayReplicaStateApplier.CombatTypes);
            Add(SpawnParts.Fighting, C3ClientGameplayReplicaStateApplier.FightingTypes);
            Add(SpawnParts.Interior, typeof(C3Interior));
            Add(SpawnParts.RampWalker, typeof(C3TransportRampWalker));
            Add(SpawnParts.Boarding, typeof(C3TransportBoarding));
            var sets = new List<ComponentTypeSet>();
            for (int start = 0; start < types.Count; start += 15)
            {
                var set = new FixedList128Bytes<ComponentType>();
                for (int index = start; index < Math.Min(types.Count, start + 15); index++) set.Add(types[index]);
                sets.Add(new ComponentTypeSet(set));
            }

            shape = new SpawnShape(entityManager.CreateArchetype(types.ToArray()), sets.ToArray());
            shapes.Add(parts, shape);
            return shape;
        }

        // Each deposit is claimed by the live site bound to it, if any. A
        // seek's retired replicas are sites no more.
        public void ClaimDeposits()
        {
            if (!claimsDirty) return;
            claimsDirty = false;
            Dictionary<ulong, ulong> claims = new();
            using (NativeArray<Entity> candidates = sites.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity candidate in candidates)
                {
                    ulong id = entityManager.GetComponentData<WorldEntityIdentity>(candidate).Id.Value;
                    ulong deposit = entityManager.GetComponentData<C3ConstructionSite>(candidate).BoundDepositEntityId;
                    if (deposit != 0 && entityManager.GetComponentData<C3LifeState>(candidate).IsAlive &&
                        entitiesById.TryGetValue(id, out Entity replica) && replica == candidate)
                    {
                        claims.TryAdd(deposit, id);
                    }
                }
            }

            using NativeArray<Entity> found = deposits.ToEntityArray(Allocator.Temp);
            foreach (Entity deposit in found)
            {
                C3ResourceDeposit resource = entityManager.GetComponentData<C3ResourceDeposit>(deposit);
                claims.TryGetValue(entityManager.GetComponentData<WorldEntityIdentity>(deposit).Id.Value,
                    out ulong claim);
                if (resource.ClaimedByEntityId == claim) continue;
                resource.ClaimedByEntityId = claim;
                entityManager.SetComponentData(deposit, resource);
            }
        }

        // A static spawn (an object its baseline places, with no movement,
        // combat, activity, cargo or construction) of what the replica
        // already is: a seek leaves it untouched.
        private bool Unchanged(Entity entity, C3ReplicaStateRecord record)
        {
            C3ReplicatedEntityBaseline baseline = record.Baseline;
            C3EntityBaselineFields fields = baseline.Fields;
            if (record.Movement != null || record.HasCombat || record.HasConstruction || record.HasActivity ||
                record.HasCargoTrack || !entityManager.Exists(entity) ||
                entityManager.GetComponentData<WorldContentReference>(entity).Id.Value != baseline.ContentId ||
                entityManager.GetComponentData<WorldEntityType>(entity).Kind != baseline.Kind ||
                entityManager.HasComponent<C3LifeState>(entity) ||
                entityManager.HasComponent<C3ConstructionSite>(entity) ||
                entityManager.HasComponent<C3UnitActivity>(entity) ||
                entityManager.HasComponent<C3MovementKeyElement>(entity))
            {
                return false;
            }

            C3NetworkPose pose = entityManager.GetComponentData<C3NetworkPose>(entity);
            if (!pose.Position.Equals(baseline.Position) || !pose.Rotation.Equals(baseline.Rotation) ||
                entityManager.GetComponentData<LocalTransform>(entity).Scale != baseline.Scale ||
                entityManager.HasComponent<WorldEntitySelectable>(entity) !=
                ((fields & C3EntityBaselineFields.Selectable) != 0 || baseline.IsProductionExitBirth != 0) ||
                entityManager.HasComponent<C3ReplicaProductionExitBirth>(entity) != (baseline.IsProductionExitBirth != 0) ||
                entityManager.HasComponent<C3EnvironmentResource>(entity) !=
                ((fields & C3EntityBaselineFields.EnvironmentResource) != 0) ||
                entityManager.HasComponent<C3NavigationObstacle>(entity) !=
                ((fields & C3EntityBaselineFields.NavigationObstacle) != 0))
            {
                return false;
            }

            return Holds<WorldEntityOwner>(entity, fields, C3EntityBaselineFields.Owner,
                    owner => owner.SlotId.Value == baseline.OwnerSlot) &&
                Holds<C3NationUnitIndex>(entity, fields, C3EntityBaselineFields.Definition,
                    definition => definition.Value == baseline.Definition.Value) &&
                Holds<C3SurfaceResource>(entity, fields, C3EntityBaselineFields.SurfaceResource,
                    resource => resource.Kind == baseline.SurfaceResource.Kind &&
                        resource.HitPoints == baseline.SurfaceResource.HitPoints &&
                        resource.Available == baseline.SurfaceResource.Available &&
                        resource.StumpVariant == baseline.SurfaceResource.StumpVariant) &&
                Holds<C3FieldGrowth>(entity, fields, C3EntityBaselineFields.FieldGrowth,
                    growth => growth.VisualStage == baseline.FieldGrowth.VisualStage &&
                        growth.RegrowthsUsed == baseline.FieldGrowth.RegrowthsUsed) &&
                Holds<C3ReplicatedCollisionShape>(entity, fields, C3EntityBaselineFields.CollisionShape,
                    shape => shape.Radius == baseline.CollisionRadius) &&
                Holds<C3Balloon>(entity, fields, C3EntityBaselineFields.Balloon,
                    balloon => balloon.LaunchTick == baseline.BalloonLaunchTick);
        }

        // The replica holds T exactly when the baseline has the field, with
        // the baseline value.
        private bool Holds<T>(Entity entity, C3EntityBaselineFields fields, C3EntityBaselineFields field,
            Func<T, bool> same) where T : unmanaged, IComponentData
        {
            bool has = entityManager.HasComponent<T>(entity);
            if (has != ((fields & field) != 0)) return false;
            return !has || same(entityManager.GetComponentData<T>(entity));
        }

        // What its rendering was built from must hold for a replica to take
        // another spawn in place; anything else is replaced. A dead one is
        // replaced too: its corpse visuals are one-way.
        private bool Keepable(Entity entity, C3ReplicaStateRecord record)
        {
            C3ReplicatedEntityBaseline baseline = record.Baseline;
            if (!entityManager.Exists(entity) ||
                entityManager.GetComponentData<WorldContentReference>(entity).Id.Value != baseline.ContentId ||
                entityManager.GetComponentData<WorldEntityType>(entity).Kind != baseline.Kind ||
                entityManager.HasComponent<C3LifeState>(entity) &&
                !entityManager.GetComponentData<C3LifeState>(entity).IsAlive)
            {
                return false;
            }

            bool hasDefinition = (baseline.Fields & C3EntityBaselineFields.Definition) != 0;
            bool selectable = (baseline.Fields & C3EntityBaselineFields.Selectable) != 0 ||
                baseline.IsProductionExitBirth != 0;
            return entityManager.HasComponent<C3NationUnitIndex>(entity) == hasDefinition &&
                (!hasDefinition ||
                 entityManager.GetComponentData<C3NationUnitIndex>(entity).Value == baseline.Definition.Value) &&
                entityManager.HasComponent<WorldEntityOwner>(entity) ==
                ((baseline.Fields & C3EntityBaselineFields.Owner) != 0) &&
                entityManager.HasComponent<WorldEntitySelectable>(entity) == selectable &&
                entityManager.HasComponent<C3SurfaceResource>(entity) ==
                ((baseline.Fields & C3EntityBaselineFields.SurfaceResource) != 0) &&
                entityManager.HasComponent<C3FieldGrowth>(entity) ==
                ((baseline.Fields & C3EntityBaselineFields.FieldGrowth) != 0) &&
                entityManager.HasComponent<C3Balloon>(entity) ==
                ((baseline.Fields & C3EntityBaselineFields.Balloon) != 0) &&
                entityManager.HasComponent<C3ReplicatedCollisionShape>(entity) ==
                ((baseline.Fields & C3EntityBaselineFields.CollisionShape) != 0) &&
                entityManager.HasComponent<C3ConstructionSite>(entity) == record.HasConstruction &&
                entityManager.HasComponent<C3Gate>(entity) == (record.HasConstruction && record.Construction.Gate != 0);
        }

        // Remembers what a kept replica showed and strips what its spawn
        // and tracks added, for the new spawn to apply as to a new replica.
        private void Keep(Entity entity)
        {
            if (!keptShown.ContainsKey(entity))
            {
                keptShown.Add(entity, new Shown
                {
                    Owner = entityManager.HasComponent<WorldEntityOwner>(entity)
                        ? entityManager.GetComponentData<WorldEntityOwner>(entity).SlotId.Value
                        : 0,
                    Stump = entityManager.HasComponent<C3SurfaceResource>(entity)
                        ? entityManager.GetComponentData<C3SurfaceResource>(entity).StumpVariant
                        : default,
                    Stage = entityManager.HasComponent<C3FieldGrowth>(entity)
                        ? entityManager.GetComponentData<C3FieldGrowth>(entity).VisualStage
                        : default
                });
            }

            entityManager.RemoveComponent(entity, SpawnedBaseline);
            entityManager.RemoveComponent(entity, SpawnedMotion);
            gameplay.Reset(entity);
            entityManager.GetBuffer<C3UnitActivityHistoryElement>(entity).Clear();
        }

        private static readonly ComponentTypeSet SpawnedBaseline = new(new[]
        {
            ComponentType.ReadWrite<C3ReplicatedOwnershipState>(),
            ComponentType.ReadWrite<C3EnvironmentResource>(),
            ComponentType.ReadWrite<C3SurfaceResource>(),
            ComponentType.ReadWrite<C3FieldGrowth>(),
            ComponentType.ReadWrite<C3Balloon>(),
            ComponentType.ReadWrite<C3ReplicatedCollisionShape>(),
            ComponentType.ReadWrite<C3ReplicaProductionExitBirth>(),
            ComponentType.ReadWrite<C3Health>(),
            ComponentType.ReadWrite<C3CombatPresentationCue>()
        });

        private static readonly ComponentTypeSet SpawnedMotion = new(new[]
        {
            ComponentType.ReadWrite<C3MovementKeyElement>(),
            ComponentType.ReadWrite<C3MovementPathPoint>(),
            ComponentType.ReadWrite<C3MovementSample>(),
            ComponentType.ReadWrite<C3MovementSamplingActive>(),
            ComponentType.ReadWrite<C3MicroCollisionOffset>(),
            ComponentType.ReadWrite<C3ConstructionSite>(),
            ComponentType.ReadWrite<C3MineAvailability>(),
            ComponentType.ReadWrite<C3ProductionReplicaState>(),
            ComponentType.ReadWrite<C3ProductionReplicaEntry>(),
            ComponentType.ReadWrite<C3ConstructionCurve>(),
            ComponentType.ReadWrite<C3ShipUnderConstruction>(),
            ComponentType.ReadWrite<C3WallPiece>(),
            ComponentType.ReadWrite<C3Gate>(),
            ComponentType.ReadWrite<C3BuildingTurn>(),
            ComponentType.ReadWrite<C3RallyPoint>()
        });

        private struct Shown
        {
            public uint Owner;
            public byte Stump;
            public C3FieldVisualStage Stage;
        }

        private void ApplyConstructionState(
            Entity entity,
            C3ReplicatedConstructionState value,
            ulong tick)
        {
            C3ConstructionSite site = new()
            {
                Progress = value.Progress,
                DurationSeconds = value.DurationSeconds,
                BoundDepositEntityId = value.BoundDepositEntityId,
                VisualStage = value.VisualStage,
                ActiveBuilderCount = value.ActiveBuilderCount,
                Status = value.Status
            };
            C3LifeState life = new()
            {
                Kind = value.LifeKind,
                DeathTick = value.DeathTick,
                DespawnTick = value.DespawnTick,
                CorpseSeed = entityManager.HasComponent<C3LifeState>(entity)
                    ? entityManager.GetComponentData<C3LifeState>(entity).CorpseSeed
                    : 0
            };
            C3Health health = new()
            {
                CurrentHitPoints = value.CurrentHitPoints,
                MaximumHitPoints = value.MaximumHitPoints,
                CurrentShield = entityManager.HasComponent<C3Health>(entity)
                    ? entityManager.GetComponentData<C3Health>(entity).CurrentShield
                    : 0
            };
            if (entityManager.HasComponent<C3ConstructionSite>(entity))
            {
                entityManager.SetComponentData(entity, site);
                entityManager.SetComponentData(entity, health);
            }
            else
            {
                entityManager.AddComponentData(entity, site);
                entityManager.AddComponentData(entity, health);
            }
            gameplay.ApplyLife(entity, life);

            if (value.MineCapacity != 0)
            {
                C3MineAvailability mine = new()
                {
                    OccupantCount = value.MineOccupantCount,
                    ReservedCount = value.MineReservedCount,
                    Capacity = value.MineCapacity
                };
                if (entityManager.HasComponent<C3MineAvailability>(entity))
                {
                    entityManager.SetComponentData(entity, mine);
                }
                else
                {
                    entityManager.AddComponentData(entity, mine);
                }
                if (!entityManager.HasBuffer<C3MineOccupantType>(entity))
                    entityManager.AddBuffer<C3MineOccupantType>(entity);
                DynamicBuffer<C3MineOccupantType> types = entityManager.GetBuffer<C3MineOccupantType>(entity);
                types.Clear();
                if (value.ProductionMode != C3ReplicatedProductionMode.None)
                {
                    gameplayDefinitions ??= C3WorldCatalogAccess.Get(entityManager).NationUnits;
                    foreach (C3MineOccupantType entry in value.MineOccupantTypes!)
                    {
                        C3CatalogWire.Object(gameplayDefinitions, entry.Definition);
                        types.Add(entry);
                    }
                }
            }

            if (value.ProductionMode != C3ReplicatedProductionMode.None ||
                entityManager.HasComponent<C3ProductionReplicaState>(entity))
            {
                if (!entityManager.HasComponent<C3ProductionReplicaState>(entity))
                {
                    entityManager.AddComponent<C3ProductionReplicaState>(entity);
                    entityManager.AddBuffer<C3ProductionReplicaEntry>(entity);
                }

                DynamicBuffer<C3ProductionReplicaEntry> entries =
                    entityManager.GetBuffer<C3ProductionReplicaEntry>(entity);
                if (value.ProductionMode != C3ReplicatedProductionMode.Progress) entries.Clear();
                if (value.ProductionMode == C3ReplicatedProductionMode.Queue)
                {
                    gameplayDefinitions ??= C3WorldCatalogAccess.Get(entityManager).NationUnits;
                    foreach (C3ReplicatedProductionEntry entry in value.ProductionQueue!)
                    {
                        entries.Add(new C3ProductionReplicaEntry
                        {
                            Product = C3CatalogWire.Object(gameplayDefinitions, entry.Product),
                            Count = entry.Count,
                            LastOrder = entry.LastOrder,
                            Repeat = entry.Repeat != 0
                        });
                    }
                }

                entityManager.SetComponentData(entity, new C3ProductionReplicaState
                {
                    QueueVisible = value.ProductionMode != C3ReplicatedProductionMode.None,
                    Product = entries.Length > 0 ? entries[0].Product : default,
                    ProgressRatio = value.ProductionProgressRatio,
                    Stall = value.ProductionStall,
                    Tick = tick
                });
            }

            C3ConstructionCurve curve = new()
            {
                SampleTick = value.SampleTick,
                Progress = value.Progress,
                ProgressRate = value.ProgressRate,
                HitPoints = value.CurrentHitPoints,
                HitPointRate = value.HitPointRate,
                ProductionRatio = value.ProductionProgressRatio,
                ProductionRate = value.ProductionMode != C3ReplicatedProductionMode.None ? value.ProductionRate : 0f
            };
            if (!entityManager.HasComponent<C3ConstructionCurve>(entity))
                entityManager.AddComponentData(entity, curve);
            else
                entityManager.SetComponentData(entity, curve);
            entityManager.SetComponentEnabled<C3ConstructionCurve>(entity,
                curve.ProgressRate != 0f || curve.HitPointRate != 0f || curve.ProductionRate != 0f);

            if (value.ShipProduct.Value != 0)
            {
                gameplayDefinitions ??= C3WorldCatalogAccess.Get(entityManager).NationUnits;
                C3CatalogWire.Object(gameplayDefinitions, value.ShipProduct);
                C3ShipUnderConstruction ship = new()
                {
                    Product = value.ShipProduct,
                    Stage = value.ShipStage
                };
                if (entityManager.HasComponent<C3ShipUnderConstruction>(entity))
                    entityManager.SetComponentData(entity, ship);
                else
                    entityManager.AddComponentData(entity, ship);
            }
            else if (entityManager.HasComponent<C3ShipUnderConstruction>(entity))
            {
                entityManager.RemoveComponent<C3ShipUnderConstruction>(entity);
            }

            if (value.Turn != 0)
            {
                var turn = new C3BuildingTurn { Quarters = value.Turn };
                if (entityManager.HasComponent<C3BuildingTurn>(entity))
                    entityManager.SetComponentData(entity, turn);
                else
                    entityManager.AddComponentData(entity, turn);
            }
            else if (entityManager.HasComponent<C3BuildingTurn>(entity))
                entityManager.RemoveComponent<C3BuildingTurn>(entity);

            if (value.Gate != 0)
            {
                C3Gate gate = new() { Open = value.Gate == 2 };
                if (entityManager.HasComponent<C3Gate>(entity))
                    entityManager.SetComponentData(entity, gate);
                else
                    entityManager.AddComponentData(entity, gate);
            }

            // Rally points are valid for buildings that currently have no
            // production queue, so they must not depend on HasProduction.
            if (value.HasRallyPoint != 0)
            {
                if (entityManager.HasComponent<C3RallyPoint>(entity))
                    entityManager.SetComponentData(entity, new C3RallyPoint { Position = value.RallyPoint });
                else
                    entityManager.AddComponentData(entity, new C3RallyPoint { Position = value.RallyPoint });
            }
            else if (entityManager.HasComponent<C3RallyPoint>(entity))
            {
                entityManager.RemoveComponent<C3RallyPoint>(entity);
            }

            if (C3ClientGameplayReplicaStateApplier.LosesSelectionAndCollision(value.LifeKind))
            {
                if (entityManager.HasComponent<WorldEntitySelectable>(entity))
                {
                    entityManager.RemoveComponent<WorldEntitySelectable>(entity);
                }

                ApplyCorpseState(entity);
            }

            C3PresentationDirtyQueueCommands.EnqueueTransform(
                world,
                entityManager,
                entity);
            if (value.BoundDepositEntityId != 0 &&
                entitiesById.TryGetValue(
                    value.BoundDepositEntityId,
                    out Entity deposit) &&
                entityManager.HasComponent<C3ResourceDeposit>(deposit))
            {
                C3ResourceDeposit resource = entityManager.GetComponentData<
                    C3ResourceDeposit>(deposit);
                resource.ClaimedByEntityId = value.LifeKind == C3LifeKind.Alive
                    ? entityManager.GetComponentData<WorldEntityIdentity>(
                        entity).Id.Value
                    : 0;
                entityManager.SetComponentData(deposit, resource);
            }
        }

        private bool CanInspectOwner(uint owner)
        {
            using EntityQuery players = entityManager.CreateEntityQuery(ComponentType.ReadOnly<C3LocalPlayer>());
            if (players.IsEmpty) return false;
            C3LocalPlayer player = players.GetSingleton<C3LocalPlayer>();
            if (player.IsSpectator || player.Controls.Contains(new PlayerSlotId(owner))) return true;
            return C3ClientReplicationReceiveSystem.EconomyOf(entityManager, owner) != null;
        }

        private void ApplyOwnership(
            Entity entity,
            C3ReplicatedOwnershipState value)
        {
            if (entityManager.HasComponent<C3ReplicatedOwnershipState>(entity) &&
                entityManager.GetComponentData<C3ReplicatedOwnershipState>(
                    entity).Revision.Value >= value.Revision.Value)
            {
                return;
            }

            if (!entityManager.HasComponent<WorldEntityOwner>(entity))
            {
                throw new C3WireFormatException(
                    "An ownership update requires an owned replica entity.");
            }

            if (entityManager.GetComponentData<WorldEntityOwner>(entity).SlotId.Value != value.OwnerSlot)
            {
                using EntityQuery players = entityManager.CreateEntityQuery(ComponentType.ReadOnly<C3LocalPlayer>());
                if (!players.IsEmpty)
                {
                    C3ControlSet controls = players.GetSingleton<C3LocalPlayer>().Controls;
                    if (!controls.IsEmpty && !controls.Contains(new PlayerSlotId(value.OwnerSlot)) &&
                        entityManager.HasComponent<C3RallyPoint>(entity))
                        entityManager.RemoveComponent<C3RallyPoint>(entity);
                }
            }
            if (entityManager.GetComponentData<WorldEntityOwner>(entity).SlotId.Value != value.OwnerSlot &&
                entityManager.HasComponent<C3ProductionReplicaState>(entity) &&
                !CanInspectOwner(value.OwnerSlot))
            {
                // Revoke before deferred construction tracks can arrive for an enemy owner.
                C3ProductionReplicaState production = entityManager.GetComponentData<C3ProductionReplicaState>(entity);
                if (entityManager.HasComponent<C3ShipUnderConstruction>(entity))
                    entityManager.RemoveComponent<C3ShipUnderConstruction>(entity);
                production.QueueVisible = false;
                production.Product = default;
                production.ProgressRatio = 0;
                entityManager.SetComponentData(entity, production);
                entityManager.GetBuffer<C3ProductionReplicaEntry>(entity).Clear();
                C3ConstructionCurve curve = entityManager.GetComponentData<C3ConstructionCurve>(entity);
                curve.ProductionRatio = 0;
                curve.ProductionRate = 0;
                entityManager.SetComponentData(entity, curve);
            }
            entityManager.SetComponentData(entity, new WorldEntityOwner
            {
                SlotId = new PlayerSlotId(value.OwnerSlot)
            });
            SetOrAddComponent(entity, value);
            if (!entityManager.HasComponent<C3OwnerVisualDirty>(entity))
            {
                entityManager.AddComponent<C3OwnerVisualDirty>(entity);
            }

            entityManager.SetComponentEnabled<C3OwnerVisualDirty>(entity, true);
        }

        // A replica projectile flies from its replicated state
        // (C3ClientProjectileFlightJob) until its despawn.
        private void ApplyProjectileSpawn(C3ReplicaStateRecord record)
        {
            if (entitiesById.ContainsKey(record.EntityId))
            {
                throw new C3WireFormatException(
                    $"Replica projectile {record.EntityId} already exists.");
            }

            C3ReplicatedProjectileState flight = record.Projectile;
            quaternion rotation = C3ProjectileFlight.Rotation(flight.Value.Velocity);
            Entity entity = entityManager.CreateEntity(
                typeof(WorldEntityIdentity),
                typeof(LocalTransform),
                typeof(LocalToWorld),
                typeof(C3NetworkPose),
                typeof(C3ProjectileFlightSample),
                typeof(C3ReplicaProjectile));
            entitiesById.Add(record.EntityId, entity);
            entityManager.SetComponentData(entity, new WorldEntityIdentity
            {
                Id = new WorldEntityId(record.EntityId)
            });
            entityManager.SetComponentData(entity, LocalTransform.FromPositionRotation(flight.Position, rotation));
            entityManager.SetComponentData(entity, new C3NetworkPose
            {
                Position = flight.Position,
                Rotation = rotation
            });
            gameplay.ApplyProjectileState(entity, flight);
            entityManager.SetName(entity, "C3 Replica Projectile");
        }

        // The baseline's parts, on a replica created with their components.
        private void SetOptionalBaselineComponents(
            Entity entity,
            C3ReplicatedEntityBaseline baseline,
            SpawnParts parts)
        {
            if ((parts & SpawnParts.Owner) != 0)
            {
                entityManager.SetComponentData(entity, new WorldEntityOwner
                {
                    SlotId = new PlayerSlotId(baseline.OwnerSlot)
                });
                entityManager.SetComponentData(entity,
                    new C3ReplicatedOwnershipState
                    {
                        Revision = new C3TrackRevision(1),
                        OwnerSlot = baseline.OwnerSlot
                    });
            }

            if ((parts & SpawnParts.SurfaceResource) != 0)
            {
                entityManager.SetComponentData(entity, new C3SurfaceResource
                {
                    Kind = baseline.SurfaceResource.Kind,
                    HitPoints = baseline.SurfaceResource.HitPoints,
                    Available = baseline.SurfaceResource.Available,
                    StumpVariant = baseline.SurfaceResource.StumpVariant
                });
                entityManager.SetComponentEnabled<C3SurfaceResourceVisualDirty>(
                    entity,
                    false);
            }

            if ((parts & SpawnParts.FieldGrowth) != 0)
            {
                entityManager.SetComponentData(entity, new C3FieldGrowth
                {
                    VisualStage = baseline.FieldGrowth.VisualStage,
                    RegrowthsUsed = baseline.FieldGrowth.RegrowthsUsed
                });
                entityManager.SetComponentEnabled<C3FieldVisualDirty>(
                    entity,
                    false);
            }

            if ((parts & SpawnParts.Balloon) != 0)
            {
                entityManager.SetComponentData(entity, new C3Balloon
                {
                    LaunchTick = baseline.BalloonLaunchTick
                });
            }

            if ((parts & SpawnParts.CollisionShape) != 0)
            {
                entityManager.SetComponentData(
                    entity,
                    new C3ReplicatedCollisionShape
                    {
                        Radius = baseline.CollisionRadius
                    });
            }

            ApplyNavigationObstacle(entity, (baseline.Fields & C3EntityBaselineFields.NavigationObstacle) != 0
                ? baseline.NavigationObstacle : default);
        }

        private void ApplySurfaceResourceState(
            Entity entity,
            C3ReplicatedSurfaceResourceState value)
        {
            if (!entityManager.HasComponent<C3SurfaceResource>(entity))
            {
                throw new C3WireFormatException(
                    "A surface resource update targets a non-resource entity.");
            }

            C3SurfaceResource previous = entityManager.GetComponentData<
                C3SurfaceResource>(entity);
            entityManager.SetComponentData(entity, new C3SurfaceResource
            {
                Kind = value.Kind,
                HitPoints = value.HitPoints,
                Available = value.Available,
                StumpVariant = value.StumpVariant
            });
            if (previous.StumpVariant != value.StumpVariant)
            {
                entityManager.SetComponentEnabled<C3SurfaceResourceVisualDirty>(
                    entity,
                    true);
            }
        }

        private void ApplyFieldGrowthState(
            Entity entity,
            C3ReplicatedFieldGrowthState value)
        {
            if (!entityManager.HasComponent<C3FieldGrowth>(entity))
            {
                throw new C3WireFormatException(
                    "A field growth update targets a non-field entity.");
            }

            C3FieldGrowth previous = entityManager.GetComponentData<
                C3FieldGrowth>(entity);
            entityManager.SetComponentData(entity, new C3FieldGrowth
            {
                VisualStage = value.VisualStage,
                RegrowthsUsed = value.RegrowthsUsed
            });
            if (previous.VisualStage != value.VisualStage)
            {
                entityManager.SetComponentEnabled<C3FieldVisualDirty>(
                    entity,
                    true);
            }
        }

        // A replay seeks: until the target's snapshot or the feed after it
        // spawns them again, the replicas stand retired, out of reach of
        // ids, still rendered. Projectiles go at once; a new flight replaces
        // one.
        public void Retire()
        {
            C3PresentationDirtyQueueCommands.Clear(world, entityManager);
            using NativeList<Entity> projectiles = new(Allocator.Temp);
            foreach ((ulong id, Entity entity) in entitiesById)
            {
                if (!entityManager.Exists(entity)) continue;
                if (entityManager.HasComponent<C3ReplicaProjectile>(entity)) projectiles.Add(entity);
                else retired[id] = entity;
            }

            entityManager.DestroyEntity(projectiles.AsArray());
            entitiesById.Clear();
            // By entity, not by query: a building kept out of interest takes
            // its rendered parts (LinkedEntityGroup) with it, which the query
            // does not match.
            using NativeArray<Entity> kept = outOfInterest.ToEntityArray(Allocator.Temp);
            entityManager.DestroyEntity(kept);
        }

        // The replicas the target did not spawn again go, as each would
        // leave interest.
        private void RemoveRetired()
        {
            using NativeList<Entity> entities = new(retired.Count, Allocator.Temp);
            foreach ((ulong id, Entity entity) in retired)
            {
                keptShown.Remove(entity);
                if (!entityManager.Exists(entity)) continue;
                entities.Add(entity);
            }

            entityManager.DestroyEntity(entities.AsArray());
            retired.Clear();
        }

        // The target's state is applied: the replicas a seek kept rebuild
        // their rendering only where what they show changed, and redraw
        // their pose and animation from the target's.
        public void Settle()
        {
            RemoveRetired();
            claimsDirty = true;
            foreach ((Entity entity, Shown shown) in keptShown)
            {
                if (!entityManager.Exists(entity)) continue;
                if (entityManager.HasComponent<WorldEntityOwner>(entity))
                {
                    bool changed = entityManager.GetComponentData<WorldEntityOwner>(entity).SlotId.Value != shown.Owner;
                    if (changed && !entityManager.HasComponent<C3OwnerVisualDirty>(entity))
                        entityManager.AddComponent<C3OwnerVisualDirty>(entity);
                    if (entityManager.HasComponent<C3OwnerVisualDirty>(entity))
                        entityManager.SetComponentEnabled<C3OwnerVisualDirty>(entity, changed);
                }

                if (entityManager.HasComponent<C3SurfaceResource>(entity))
                {
                    entityManager.SetComponentEnabled<C3SurfaceResourceVisualDirty>(entity,
                        entityManager.GetComponentData<C3SurfaceResource>(entity).StumpVariant != shown.Stump);
                }

                if (entityManager.HasComponent<C3FieldGrowth>(entity))
                {
                    entityManager.SetComponentEnabled<C3FieldVisualDirty>(entity,
                        entityManager.GetComponentData<C3FieldGrowth>(entity).VisualStage != shown.Stage);
                }

                C3PresentationDirtyQueueCommands.EnqueueTransform(world, entityManager, entity);
                C3PresentationDirtyQueueCommands.EnqueueAnimation(world, entityManager, entity);
            }

            keptShown.Clear();
        }

        public bool Settling => retired.Count != 0 || keptShown.Count != 0;

        // A move sends a despawn immediately followed by the new baseline.
        // Rebinding the balloon after removal leaves a frame without its
        // canopy because structural presentation prep has already run.
        internal Entity RetainMovingBalloon(C3ReplicaStateRecord despawn, C3ReplicaStateRecord spawn)
        {
            if (spawn.Kind != C3ReplicaStateRecordKind.Spawn || spawn.EntityId != despawn.EntityId ||
                !entitiesById.TryGetValue(despawn.EntityId, out Entity entity) ||
                !entityManager.HasComponent<C3Balloon>(entity) || !Keepable(entity, spawn))
                return Entity.Null;

            entitiesById.Remove(despawn.EntityId);
            retired.Add(despawn.EntityId, entity);
            return entity;
        }

        // The authority drops a building from interest on its own clock, while
        // the fog closes on the presentation's: the building stays as last
        // seen until the fog covers it, so it never vanishes in plain view.
        // Units go at once.
        private void ApplyLeaveInterest(ulong entityId)
        {
            Entity entity = RequireEntity(entityId);
            if (!KeepsBuildingsOutOfInterest || !entityManager.HasComponent<C3Building>(entity))
            {
                ApplyEntityRemoval(entityId);
                return;
            }

            entitiesById.Remove(entityId);
            (float3 low, float3 high) = DrawnBounds(entity);
            // Drawing only: no selection, pick, order target or tooltip.
            entityManager.RemoveComponent(entity, new ComponentTypeSet(ComponentType.ReadWrite<WorldEntitySelectable>(),
                ComponentType.ReadWrite<C3Selectable>(), ComponentType.ReadWrite<C3Selected>()));
            entityManager.AddComponentData(entity, new C3ReplicaOutOfInterest { Low = low, High = high, Open = -1 });
        }

        // World bounds of a building's drawn box (as C3SelectionRayBox.Drawn),
        // or its place when nothing draws it.
        private (float3 Low, float3 High) DrawnBounds(Entity entity)
        {
            LocalTransform pose = entityManager.GetComponentData<LocalTransform>(entity);
            float3 low = pose.Position, high = low;
            if (!entityManager.HasComponent<C3Selectable>(entity)) return (low, high);
            C3Selectable selectable = entityManager.GetComponentData<C3Selectable>(entity);
            bool own = math.any(selectable.DrawnBoundsExtents != 0f);
            float3 center = own ? selectable.DrawnBoundsCenter : selectable.LocalBoundsCenter;
            float3 extents = own ? selectable.DrawnBoundsExtents : selectable.LocalBoundsExtents;
            for (int corner = 0; corner < 8; corner++)
            {
                float3 sign = new((corner & 1) != 0 ? 1f : -1f, (corner & 2) != 0 ? 1f : -1f, (corner & 4) != 0 ? 1f : -1f);
                float3 point = pose.TransformPoint(center + extents * sign);
                low = math.min(low, point);
                high = math.max(high, point);
            }
            return (low, high);
        }

        // Sight back before the fog closed: the building comes back whole.
        private void RemoveOutOfInterest(ulong entityId)
        {
            if (outOfInterest.IsEmpty) return;
            using NativeArray<Entity> entities = outOfInterest.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in entities)
                if (entityManager.GetComponentData<WorldEntityIdentity>(entity).Id.Value == entityId)
                    entityManager.DestroyEntity(entity);
        }

        private void ApplyEntityRemoval(ulong entityId)
        {
            Entity entity = RequireEntity(entityId);
            entitiesById.Remove(entityId);
            if (entityManager.Exists(entity))
            {
                entityManager.DestroyEntity(entity);
            }
        }

        private void ApplyNavigationObstacle(
            Entity entity,
            C3ReplicatedNavigationObstacleState state)
        {
            bool hasObstacle = entityManager.HasComponent<
                C3NavigationObstacle>(entity);
            if (!state.IsPresent)
            {
                if (hasObstacle)
                {
                    C3NavigationObstacleCommands.Remove(entityManager, entity);
                }

                return;
            }

            if (!hasObstacle)
            {
                C3NavigationObstacleCommandResult result =
                    C3NavigationObstacleCommands.Stamp(
                        entityManager,
                        entity,
                        state.Priority,
                        state.ResolvedCellOffsets,
                        entityManager.GetComponentData<WorldEntityIdentity>(
                            entity).Id.Value);
                if (result != C3NavigationObstacleCommandResult.Queued)
                {
                    throw new InvalidOperationException(
                        $"Could not apply replicated obstacle: {result}");
                }

                return;
            }

            C3NavigationObstacleCommandResult updateResult =
                C3NavigationObstacleCommands.Update(
                    entityManager,
                    entity,
                    state.Priority,
                    state.ResolvedCellOffsets);
            if (updateResult != C3NavigationObstacleCommandResult.Queued)
            {
                throw new InvalidOperationException(
                    $"Could not update replicated obstacle: {updateResult}");
            }
        }

        private void ApplyCombatState(
            Entity entity,
            C3ReplicatedCombatState value)
        {
            C3RenderedAnimationKind previousAnimation =
                C3AnimationStateDirtyCommands.Resolve(entityManager, entity);
            C3CombatRuntime previous = entityManager.HasComponent<C3CombatRuntime>(entity)
                ? entityManager.GetComponentData<C3CombatRuntime>(entity) : default;
            byte previousDeathWeapon = entityManager.HasComponent<C3LifeState>(entity)
                ? entityManager.GetComponentData<C3LifeState>(entity).DeathWeapon
                : (byte)0;
            if (!gameplay.ApplyCombatState(entity, value))
            {
                return;
            }

            CombatStateApplied(entity, value, previousAnimation, previous, previousDeathWeapon);
        }

        private void CombatStateApplied(Entity entity, C3ReplicatedCombatState value,
            C3RenderedAnimationKind previousAnimation, C3CombatRuntime previous, byte previousDeathWeapon)
        {
            // The unprepare clip is drawn by view tick, not by state kind;
            // the death weapon picks a clip of the same kind after a death
            // cue drew the plain one.
            if ((previous.UnprepareStartTick != value.UnprepareStartTick || previousDeathWeapon != value.DeathWeapon ||
                 previous.ChargeStartTick != value.ChargeStartTick || previous.ReadySlot != value.ReadySlot ||
                 ApplyCombatStatesJob.Walks(previous.Phase) != ApplyCombatStatesJob.Walks(value.Phase)) &&
                entityManager.HasComponent<C3AnimationStateDirty>(entity))
            {
                C3PresentationDirtyQueueCommands.EnqueueAnimation(world, entityManager, entity);
            }
            else
            {
                C3AnimationStateDirtyCommands.MarkIfChanged(
                    world,
                    entityManager,
                    entity,
                    previousAnimation);
            }
            if (C3ClientGameplayReplicaStateApplier.LosesSelectionAndCollision(value.LifeKind))
            {
                ApplyCorpseState(entity);
            }
        }

        private void ClearCombatState(Entity entity)
        {
            C3RenderedAnimationKind previousAnimation =
                C3AnimationStateDirtyCommands.Resolve(entityManager, entity);
            gameplay.ClearCombatState(entity);
            C3AnimationStateDirtyCommands.MarkIfChanged(
                world,
                entityManager,
                entity,
                previousAnimation);
        }

        private void ApplyCorpseState(Entity entity)
        {
            if (entityManager.HasComponent<C3ReplicatedCollisionShape>(entity))
            {
                entityManager.RemoveComponent<C3ReplicatedCollisionShape>(entity);
            }

            if (entityManager.HasComponent<C3Selectable>(entity))
            {
                entityManager.RemoveComponent<C3Selectable>(entity);
            }

            if (entityManager.HasComponent<C3Selected>(entity))
            {
                entityManager.RemoveComponent<C3Selected>(entity);
            }
        }

        private void SetOrAddComponent<T>(Entity entity, T value)
            where T : unmanaged, IComponentData
        {
            if (entityManager.HasComponent<T>(entity))
            {
                entityManager.SetComponentData(entity, value);
            }
            else
            {
                entityManager.AddComponentData(entity, value);
            }
        }

        private Entity RequireEntity(ulong entityId)
        {
            if (!entitiesById.TryGetValue(entityId, out Entity entity) ||
                !entityManager.Exists(entity))
            {
                throw new C3WireFormatException(
                    $"Replica entity {entityId} does not exist.");
            }

            return entity;
        }
    }
}
