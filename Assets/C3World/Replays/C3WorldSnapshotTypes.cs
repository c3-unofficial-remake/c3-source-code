// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Entities;
using C3Replication;

namespace C3World
{
    // What a world snapshot does with each component type a server world
    // holds. Every type is listed: a capture throws on one that is not, and
    // C3WorldSnapshotTests fails on any component type of ours not listed,
    // so a new component decides here.
    internal enum C3SnapshotTypeKind : byte
    {
        // Saved and restored as it is.
        Saved,
        // A restored entity has it; its system rebuilds the value.
        Rebuilt,
        // A buffer of requests or events a tick drains, so a capture between
        // ticks finds it empty and fails otherwise: a restored entity has it,
        // empty.
        Transient,
        // A restored entity goes without it; its system adds it back.
        Stripped,
        // Its entity is the session's, not the match's: never saved, and a
        // continued server keeps its own.
        Session,
        // Its entity comes from the world file and the install, as the
        // continued server materializes it.
        World,
        // Only client worlds hold it.
        Client,
        // A frozen layout of a saved type that an older file holds: decoded
        // into it, converted by its migration, never captured.
        Legacy
    }

    // A saved type's class as it was before an incompatible change, frozen
    // under the storage id it had then; the changed class took a new id. A
    // file holding the old id loads into it, and its migration system
    // converts it (C3SnapshotMigrationGroup). Stored per field like the rest.
    internal sealed class C3SnapshotLegacyType
    {
        public C3SnapshotLegacyType(string id, Type type, Type target, Type migration)
        {
            Id = id;
            Type = type;
            Target = target;
            Migration = migration;
        }

        public string Id { get; }
        public Type Type { get; }
        // The saved type its migration converts it into.
        public Type Target { get; }
        public Type Migration { get; }
    }

    // This build's listing (Production), built once and never changed; a
    // test builds its own with types of its own and hands it to the
    // snapshot's capture and decode, whose restore reads it too.
    internal sealed class C3WorldSnapshotTypes
    {
        [C3Runtime.C3ProcessShared("this build's snapshot type listing, built once and never changed")]
        public static C3WorldSnapshotTypes Production { get; } = new();

        private readonly Dictionary<string, (C3SnapshotTypeKind Kind, string Reason)> Types =
            new(StringComparer.Ordinal);

        // A saved, rebuilt or legacy type's storage id: what a snapshot file
        // and C3SnapshotLayouts name it by. An id keeps its type while
        // fields are only added or removed; an incompatible change takes a
        // new id and leaves the old one to a legacy type.
        private readonly Dictionary<string, string> IdsByType = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> TypesById = new(StringComparer.Ordinal);
        private readonly List<C3SnapshotLegacyType> LegacyTypes = new();
        private readonly IReadOnlyList<Type> Transients;
        // Rebuilt types only a singleton the continued server materializes
        // holds: no system rebuilds them on any other entity.
        private readonly IReadOnlyCollection<string> SingletonTypes;

        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly string[] ClientAssemblies = { "C3.Replication.Client" };
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly string[] ClientNamespaces = { "C3Presentation.", "C3Objects.C3" };

        // This build's listing with a test's own saved and legacy types.
        internal C3WorldSnapshotTypes(IEnumerable<(string Id, Type Type)> saved,
            IEnumerable<C3SnapshotLegacyType> legacies) : this()
        {
            foreach ((string id, Type type) in saved) Stored(C3SnapshotTypeKind.Saved, string.Empty, id, type);
            foreach (C3SnapshotLegacyType legacy in legacies) Legacy(legacy.Id, legacy.Type, legacy.Target, legacy.Migration);
        }

        private C3WorldSnapshotTypes()
        {
            Saved(
                ("building-turn", typeof(C3Gameplay.C3BuildingTurn)),
                ("construction-site", typeof(C3Gameplay.C3ConstructionSite)),
                ("construction-batch", typeof(C3Gameplay.C3ConstructionBatch)),
                ("environment-resource", typeof(C3Gameplay.C3EnvironmentResource)),
                ("exit-corridor", typeof(C3Gameplay.C3ExitCorridor)),
                ("gate", typeof(C3Gameplay.C3Gate)),
                ("mill-seed-request", typeof(C3Gameplay.C3MillSeedRequest)),
                ("mill-state", typeof(C3Gameplay.C3MillState)),
                ("production-exit-corridor", typeof(C3Gameplay.C3ProductionExitCorridor)),
                ("production-order", typeof(C3Gameplay.C3ProductionOrder)),
                ("rally-point", typeof(C3Gameplay.C3RallyPoint)),
                ("resource-deposit", typeof(C3Gameplay.C3ResourceDeposit)),
                ("unit", typeof(C3Gameplay.C3Unit)),
                ("unit-avoidance-state", typeof(C3Gameplay.C3UnitAvoidanceState)),
                ("unit-collision-body", typeof(C3Gameplay.C3UnitCollisionBody)),
                ("unit-collision-dirty", typeof(C3Gameplay.C3UnitCollisionDirty)),
                ("unit-external-waypoint", typeof(C3Gameplay.C3UnitExternalWaypoint)),
                ("unit-locomotion", typeof(C3Gameplay.C3UnitLocomotion)),
                ("wall-piece", typeof(C3Gameplay.C3WallPiece)));
            Saved(
                ("activity-request", typeof(C3Gameplay.C3ActivityRequest)),
                ("balloon", typeof(C3Gameplay.C3Balloon)),
                ("capture-request", typeof(C3Gameplay.C3CaptureRequest)),
                ("capture-schedule", typeof(C3Gameplay.C3CaptureSchedule)),
                ("combat-decision-queued", typeof(C3Gameplay.C3CombatDecisionQueued)),
                ("combat-decision-schedule", typeof(C3Gameplay.C3CombatDecisionSchedule)),
                ("combat-decision-work", typeof(C3Gameplay.C3CombatDecisionWork)),
                ("combat-policy", typeof(C3Gameplay.C3CombatPolicy)),
                ("combat-random", typeof(C3Gameplay.C3CombatRandom)),
                ("combat-release-queued", typeof(C3Gameplay.C3CombatReleaseQueued)),
                ("combat-release-work", typeof(C3Gameplay.C3CombatReleaseWork)),
                ("combat-runtime", typeof(C3Gameplay.C3CombatRuntime)),
                ("animation-runtime", typeof(C3Gameplay.C3AnimationRuntime)),
                ("combat-state-request", typeof(C3Gameplay.C3CombatStateRequest)),
                ("combat-turn-queued", typeof(C3Gameplay.C3CombatTurnQueued)),
                ("combat-turn-work", typeof(C3Gameplay.C3CombatTurnWork)),
                ("diplomacy-mask", typeof(C3Gameplay.C3DiplomacyMask)),
                ("mission-unplayable", typeof(C3Gameplay.C3MissionUnplayable)),
                ("field-growth", typeof(C3Gameplay.C3FieldGrowth)),
                ("explosion-flight", typeof(C3Gameplay.C3ExplosionFlight)),
                ("simulated-point", typeof(C3Gameplay.C3SimulatedPoint)),
                ("fishing-boat", typeof(C3Gameplay.C3FishingBoat)),
                ("health", typeof(C3Gameplay.C3Health)),
                ("health-request", typeof(C3Gameplay.C3HealthRequest)),
                ("starting-research-request", typeof(C3Gameplay.C3StartingResearchRequest)),
                ("interior", typeof(C3Gameplay.C3Interior)),
                ("life-request", typeof(C3Gameplay.C3LifeRequest)),
                ("life-state", typeof(C3Gameplay.C3LifeState)),
                ("mine-availability", typeof(C3Gameplay.C3MineAvailability)),
                ("mine-corridor", typeof(C3Gameplay.C3MineCorridor)),
                ("mine-exit", typeof(C3Gameplay.C3MineExit)),
                ("mine-exit-point", typeof(C3Gameplay.C3MineExitPoint)),
                ("mine-exit-request", typeof(C3Gameplay.C3MineExitRequest)),
                ("mine-income-accumulator", typeof(C3Gameplay.C3MineIncomeAccumulator)),
                ("mine-occupant", typeof(C3Gameplay.C3MineOccupant)),
                ("mine-reservation", typeof(C3Gameplay.C3MineReservation)),
                ("mine-reserved-worker", typeof(C3Gameplay.C3MineReservedWorker)),
                ("mine-runtime", typeof(C3Gameplay.C3MineRuntime)),
                ("navigation-completion", typeof(C3Gameplay.C3NavigationCompletion)),
                ("navigation-goal", typeof(C3Gameplay.C3NavigationGoal)),
                ("navigation-goal-path-state", typeof(C3Gameplay.C3NavigationGoalPathState)),
                ("navigation-request", typeof(C3Gameplay.C3NavigationRequest)),
                ("order-request", typeof(C3Gameplay.C3OrderRequest)),
                ("port-water-point", typeof(C3Gameplay.C3PortWaterPoint)),
                ("pose-facing-request", typeof(C3Gameplay.C3PoseFacingRequest)),
                ("ship", typeof(C3Gameplay.C3Ship)),
                ("squad-request", typeof(C3Gameplay.C3SquadRequest)),
                ("squad-runtime", typeof(C3Gameplay.C3SquadRuntime)),
                ("static-attacker", typeof(C3Gameplay.C3StaticAttacker)),
                ("surface-gather-runtime", typeof(C3Gameplay.C3SurfaceGatherRuntime)),
                ("surface-gatherer", typeof(C3Gameplay.C3SurfaceGatherer)),
                ("surface-resource", typeof(C3Gameplay.C3SurfaceResource)),
                ("surface-worker-cargo", typeof(C3Gameplay.C3SurfaceWorkerCargo)),
                ("transport", typeof(C3Gameplay.C3Transport)),
                ("transport-boarder", typeof(C3Gameplay.C3TransportBoarder)),
                ("transport-corridor", typeof(C3Gameplay.C3TransportCorridor)),
                ("transport-exit", typeof(C3Gameplay.C3TransportExit)),
                ("transport-leaving", typeof(C3Gameplay.C3TransportLeaving)),
                ("transport-passenger", typeof(C3Gameplay.C3TransportPassenger)),
                ("transport-ramp-walker", typeof(C3Gameplay.C3TransportRampWalker)),
                ("transport-reserved-boarder", typeof(C3Gameplay.C3TransportReservedBoarder)),
                ("unit-activity", typeof(C3Gameplay.C3UnitActivity)),
                ("unit-attack-cooldown", typeof(C3Gameplay.C3UnitAttackCooldown)),
                ("weapon-volley", typeof(C3Gameplay.C3WeaponVolley)),
                ("unit-kill-count", typeof(C3Gameplay.C3UnitKillCount)),
                ("unit-order", typeof(C3Gameplay.C3UnitOrder)),
                ("unit-order-revision", typeof(C3Gameplay.C3UnitOrderRevision)),
                ("vision-team", typeof(C3Gameplay.C3VisionTeam)));
            // Commands waiting for their tick, and their member lists.
            Saved(
                ("attack-command-member", typeof(C3Gameplay.C3AttackCommandMember)),
                ("construction-command-builder", typeof(C3Gameplay.C3ConstructionCommandBuilder)),
                ("construction-command-wall-cell", typeof(C3Gameplay.C3ConstructionCommandWallCell)),
                ("construction-command-site", typeof(C3Gameplay.C3ConstructionCommandSite)),
                ("delete-command-entity", typeof(C3Gameplay.C3DeleteCommandEntity)),
                ("formation-move-member", typeof(C3Gameplay.C3FormationMoveMember)),
                ("gather-command-member", typeof(C3Gameplay.C3GatherCommandMember)),
                ("idle-disperse-cell", typeof(C3Gameplay.C3IdleDisperseCell)),
                ("idle-disperse-state", typeof(C3Gameplay.C3IdleDisperseState)),
                ("production-exit-completed", typeof(C3Gameplay.C3ProductionExitCompleted)),
                ("production-rally-state", typeof(C3Gameplay.C3ProductionRallyState)),
                ("scheduled-attack-command", typeof(C3Gameplay.C3ScheduledAttackCommand)),
                ("scheduled-cancel-construction-command", typeof(C3Gameplay.C3ScheduledCancelConstructionCommand)),
                ("scheduled-command", typeof(C3Gameplay.C3ScheduledCommand)),
                ("scheduled-construction-command", typeof(C3Gameplay.C3ScheduledConstructionCommand)),
                ("scheduled-delete-entities-command", typeof(C3Gameplay.C3ScheduledDeleteEntitiesCommand)),
                ("scheduled-formation-move-command", typeof(C3Gameplay.C3ScheduledFormationMoveCommand)),
                ("scheduled-gather-command", typeof(C3Gameplay.C3ScheduledGatherCommand)),
                ("scheduled-market-trade-command", typeof(C3Gameplay.C3ScheduledMarketTradeCommand)),
                ("scheduled-production-command", typeof(C3Gameplay.C3ScheduledProductionCommand)),
                ("scheduled-research-command", typeof(C3Gameplay.C3ScheduledResearchCommand)),
                ("scheduled-resource-transfer", typeof(C3Gameplay.C3ScheduledResourceTransfer)),
                ("scheduled-squad-creation", typeof(C3Gameplay.C3ScheduledSquadCreation)));
            Saved(
                ("navigation-obstacle-owner-identity", typeof(C3Navigation.C3NavigationObstacleOwnerIdentity)),
                ("navigation-path-query-result", typeof(C3Navigation.C3NavigationPathQueryResult)),
                ("navigation-path-request", typeof(C3Navigation.C3NavigationPathRequest)),
                ("navigation-waypoint", typeof(C3Navigation.C3NavigationWaypoint)),
                ("navigation-waypoint-cursor", typeof(C3Navigation.C3NavigationWaypointCursor)),
                ("unit-navigation-traversal", typeof(C3Navigation.C3UnitNavigationTraversal)));
            Saved(
                ("building", typeof(C3Objects.C3Building)),
                ("environment", typeof(C3Objects.C3Environment)),
                ("market-rates", typeof(C3World.C3MarketRates)),
                ("player-match-state", typeof(C3World.C3PlayerMatchState)),
                ("research-host-state", typeof(C3World.C3ResearchHostState)),
                ("research-working", typeof(C3World.C3ResearchWorking)),
                ("resource-transfer-team", typeof(C3World.C3ResourceTransferTeam)),
                ("surrender-request", typeof(C3World.C3SurrenderRequest)));
            Saved(
                ("world-entity-identity", typeof(C3World.WorldEntityIdentity)),
                ("local-transform", typeof(Unity.Transforms.LocalTransform)),
                ("navigation-obstacle", typeof(C3Navigation.C3NavigationObstacle)),
                ("navigation-obstacle-cell", typeof(C3Navigation.C3NavigationObstacleCell)),
                ("world-entity-type", typeof(C3World.WorldEntityType)),
                ("world-content-reference", typeof(C3World.WorldContentReference)),
                ("world-entity-owner", typeof(C3World.WorldEntityOwner)),
                ("world-entity-selectable", typeof(C3World.WorldEntitySelectable)),
                ("player-resource-ledger", typeof(C3World.C3PlayerResourceLedger)));
            Saved(
                ("gameplay-definition-index", typeof(C3Gameplay.C3NationUnitIndex)),
                ("projectile-state", typeof(C3Gameplay.C3ProjectileState)),
                ("projectile-graph-runtime", typeof(C3Gameplay.C3ProjectileGraphRuntime)),
                ("simulation-clock", typeof(C3World.C3SimulationClock)),
                ("match-time", typeof(C3World.C3MatchElapsedTime)),
                ("match-sky", typeof(C3World.C3MatchSky)),
                ("authority-command-sequence", typeof(C3Gameplay.C3AuthorityCommandSequence)),
                ("world-entity-id-sequence", typeof(C3World.C3WorldEntityIdSequence)),
                ("gameplay-event-queue", typeof(C3Gameplay.C3GameplayEventQueue)),
                ("combat-work-queue-state", typeof(C3Gameplay.C3CombatWorkQueueState)));

            // Legacy types, once a release changes a saved type incompatibly:
            //   Saved(("health2", typeof(C3Health)));
            //   Legacy("health", typeof(C3HealthV0_15), typeof(C3Health), typeof(C3HealthV0_15Migration));

            // These requests can wait for a tick even after command intake
            // or scripts have changed a paused world.
            Saved(
                ("damage-request", typeof(C3Gameplay.C3DamageRequest)),
                ("mine-admission-request", typeof(C3Gameplay.C3MineAdmissionRequest)),
                ("transport-unload-request", typeof(C3Gameplay.C3TransportUnloadRequest)));

            // Drained within the tick that fills them; C3ServerReplicationSystem
            // drains the events last.
            Transients = Transient(
                ("combat-event", typeof(C3Gameplay.C3CombatEvent)),
                ("deferred-destruction", typeof(C3Gameplay.C3DeferredDestruction)),
                ("gameplay-event", typeof(C3Gameplay.C3GameplayEvent)),
                ("projectile-launch-request", typeof(C3Gameplay.C3ProjectileLaunchRequest)),
                ("kill-award-request", typeof(C3World.C3KillAwardRequest)),
                ("loss-request", typeof(C3World.C3LossRequest)),
                ("resource-delivery-request", typeof(C3World.C3ResourceDeliveryRequest)),
                ("weapon-debit-request", typeof(C3World.C3WeaponDebitRequest)));

            // What the server last replicated of each entity, and which
            // changes wait to go: a continued server's peers and recording
            // start over from its first snapshot.
            foreach ((string id, Type type) in new[]
                     {
                         ("replicated-combat-state", typeof(C3World.C3ReplicatedCombatState)),
                         ("replicated-ownership-state", typeof(C3World.C3ReplicatedOwnershipState)),
                         ("replicated-unit-activity-step", typeof(C3World.C3ReplicatedUnitActivityStep)),
                         ("replicated-unit-cargo-step", typeof(C3World.C3ReplicatedUnitCargoStep)),
                         ("replicated-projectile-state", typeof(C3World.C3ReplicatedProjectileState)),
                         ("surface-resource-replication", typeof(C3Gameplay.C3SurfaceResourceReplication)),
                         ("navigation-obstacle-replication", typeof(C3Navigation.C3NavigationObstacleReplication)),
                         ("activity-replication", typeof(C3World.C3ActivityReplication)),
                         ("cargo-replication", typeof(C3World.C3CargoReplication)),
                         ("combat-replication", typeof(C3World.C3CombatReplication)),
                         ("construction-replication", typeof(C3World.C3ConstructionReplication)),
                         ("diplomacy-replication", typeof(C3Gameplay.C3DiplomacyReplication)),
                         ("economy-replication", typeof(C3World.C3EconomyReplication)),
                         ("field-growth-replication", typeof(C3World.C3FieldGrowthReplication)),
                         ("market-replication", typeof(C3World.C3MarketReplication)),
                         ("ownership-replication", typeof(C3World.C3OwnershipReplication)),
                         ("production-replication", typeof(C3World.C3ProductionReplication)),
                         ("projectile-replication", typeof(C3World.C3ProjectileReplication)),
                         ("resource-replication", typeof(C3World.C3ResourceReplication))
                     })
                Rebuilt("the restore writes the mirrors from each entity's state (C3ServerReplicaTrackInstaller)",
                    id, type);
            Rebuilt("the obstacle system applies every obstacle again and clears it",
                "navigation-obstacle-dirty", typeof(C3Navigation.C3NavigationObstacleDirty));
            Rebuilt("the obstacle system applies every obstacle again and writes it",
                "navigation-obstacle-raster-anchor", typeof(C3Navigation.C3NavigationObstacleRasterAnchor));
            Rebuilt("a tag: a restored archetype simulates as the saved one did",
                "simulate", typeof(Unity.Entities.Simulate));
            var singletons = new HashSet<string>(StringComparer.Ordinal);
            RebuiltOnSingleton(singletons, "the research system's own map, resynced from each economy's revision",
                "research-stats-table", typeof(C3Gameplay.C3ResearchStatsTable));
            RebuiltOnSingleton(singletons, "the match rules, written from the snapshot's (C3RuleComponents)",
                "capture-policy", typeof(C3World.C3CapturePolicy));
            RebuiltOnSingleton(singletons, "the match rules, written from the snapshot's (C3RuleComponents)",
                "elimination-rule", typeof(C3World.C3EliminationRule));
            RebuiltOnSingleton(singletons, "the match rules, written from the snapshot's (C3RuleComponents)",
                "peace-period", typeof(C3World.C3PeacePeriod));
            RebuiltOnSingleton(singletons, "the match rules, written from the snapshot's (C3RuleComponents)",
                "resource-transfer-policy", typeof(C3World.C3ResourceTransferPolicy));
            RebuiltOnSingleton(singletons, "the match rules, written from the snapshot's (C3RuleComponents)",
                "shortage-odds", typeof(C3World.C3ShortageOdds));
            RebuiltOnSingleton(singletons, "the limit kept with the checkpoint's rules (C3Rules)",
                "world-limits", typeof(C3World.C3WorldLimits));
            RebuiltOnSingleton(singletons, "the match rules, written from the snapshot's (C3RuleComponents)",
                "match-rule-set", typeof(C3World.C3MatchRuleSet));
            RebuiltOnSingleton(singletons, "the world file's territory",
                "combat-territory-grid", typeof(C3World.C3CombatTerritoryGrid));
            SingletonTypes = singletons;
            Add(C3SnapshotTypeKind.Stripped, "the obstacle system applies every obstacle again",
                "C3Navigation.C3NavigationObstacleApplied");
            Add(C3SnapshotTypeKind.Stripped, "the unit system adds it back and a restored mover's stall count restarts",
                "C3Gameplay.C3NavigationTerrainStall");
            Add(C3SnapshotTypeKind.Stripped, "an editor move gives it back within the move",
                "C3World.C3MovedInPlace");
            Add(C3SnapshotTypeKind.World, "built from the world file's terrain and genesis obstacles",
                "C3Navigation.C3NavigationMap", "C3Navigation.C3NavigationTopologyRuntime",
                "C3Gameplay.C3CombatTerrain");
            Add(C3SnapshotTypeKind.World, "built from the install's catalogs",
                "C3Gameplay.C3NationUnitCatalogReference");
            Add(C3SnapshotTypeKind.Session, "connections, their packets and replies",
                "C3World.C3ConnectionPlayer", "C3World.C3InboundNetworkPacket", "C3World.C3MultiplayerMatch",
                "C3World.C3NetworkAwaitingBootstrap", "C3World.C3NetworkBootstrapSendState", "C3World.C3NetworkByte",
                "C3World.C3NetworkConnection", "C3World.C3NetworkLiveReplication",
                "C3World.C3NetworkNeedsEntitySnapshot",
                "C3World.C3OutboundNetworkPacket", "C3World.C3EconomyCommandResult",
                "C3World.C3PreJoinConnection", "C3World.C3SpectatorConnection");
            Add(C3SnapshotTypeKind.Session, "measurement counters",
                "C3Navigation.C3NavigationPathBatchMetrics");
            Add(C3SnapshotTypeKind.Session, "the snapshot's own bookkeeping", "C3World.C3WorldSnapshotBaseline");
            Add(C3SnapshotTypeKind.Stripped, "which obstacles the session published",
                "C3Replication.C3PublishedNavigationObstacle");
            Add(C3SnapshotTypeKind.Session, "pause and speed, which the continued match's loading and host own",
                "C3World.C3MatchTime");
            Add(C3SnapshotTypeKind.Session, "the session's simulation options", "C3Gameplay.C3SimulationOptions");
            Add(C3SnapshotTypeKind.Session, "destroyed entities awaiting their session's cleanup",
                "Unity.Entities.CleanupEntity");
            Add(C3SnapshotTypeKind.Session, "the ECS runtime's own entities",
                "Unity.Entities.SystemInstance", "Unity.Entities.HideInHierarchy", "Unity.Entities.WorldTime",
                "Unity.Entities.WorldTimeQueue", "Unity.Scenes.SceneSectionStreamingData",
                "Unity.Scenes.SceneSystemData", "Unity.Scenes.WeakAssetReferenceLoadingData");
            Add(C3SnapshotTypeKind.Client, "a client's replica and presentation",
                "C3Gameplay.C3MineOccupantType",
                "C3Gameplay.C3ProductionReplicaEntry", "C3Gameplay.C3ProductionReplicaState",
                "C3Gameplay.C3ReplicaExplosiveDeath", "C3Gameplay.C3TransportBoarding", "C3World.C3CommandRejection", "C3World.C3SquadCommandResult",
                "C3World.C3Notification", "C3World.C3LocalPlayer",
                "C3World.C3LocalPlayerResourceState", "C3World.C3MarketReplicaState",
                "C3World.C3ReplicaBootstrapReady", "C3World.C3ReplicaProductionExitBirth", "C3World.C3ReplicaOutOfInterest",
                "C3World.C3ActivitySamplingActive", "C3World.C3ClientEventTrackState", "C3World.C3ClientFogRevealed",
                "C3World.C3ClientEditedFog", "C3World.C3ClientMatchDecided",
                "C3World.C3ClientReplicationState", "C3World.C3CombatPresentationCue",
                "C3World.C3MovementKeyElement", "C3World.C3MovementPathPoint", "C3World.C3MovementSample",
                "C3World.C3MovementSamplingActive", "C3World.C3NetworkPose", "C3World.C3ProjectileFlightSample",
                "C3World.C3ReplicaClock", "C3World.C3ReplicaCombat", "C3World.C3ReplicaProjectile", "C3World.C3ReplicatedCollisionShape",
                "C3World.C3UnitActivityHistoryElement", "C3World.C3VisualEvent",
                "C3World.C3ReplicatedEvent", "C3World.C3ShipUnderConstruction");
        }

        // Every type listed by name, for the completeness test.
        public IEnumerable<string> Listed => Types.Keys;

        // Every saved and legacy type with its storage id, for the snapshot layouts.
        public IEnumerable<(string Id, string Type)> SavedTypes
        {
            get
            {
                foreach (var (name, entry) in Types)
                {
                    if (entry.Kind is C3SnapshotTypeKind.Saved or C3SnapshotTypeKind.Legacy)
                        yield return (IdsByType[name], name);
                }
            }
        }

        public string StorageId(string type) =>
            StorageIdOf(type) ?? throw new InvalidOperationException($"{type} has no snapshot storage id.");

        public string? StorageIdOf(string type) => IdsByType.TryGetValue(type, out string id) ? id : null;

        // The type a storage id names in this build, or null.
        public string? TypeOf(string id) => TypesById.TryGetValue(id, out string type) ? type : null;

        public IReadOnlyList<C3SnapshotLegacyType> Legacies => LegacyTypes;

        // The buffers a capture requires empty (C3SnapshotTypeKind.Transient).
        public IReadOnlyList<Type> TransientTypes => Transients;

        // Server systems that hold containers across updates but nothing a
        // continued match needs, with why. A system with state of its own
        // saves it as a section (IC3SnapshotSection); C3WorldSnapshotTests
        // fails on any other system with containers.
        public static readonly IReadOnlyDictionary<string, string> DerivedSystems = new Dictionary<string, string>
        {
            ["C3Bot.C3BotSystem"] =
                "the seats' scripts, started again from the roster; what a bot keeps is its saved bot state",
            ["C3Gameplay.C3AuthorityCommandExecutionSystem"] =
                "per-update command work; its entity index rebuilds from the entities",
            ["C3World.C3AuthorityCommandReceiverSystem"] = "per-update receive buffers",
            ["C3Gameplay.C3CorpseDespawnSystem"] = "per-update list of corpses due",
            ["C3Gameplay.C3CombatCaptureSystem"] = "per-update capture candidates",
            ["C3Gameplay.C3CombatDamageResolutionSystem"] = "per-update damage requests",
            ["C3Gameplay.C3CombatReleaseSystem"] =
                "per-update release work; its research mirror follows the research system",
            ["C3Gameplay.C3ConstructionPlacementSystem"] =
                "per-update placement work; its indices rebuild from entity order versions",
            ["C3Gameplay.C3ConstructionSystem"] = "per-update builder contributions and work-point reservations; its lookups rebuild",
            ["C3Gameplay.C3LifeSystem"] = "per-update dying and corpse lists",
            ["C3Gameplay.C3MillSeedingSystem"] = "per-update seeding; its resource index rebuilds",
            ["C3Gameplay.C3MineSystem"] = "per-update income sums; its lookups rebuild",
            ["C3Gameplay.C3ResearchSystem"] = "its stats mirror resyncs from each economy's revision",
            ["C3Gameplay.C3ResourceDeliveryIndexSystem"] = "its delivery index rebuilds from the buildings on the first update",
            ["C3Gameplay.C3SurfaceGatherDecisionSystem"] = "per-update worker lists, contention counts and food-damage snapshot",
            ["C3Gameplay.C3SurfaceResourceIndexSystem"] = "its resource ID index rebuilds from entity membership on the first read",
            ["C3Gameplay.C3UnitCollisionSystem"] =
                "its grid and scan history rebuild from the units on the first update",
            ["C3Gameplay.C3UnitSystem"] = "queues drained within each update",
            ["C3Gameplay.C3VisionSystem"] =
                "stamps and placements rebuild from the units, as Rebuild does; the leave hold only delays " +
                "interest for joined clients, and a continued server's clients join fresh",
            ["C3Navigation.C3NavigationObstacleSystem"] = "applies every obstacle again on its first update",
            ["C3Navigation.C3NavigationPathSystem"] =
                "a batch in flight; its requests stay enabled and the next batch solves them again",
            ["C3World.C3PlayerEconomies"] = "the snapshot saves every economy with its own codec",
            ["C3World.C3MissionRuntimeSystem"] =
                "its living-unit lookup rebuilds for each script call; mission progression is saved by the script state section",
            ["C3World.C3TerrainEdits"] =
                "the editor's terrain changes, which the captured world keeps and the edited map saves (C3MapFiles.Edited)",
            ["C3World.C3NetworkTransportSystem"] = "the session's peers and packets",
            ["C3Replication.C3ServerContentStreamingSystem"] = "the session's joiners",
            ["C3Replication.C3ServerEconomyReplicationSystem"] = "what the session's peers were sent",
            ["C3Replication.C3ServerMarketReplicationSystem"] = "what the session's peers were sent",
            ["C3Replication.C3ServerDiplomacyReplicationSystem"] = "what the session's peers were sent",
            ["C3Replication.C3ServerStatisticsReplicationSystem"] = "what the session's peers were sent; the statistics themselves are in each economy",
            ["C3Replication.C3ServerReplicationSystem"] =
                "what the session's peers were sent; a continued server's clients join fresh",
            ["C3World.C3SpectatorStreamServerSystem"] =
                "the session's spectators and their pacing; a continued server's spectators join fresh",
            ["C3World.C3UnjoinedConnectionTimeoutSystem"] = "the session's connections",
            ["C3World.C3PreJoinServerSystem"] = "the session's connections",
            ["C3World.C3AbsenceTimeoutSystem"] = "the session's players; a continued match restarts their absence",
            ["C3World.C3WorldCatalogSystem"] = "built from the install's catalogs and the world file's name catalog"
        };

        // Each type's kind once resolved: a pure function of the listing and TypeManager.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<TypeIndex, C3SnapshotTypeKind> Kinds =
            new();

        public C3SnapshotTypeKind Kind(TypeIndex type) => Kinds.GetOrAdd(type, Resolve);

        private C3SnapshotTypeKind Resolve(TypeIndex type)
        {
            Type? managed = TypeManager.GetType(type);
            string name = managed?.FullName ?? TypeManager.GetTypeInfo(type).DebugTypeName.ToString();
            if (Types.TryGetValue(name, out var entry)) return entry.Kind;
            if (name.EndsWith("EntityCommandBufferSystem+Singleton", StringComparison.Ordinal))
                return C3SnapshotTypeKind.Session;
            if (managed != null && IsClient(managed)) return C3SnapshotTypeKind.Client;
            throw new InvalidOperationException(
                $"A world snapshot has no rule for {name}; list it in C3WorldSnapshotTypes.");
        }

        public bool IsListed(Type type) =>
            Types.ContainsKey(type.FullName ?? string.Empty) || IsClient(type);

        private static bool IsClient(Type type)
        {
            string assembly = type.Assembly.GetName().Name;
            if (Array.IndexOf(ClientAssemblies, assembly) >= 0) return true;
            if (assembly != "Assembly-CSharp") return false;
            foreach (string prefix in ClientNamespaces)
            {
                if (type.FullName?.StartsWith(prefix, StringComparison.Ordinal) == true) return true;
            }

            return false;
        }

        private void Saved(params (string Id, Type Type)[] types)
        {
            foreach ((string id, Type type) in types) Stored(C3SnapshotTypeKind.Saved, string.Empty, id, type);
        }

        private Type[] Transient(params (string Id, Type Type)[] types)
        {
            foreach ((string id, Type type) in types)
                Stored(C3SnapshotTypeKind.Transient, "drained within a tick", id, type);
            return Array.ConvertAll(types, entry => entry.Type);
        }

        private void Legacy(string id, Type type, Type target, Type migration)
        {
            string name = target.FullName!;
            if (!Types.TryGetValue(name, out var entry) || entry.Kind != C3SnapshotTypeKind.Saved)
            {
                throw new ArgumentException($"{type.FullName} cannot migrate into {name}.");
            }

            Stored(C3SnapshotTypeKind.Legacy, "an older class, converted by " + migration.FullName, id, type);
            LegacyTypes.Add(new C3SnapshotLegacyType(id, type, target, migration));
        }

        private void Rebuilt(string reason, string id, Type type) =>
            Stored(C3SnapshotTypeKind.Rebuilt, reason, id, type);

        private void RebuiltOnSingleton(HashSet<string> singletons, string reason, string id, Type type)
        {
            Rebuilt(reason, id, type);
            singletons.Add(type.FullName!);
        }

        public bool OnSingleton(TypeIndex type) =>
            TypeManager.GetType(type) is { } managed && SingletonTypes.Contains(managed.FullName!);

        // By type, so renaming the C# type renames its entry and keeps its id.
        private void Stored(C3SnapshotTypeKind kind, string reason, string id, Type entry)
        {
            string type = entry.FullName!;
            if (!System.Text.RegularExpressions.Regex.IsMatch(id, "^[a-z0-9]+(-[a-z0-9]+)*$"))
                throw new ArgumentException($"The storage id {id} is not lowercase words joined by dashes.");
            Add(kind, reason, type);
            IdsByType.Add(type, id);
            TypesById.Add(id, type);
        }

        private void Add(C3SnapshotTypeKind kind, string reason, params string[] names)
        {
            foreach (string name in names) Types.Add(name, (kind, reason));
        }
    }
}
