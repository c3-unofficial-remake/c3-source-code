// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Navigation;
using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;
using Unity.Transforms;

namespace C3Gameplay
{
    internal enum C3AuthorityCommandKind : byte
    {
        Move,
        Attack,
        Gather,
        Construction,
        Production,
        Research,
        CancelConstruction,
        DeleteEntities,
        CreateSquad,
        ResourceTransfer,
        MarketTrade
    }

    // Every accepted command carries this header. Payload components below
    // contain only the fields owned by their command kind; where the outcome
    // goes is the dispatcher's, so no handler holds it.
    internal struct C3ScheduledCommand : IComponentData
    {
        public ulong Tick;
        public ulong Sequence;
        public C3AuthorityCommandKind Kind;
        public C3ReplyAddress Reply;
    }

    // What a handler made of one scheduled command. The dispatcher sends it
    // to the command's reply address; a handler never sends.
    internal readonly struct C3AuthorityCommandOutcome
    {
        private C3AuthorityCommandOutcome(bool economy, C3EconomyBlockReason reason,
            C3ConstructionPlacementResult placement, bool squad, ulong officer, C3SquadCreationResult squadResult,
            ulong squadId = 0, ulong[]? squadMembers = null)
        {
            IsEconomy = economy;
            Reason = reason;
            Placement = placement;
            IsSquad = squad;
            Officer = officer;
            SquadResult = squadResult;
            SquadId = squadId;
            SquadMembers = squadMembers;
        }

        public static C3AuthorityCommandOutcome None => default;

        public bool IsEconomy { get; }
        public C3EconomyBlockReason Reason { get; }
        public C3ConstructionPlacementResult Placement { get; }
        public bool IsSquad { get; }
        public ulong Officer { get; }
        public C3SquadCreationResult SquadResult { get; }
        public ulong SquadId { get; }
        public ulong[]? SquadMembers { get; }

        public static C3AuthorityCommandOutcome Economy(C3EconomyBlockReason reason,
            C3ConstructionPlacementResult placement = C3ConstructionPlacementResult.Valid) =>
            new(true, reason, placement, false, 0, default);

        public static C3AuthorityCommandOutcome Squad(ulong officer, C3SquadCreationResult result,
            ulong squadId = 0, ulong[]? members = null) =>
            new(false, default, C3ConstructionPlacementResult.Valid, true, officer, result, squadId, members);
    }

    internal struct C3ScheduledFormationMoveCommand : IComponentData
    {
        public uint PlayerSlot;
        public float2 TargetPosition;
        public float2 TargetDirection;
        public C3OrderQueueMode QueueMode;
        public bool AttackMove;
        public bool AttackPoint;
        public bool Patrol;
        public int FormationDefinitionId;
        public bool CenterOnFirstRow;
        public bool OnPoint;
        public bool KeepFacing;
        public float2 LoosePosition;
        public float2 LooseFacing;
    }

    [InternalBufferCapacity(16)]
    internal struct C3FormationMoveMember : IBufferElementData
    {
        public ulong EntityId;
    }

    // One world-local sequence orders commands accepted during the same tick.
    // The execution system creates it; the network receiver advances it while
    // creating transient command entities.
    internal struct C3AuthorityCommandSequence : IComponentData
    {
        public ulong Next;
    }

    internal static class C3ScheduledCommands
    {
        public static bool HasUniqueMembers(IReadOnlyList<WorldEntityId>? entityIds,
            WorldEntityId disallowed = default)
        {
            if (entityIds == null || entityIds.Count == 0) return false;
            HashSet<ulong> unique = new(entityIds.Count);
            for (int index = 0; index < entityIds.Count; index++)
            {
                WorldEntityId id = entityIds[index];
                if (!id.IsValid || id == disallowed || !unique.Add(id.Value)) return false;
            }
            return true;
        }

        public static Entity Enqueue<TPayload>(
            EntityManager entities,
            ulong tick,
            ref C3AuthorityCommandSequence sequence,
            C3AuthorityCommandKind kind,
            in TPayload payload,
            string? name = null,
            C3ReplyAddress reply = default) where TPayload : unmanaged, IComponentData
        {
            if (sequence.Next == ulong.MaxValue)
                throw new InvalidOperationException("The authority command sequence space is exhausted.");
            Entity entity = entities.CreateEntity(typeof(C3ScheduledCommand), typeof(TPayload));
            entities.SetComponentData(entity, payload);
            entities.SetComponentData(entity, new C3ScheduledCommand
            {
                Tick = tick, Sequence = sequence.Next++, Kind = kind, Reply = reply
            });
            if (name != null) entities.SetName(entity, name);
            return entity;
        }

        public static Entity Enqueue<TPayload, TMember>(
            EntityManager entities,
            ulong tick,
            ref C3AuthorityCommandSequence sequence,
            C3AuthorityCommandKind kind,
            in TPayload payload,
            IReadOnlyList<WorldEntityId> entityIds,
            Func<ulong, TMember> member,
            string? name = null,
            C3ReplyAddress reply = default)
            where TPayload : unmanaged, IComponentData
            where TMember : unmanaged, IBufferElementData
        {
            Entity entity = Enqueue(entities, tick, ref sequence, kind, in payload, name, reply);
            DynamicBuffer<TMember> buffer = entities.AddBuffer<TMember>(entity);
            for (int index = 0; index < entityIds.Count; index++)
                buffer.Add(member(entityIds[index].Value));
            return entity;
        }
    }

    internal static class C3AuthorityFormationMoveIngress
    {
        public static bool TryEnqueue(
            EntityManager entityManager,
            uint playerSlot,
            IReadOnlyList<WorldEntityId> entityIds,
            float2 targetPosition,
            float2 targetDirection,
            ulong tick,
            ref C3AuthorityCommandSequence sequence,
            C3OrderQueueMode queueMode = C3OrderQueueMode.Replace,
            bool attackMove = false,
            bool attackPoint = false,
            int formationDefinitionId = 0,
            bool patrol = false,
            bool centerOnFirstRow = false,
            bool onPoint = false,
            bool keepFacing = false,
            float2 loosePosition = default,
            float2 looseFacing = default)
        {
            if (patrol)
            {
                using EntityQuery rules = entityManager.CreateEntityQuery(ComponentType.ReadOnly<C3MatchRuleSet>());
                if (rules.IsEmpty || !rules.GetSingleton<C3MatchRuleSet>().Rules.Patrol) return false;
            }
            if (formationDefinitionId < 0 ||
                !math.all(math.isfinite(targetPosition)) ||
                !math.all(math.isfinite(targetDirection)) ||
                !C3ScheduledCommands.HasUniqueMembers(entityIds))
            {
                return false;
            }

            C3ScheduledCommands.Enqueue(
                entityManager,
                tick,
                ref sequence,
                C3AuthorityCommandKind.Move,
                new C3ScheduledFormationMoveCommand
                {
                    PlayerSlot = playerSlot,
                    TargetPosition = targetPosition,
                    TargetDirection = math.normalizesafe(targetDirection),
                    QueueMode = queueMode,
                    AttackMove = attackMove,
                    AttackPoint = attackPoint,
                    Patrol = patrol,
                    FormationDefinitionId = formationDefinitionId,
                    CenterOnFirstRow = centerOnFirstRow,
                    OnPoint = onPoint,
                    KeepFacing = keepFacing,
                    LoosePosition = loosePosition,
                    LooseFacing = looseFacing
                },
                entityIds,
                id => new C3FormationMoveMember { EntityId = id },
                "C3 Formation Move");
            return true;
        }
    }

    internal static class C3AuthorityCommandQueue
    {
        public static bool TryEnqueueFormation(
            EntityManager entityManager,
            uint playerSlot,
            IReadOnlyList<WorldEntityId> entityIds,
            float2 targetPosition,
            float2 targetDirection,
            ulong tick,
            bool attackMove = false,
            bool attackPoint = false)
        {
            using EntityQuery sequences = entityManager.CreateEntityQuery(
                ComponentType.ReadWrite<C3AuthorityCommandSequence>());
            if (sequences.CalculateEntityCount() != 1)
            {
                return false;
            }

            Entity sequenceEntity = sequences.GetSingletonEntity();
            C3AuthorityCommandSequence sequence = entityManager
                .GetComponentData<C3AuthorityCommandSequence>(sequenceEntity);
            bool accepted = C3AuthorityFormationMoveIngress.TryEnqueue(
                entityManager,
                playerSlot,
                entityIds,
                targetPosition,
                targetDirection,
                tick,
                ref sequence,
                attackMove: attackMove,
                attackPoint: attackPoint);
            if (accepted)
            {
                entityManager.SetComponentData(sequenceEntity, sequence);
            }

            return accepted;
        }
    }

    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup), OrderFirst = true)]
    [UpdateBefore(typeof(C3UnitSimulationGroup))]
    public partial class C3AuthorityCommandExecutionSystem :
        SystemBase
    {
        private static readonly ProfilerMarker ExecuteCommandsMarker =
            new("C3.Commands.ExecuteAuthorityCommands");
        private static readonly ProfilerMarker SynchronizeEntityIndexMarker =
            new("C3.Commands.SynchronizeEntityIndex");
        private static readonly ProfilerMarker ConsumeCommandsMarker =
            new("C3.Commands.ConsumeCommands");
        private static ProfilerCounterValue<int> ExecutedMoveCommandCount =
            Counter("C3 Formation Move Commands Executed");
        private static ProfilerCounterValue<int> AppliedMoveCommandCount =
            Counter("C3 Formation Move Members Applied");
        private static ProfilerCounterValue<int> InvalidMoveRecipientCount =
            Counter("C3 Formation Move Commands Rejected Invalid Recipient");
        private static ProfilerCounterValue<int> InvalidAttackRecipientCount =
            Counter("C3 Attack Commands Rejected Invalid Recipient");
        private static ProfilerCounterValue<int> InvalidGatherRecipientCount =
            Counter("C3 Gather Commands Rejected Invalid Recipient");

        private readonly C3WorldEntityLookup entitiesById = new();
        private readonly List<C3FormationMemberSnapshot> memberSnapshots = new();
        private readonly List<Entity> memberEntities = new();
        private readonly List<Entity> deletedWalls = new();
        private readonly List<Entity> validatedFormationMembers = new();
        private readonly List<C3MineAdmissionCandidate> mineCandidates = new();
        private readonly List<C3ReadyAuthorityCommand> ready = new();
        private EntityQuery scheduledCommands;
        private EntityQuery formationMoveRecipients;
        private EntityQuery targets;
        private EntityQuery boardedSquadUnits;
        private EntityQuery definitionCatalogs;
        private EntityQuery navigationMaps;
        private EntityQuery diplomacyMasks;
        private EntityQuery captureOutboxes;
        private C3FormationCatalog formations;
        private C3DiplomacySnapshot diplomacy;

        protected override void OnCreate()
        {
            diplomacyMasks = GetEntityQuery(ComponentType.ReadOnly<C3DiplomacyMask>());
            Entity sequenceEntity = EntityManager.CreateEntity(
                typeof(C3AuthorityCommandSequence));
            EntityManager.SetComponentData(
                sequenceEntity,
                new C3AuthorityCommandSequence { Next = 1 });
            EntityManager.SetName(sequenceEntity, "C3 Authority Command Sequence");
            scheduledCommands = GetEntityQuery(ComponentType.ReadOnly<C3ScheduledCommand>());
            formationMoveRecipients = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, WorldEntityOwner,
                    C3UnitOrderRevision,
                    C3NationUnitIndex,
                    LocalTransform, C3Unit>()
                .WithAll<C3UnitNavigationTraversal>()
                .WithAll<C3NavigationGoal>()
                .WithAll<C3UnitOrder>()
                .WithOptions(EntityQueryOptions.IgnoreComponentEnabledState)
                .Build(this);
            targets = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<WorldEntityIdentity, LocalTransform>()
                .Build(this);
            boardedSquadUnits = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3SquadRuntime, C3LifeState>()
                .WithAny<C3Interior, C3TransportCorridor>()
                .Build(this);
            definitionCatalogs = GetEntityQuery(
                ComponentType.ReadOnly<C3NationUnitCatalogReference>());
            navigationMaps = GetEntityQuery(
                ComponentType.ReadOnly<C3NavigationMap>());
            captureOutboxes = GetEntityQuery(
                ComponentType.ReadOnly<C3CombatWorkQueueState>(),
                ComponentType.ReadOnly<C3CaptureRequest>());
        }

        protected override void OnDestroy()
        {
            entitiesById.Dispose();
            memberSnapshots.Clear();
            memberEntities.Clear();
            validatedFormationMembers.Clear();
            mineCandidates.Clear();
        }

        protected override void OnUpdate()
        {
            diplomacy = diplomacyMasks.IsEmpty
                ? default
                : new C3DiplomacySnapshot(EntityManager.GetBuffer<C3DiplomacyMask>(
                    diplomacyMasks.GetSingletonEntity(), true));
            ulong currentTick = CurrentTick();
            using NativeArray<Entity> pending =
                scheduledCommands.ToEntityArray(Allocator.Temp);
            ready.Clear();
            bool needsSquadSnapshot = false;
            foreach (Entity commandEntity in pending)
            {
                C3ScheduledCommand command = EntityManager
                    .GetComponentData<C3ScheduledCommand>(commandEntity);
                if (everyCommandDue || command.Tick <= currentTick)
                {
                    ready.Add(new C3ReadyAuthorityCommand(commandEntity, command));
                    needsSquadSnapshot |= command.Kind != C3AuthorityCommandKind.Construction;
                }
            }

            C3TransportSystem? transports = World.GetExistingSystemManaged<C3TransportSystem>();
            bool landed = transports != null && transports.LandedSquads.Count != 0;
            needsSquadSnapshot |= landed;
            if (ready.Count == 0 && !landed)
            {
                // Populate the lookup on the first tick; afterwards only ticks
                // that execute commands read it, so they synchronize it. Battles
                // change unit membership on most ticks.
                if (!entitiesById.IsInitialized)
                    using (SynchronizeEntityIndexMarker.Auto())
                        SynchronizeEntityIndex();
                return;
            }

            if (C3WorldCatalogAccess.TryGet(EntityManager, out C3WorldCatalogs? content))
            {
                formations = content.Formations;
            }

            // Command execution must not disappear in a non-combat world.
            // Combat work-queue marking is optional and is ignored when the
            // world has no combat bootstrap entity.
            using (ExecuteCommandsMarker.Auto())
            {
                using (SynchronizeEntityIndexMarker.Auto())
                {
                    SynchronizeEntityIndex();
                    if (needsSquadSnapshot) SnapshotSquads();
                }
                ready.Sort(C3ReadyAuthorityCommandComparer.Instance);
                using EntityCommandBuffer consumed = new(Allocator.Temp);
                for (int index = 0; index < ready.Count; index++)
                {
                    C3ReadyAuthorityCommand candidate = ready[index];
                    // Ingress schedules accepted commands for the next
                    // tick. Only due headers reach dispatch, in authority sequence
                    // order across all kinds, with the existing entity tie-breaker.
                    C3AuthorityCommandOutcome outcome = C3AuthorityCommandOutcome.None;
                    bool economy = false;
                    try
                    {
                        if (!Handles(candidate.Header.Kind))
                            throw new InvalidOperationException(
                                $"Unknown authority command kind: {candidate.Header.Kind}.");
                        C3AuthorityCommandHandler handler = Handlers[(int)candidate.Header.Kind];
                        economy = handler.Economy;
                        outcome = handler.Execute(this, candidate, currentTick, consumed);
                        Reply(candidate.Header.Reply, outcome, currentTick);
                    }
                    catch (Exception exception)
                    {
                        // A command that throws, or whose reply throws, is
                        // dropped, or it would run again every tick and hold
                        // back every command after it. An economy command
                        // still settles its sender's prediction if it can.
                        UnityEngine.Debug.LogError(
                            $"Authority command {candidate.Header.Sequence} ({candidate.Header.Kind}) failed at tick {currentTick} and is dropped: {exception}");
                        if (economy && !outcome.IsEconomy)
                        {
                            try
                            {
                                Reply(candidate.Header.Reply,
                                    C3AuthorityCommandOutcome.Economy(C3EconomyBlockReason.Rejected), currentTick);
                            }
                            catch (Exception replyError)
                            {
                                UnityEngine.Debug.LogError(
                                    $"Authority command {candidate.Header.Sequence} could not reply its refusal: {replyError}");
                            }
                        }
                    }
                    finally
                    {
                        consumed.DestroyEntity(candidate.Entity);
                    }
                }

                if (transports != null)
                {
                    FollowBoardedSquads(transports);
                    RegroupLandedSquads(transports);
                }

                using (ConsumeCommandsMarker.Auto())
                {
                    consumed.Playback(EntityManager);
                }
            }
        }

        private delegate C3AuthorityCommandOutcome ExecuteCommand(C3AuthorityCommandExecutionSystem system,
            C3ReadyAuthorityCommand command, ulong currentTick, EntityCommandBuffer consumed);

        // One handler per authority command kind. Economy marks a kind whose
        // every scheduled command owes its sender exactly one economy reply.
        private readonly struct C3AuthorityCommandHandler
        {
            public C3AuthorityCommandHandler(bool economy, ExecuteCommand execute)
            {
                Economy = economy;
                Execute = execute;
            }

            public bool Economy { get; }
            public ExecuteCommand Execute { get; }
        }

        private static readonly C3AuthorityCommandHandler[] Handlers = Table(
            (C3AuthorityCommandKind.Move, new C3AuthorityCommandHandler(false, (s, c, _, _) => s.ExecuteMove(c.Entity, c.Header.Sequence))),
            (C3AuthorityCommandKind.Attack, new C3AuthorityCommandHandler(false, (s, c, _, consumed) =>
                s.ExecuteAttack(c.Entity, c.Header.Tick, consumed))),
            (C3AuthorityCommandKind.Gather, new C3AuthorityCommandHandler(false, (s, c, _, _) => s.ExecuteGather(c.Entity))),
            (C3AuthorityCommandKind.Construction, new C3AuthorityCommandHandler(true, (s, c, tick, _) =>
                s.ExecuteConstruction(c.Entity, c.Header.Tick))),
            (C3AuthorityCommandKind.Production, new C3AuthorityCommandHandler(true, (s, c, tick, _) => s.ExecuteProduction(c.Entity, tick))),
            (C3AuthorityCommandKind.Research, new C3AuthorityCommandHandler(true, (s, c, tick, _) => s.ExecuteResearch(c.Entity, tick))),
            (C3AuthorityCommandKind.CancelConstruction, new C3AuthorityCommandHandler(true, (s, c, tick, _) =>
                s.ExecuteCancelConstruction(c.Entity, tick))),
            (C3AuthorityCommandKind.DeleteEntities, new C3AuthorityCommandHandler(false, (s, c, tick, _) =>
                s.ExecuteDeleteEntities(c.Entity, tick))),
            (C3AuthorityCommandKind.CreateSquad, new C3AuthorityCommandHandler(false, (s, c, _, _) =>
                s.ExecuteSquadCreation(c.Entity, c.Header.Sequence))),
            (C3AuthorityCommandKind.ResourceTransfer, new C3AuthorityCommandHandler(true, (s, c, tick, _) =>
                s.ExecuteResourceTransfer(c.Entity, tick))),
            (C3AuthorityCommandKind.MarketTrade, new C3AuthorityCommandHandler(true, (s, c, tick, _) => s.ExecuteMarketTrade(c.Entity, tick))));

        // A dense table by kind; a kind listed twice fails at load.
        private static C3AuthorityCommandHandler[] Table(
            params (C3AuthorityCommandKind Kind, C3AuthorityCommandHandler Handler)[] entries)
        {
            C3AuthorityCommandHandler[] table =
                new C3AuthorityCommandHandler[Enum.GetValues(typeof(C3AuthorityCommandKind)).Length];
            foreach ((C3AuthorityCommandKind kind, C3AuthorityCommandHandler handler) in entries)
            {
                if (table[(int)kind].Execute != null)
                    throw new InvalidOperationException($"The authority command kind {kind} has two handlers.");
                table[(int)kind] = handler;
            }

            return table;
        }

        internal static bool Handles(C3AuthorityCommandKind kind) =>
            (int)kind < Handlers.Length && Handlers[(int)kind].Execute != null;

        internal static bool OwesEconomyReply(C3AuthorityCommandKind kind) => Handlers[(int)kind].Economy;

        // A pause stops progression, never commands (C3ServerPausedLoadingSystem):
        // every command received runs at once, in authority order as in a
        // tick, and what it sets (orders, queues, sites, the resources they
        // charge or refund) waits there as it is until the match runs.
        // Returns whether any ran.
        internal bool ExecuteWhilePaused()
        {
            if (scheduledCommands.IsEmpty) return false;
            everyCommandDue = true;
            try
            {
                Update();
            }
            finally
            {
                everyCommandDue = false;
            }

            return true;
        }

        private bool everyCommandDue;

        private C3AuthorityCommandOutcome ExecuteMove(Entity commandEntity, ulong sequence)
        {
            var command = EntityManager.GetComponentData<C3ScheduledFormationMoveCommand>(commandEntity);
            DynamicBuffer<C3FormationMoveMember> members = EntityManager.GetBuffer<C3FormationMoveMember>(commandEntity);
            foreach (C3FormationMoveMember member in members) NoteCommanded(member.EntityId);
            if (!command.AttackPoint || command.FormationDefinitionId != 0)
            {
                ExecuteFormationMove(command, members, sequence);
                return C3AuthorityCommandOutcome.None;
            }
            if (!TryExecuteAttackPoint(command, members))
            {
                InvalidMoveRecipientCount.Value++;
                return C3AuthorityCommandOutcome.None;
            }
            ExecutedMoveCommandCount.Value++;
            AppliedMoveCommandCount.Value += memberEntities.Count;
            return C3AuthorityCommandOutcome.None;
        }

        private C3AuthorityCommandOutcome ExecuteAttack(Entity commandEntity, ulong commandTick,
            EntityCommandBuffer consumed)
        {
            var command = EntityManager.GetComponentData<C3ScheduledAttackCommand>(commandEntity);
            DynamicBuffer<C3AttackCommandMember> members = EntityManager.GetBuffer<C3AttackCommandMember>(commandEntity);
            if (command.Kind is not (C3CombatEntityCommandKind.Board or C3CombatEntityCommandKind.FillSquad or
                C3CombatEntityCommandKind.DisbandSquad))
                foreach (C3AttackCommandMember member in members) NoteCommanded(member.EntityId);
            switch (command.Kind)
            {
                case C3CombatEntityCommandKind.HoldPosition:
                case C3CombatEntityCommandKind.ReleasePosition:
                case C3CombatEntityCommandKind.EnableAttack:
                case C3CombatEntityCommandKind.DisableAttack:
                case C3CombatEntityCommandKind.CancelGuard:
                    SetCombatState(command, members);
                    break;
                case C3CombatEntityCommandKind.Board:
                    ExecuteBoard(command, members, consumed);
                    break;
                case C3CombatEntityCommandKind.Stop:
                    StopUnits(command, members);
                    break;
                case C3CombatEntityCommandKind.FillSquad:
                    FillSquads(command, members);
                    break;
                case C3CombatEntityCommandKind.DisbandSquad:
                    return DisbandSquads(command, members);
                case C3CombatEntityCommandKind.Capture:
                    ExecuteCapture(command, members, commandTick);
                    break;
                default:
                    ExecuteAttackOrGuard(command, members);
                    break;
            }
            return C3AuthorityCommandOutcome.None;
        }

        private void SetCombatState(in C3ScheduledAttackCommand command, DynamicBuffer<C3AttackCommandMember> members)
        {
            var recipients = ExpandSquadAttackMembers(members);
            if (command.Kind == C3CombatEntityCommandKind.CancelGuard)
            {
                foreach (var recipient in recipients)
                    if (!entitiesById.TryGetValue(recipient.EntityId, out Entity entity) ||
                        !EntityManager.HasBuffer<C3OrderRequest>(entity) ||
                        EntityManager.GetComponentData<WorldEntityOwner>(entity).SlotId.Value != command.PlayerSlot)
                        return;
                foreach (var recipient in recipients)
                {
                    World.GetExistingSystemManaged<C3TransportSystem>()?.CastOff(entitiesById[recipient.EntityId]);
                    EntityManager.GetBuffer<C3OrderRequest>(entitiesById[recipient.EntityId]).Add(
                        new C3OrderRequest { Kind = C3OrderRequestKind.Clear });
                }
                return;
            }
            foreach (var recipient in recipients)
                if (!entitiesById.TryGetValue(recipient.EntityId, out Entity entity) ||
                    !EntityManager.HasBuffer<C3CombatStateRequest>(entity) ||
                    EntityManager.GetComponentData<WorldEntityOwner>(entity).SlotId.Value != command.PlayerSlot)
                    return;
            C3CombatStateRequestKind request = command.Kind switch
            {
                C3CombatEntityCommandKind.HoldPosition => C3CombatStateRequestKind.HoldPosition,
                C3CombatEntityCommandKind.ReleasePosition => C3CombatStateRequestKind.ReleaseHold,
                C3CombatEntityCommandKind.EnableAttack => C3CombatStateRequestKind.EnableAttack,
                C3CombatEntityCommandKind.DisableAttack => C3CombatStateRequestKind.DisableAttack,
                _ => throw new InvalidOperationException()
            };
            foreach (var recipient in recipients)
                EntityManager.GetBuffer<C3CombatStateRequest>(entitiesById[recipient.EntityId]).Add(
                    new C3CombatStateRequest { Kind = request });
        }

        private void ExecuteCapture(in C3ScheduledAttackCommand command, DynamicBuffer<C3AttackCommandMember> members,
            ulong commandTick)
        {
            if (!TryValidateCapture(command, members) || captureOutboxes.CalculateEntityCount() != 1) return;
            DynamicBuffer<C3CaptureRequest> requests =
                EntityManager.GetBuffer<C3CaptureRequest>(captureOutboxes.GetSingletonEntity());
            foreach (Entity captor in memberEntities)
                requests.Add(new C3CaptureRequest
                {
                    Tick = commandTick,
                    CaptorEntityId = EntityManager.GetComponentData<WorldEntityIdentity>(captor).Id.Value,
                    TargetEntityId = command.TargetEntityId,
                    RequestingPlayerSlot = command.PlayerSlot
                });
        }

        private void ExecuteAttackOrGuard(in C3ScheduledAttackCommand command, DynamicBuffer<C3AttackCommandMember> members)
        {
            if (!TryValidateAttack(command, ExpandSquadAttackMembers(members))) return;
            foreach (Entity member in memberEntities)
            {
                // The original sends the squad attack to unarmed members too:
                // replacement drops their march, then the attack step drops
                // the unusable attack. A queued attack leaves the march intact.
                if (command.Kind == C3CombatEntityCommandKind.Attack)
                {
                    C3OrderCommands.Stop(EntityManager, member);
                    continue;
                }
                if (C3OrderCommands.Guard(EntityManager, member, command.TargetEntityId, command.QueueMode,
                        command.PlayerSlot) != C3UnitCommandResult.Applied)
                {
                    InvalidAttackRecipientCount.Value++;
                    return;
                }
            }
        }

        private C3AuthorityCommandOutcome ExecuteGather(Entity commandEntity)
        {
            var command = EntityManager.GetComponentData<C3ScheduledGatherCommand>(commandEntity);
            DynamicBuffer<C3GatherCommandMember> members = EntityManager.GetBuffer<C3GatherCommandMember>(commandEntity);
            if (entitiesById.TryGetValue(command.TargetEntityId, out Entity gatherTarget) &&
                EntityManager.HasComponent<C3MineRuntime>(gatherTarget))
            {
                if (!TryExecuteMineGather(command, members, gatherTarget))
                    InvalidGatherRecipientCount.Value++;
                return C3AuthorityCommandOutcome.None;
            }
            if (!TryValidateSurfaceGather(command, members, out float2 targetPosition, out C3ResourceKind resourceKind))
            {
                InvalidGatherRecipientCount.Value++;
                return C3AuthorityCommandOutcome.None;
            }
            foreach (Entity member in memberEntities)
                if (C3OrderCommands.GatherSurface(EntityManager, member, resourceKind, targetPosition,
                        command.QueueMode, command.PlayerSlot) != C3UnitCommandResult.Applied)
                {
                    InvalidGatherRecipientCount.Value++;
                    break;
                }
            return C3AuthorityCommandOutcome.None;
        }

        private C3AuthorityCommandOutcome ExecuteConstruction(Entity commandEntity, ulong commandTick)
        {
            var command = EntityManager.GetComponentData<C3ScheduledConstructionCommand>(commandEntity);
            C3EconomyBlockReason reason = World.GetExistingSystemManaged<C3ConstructionPlacementSystem>()
                .Apply(commandEntity, command, commandTick, out C3ConstructionPlacementResult placement);
            return C3AuthorityCommandOutcome.Economy(reason, placement);
        }

        private C3AuthorityCommandOutcome ExecuteProduction(Entity commandEntity, ulong currentTick)
        {
            var command = EntityManager.GetComponentData<C3ScheduledProductionCommand>(commandEntity);
            entitiesById.TryGetValue(command.ProducerEntityId, out Entity producer);
            return C3AuthorityCommandOutcome.Economy(
                World.GetExistingSystemManaged<C3ProductionSystem>().Apply(command, producer, currentTick));
        }

        private C3AuthorityCommandOutcome ExecuteResearch(Entity commandEntity, ulong currentTick)
        {
            var command = EntityManager.GetComponentData<C3ScheduledResearchCommand>(commandEntity);
            entitiesById.TryGetValue(command.HostId, out Entity host);
            return C3AuthorityCommandOutcome.Economy(
                World.GetExistingSystemManaged<C3ResearchSystem>().Apply(command, host, currentTick));
        }

        private C3AuthorityCommandOutcome ExecuteResourceTransfer(Entity commandEntity, ulong currentTick)
        {
            var command = EntityManager.GetComponentData<C3ScheduledResourceTransfer>(commandEntity);
            return C3AuthorityCommandOutcome.Economy(C3ResourceTransfer.Apply(EntityManager, command, currentTick));
        }

        private C3AuthorityCommandOutcome ExecuteMarketTrade(Entity commandEntity, ulong currentTick)
        {
            var command = EntityManager.GetComponentData<C3ScheduledMarketTradeCommand>(commandEntity);
            entitiesById.TryGetValue(command.MarketId, out Entity market);
            return C3AuthorityCommandOutcome.Economy(
                World.GetExistingSystemManaged<C3MarketSystem>().Apply(command, market, currentTick));
        }

        private C3AuthorityCommandOutcome ExecuteCancelConstruction(Entity commandEntity, ulong currentTick)
        {
            var command = EntityManager.GetComponentData<C3ScheduledCancelConstructionCommand>(commandEntity);
            entitiesById.TryGetValue(command.HostId, out Entity site);
            return C3AuthorityCommandOutcome.Economy(
                C3ConstructionCancellation.Apply(EntityManager, site, command.PlayerSlot, currentTick));
        }

        private C3AuthorityCommandOutcome ExecuteDeleteEntities(Entity commandEntity, ulong currentTick)
        {
            var command = EntityManager.GetComponentData<C3ScheduledDeleteEntitiesCommand>(commandEntity);
            DynamicBuffer<C3DeleteCommandEntity> targets = EntityManager.GetBuffer<C3DeleteCommandEntity>(commandEntity);
            if (targets.Length == 0) return C3AuthorityCommandOutcome.None;
            foreach (C3DeleteCommandEntity target in targets)
            {
                // A selection may still hold units gone aboard or
                // into a mine; Apply passes over them.
                if (entitiesById.TryGetValue(target.EntityId, out Entity inside) &&
                    EntityManager.HasComponent<C3Interior>(inside))
                    continue;
                if (!entitiesById.TryGetValue(target.EntityId, out Entity entity) ||
                    !C3EntityDeletion.IsValidTarget(EntityManager, entity, command.PlayerSlot))
                    return C3AuthorityCommandOutcome.None;
            }

            deletedWalls.Clear();
            foreach (C3DeleteCommandEntity target in targets)
            {
                Entity entity = entitiesById[target.EntityId];
                C3EntityDeletion.Apply(EntityManager, entity, command.PlayerSlot, currentTick);
                if (EntityManager.HasComponent<C3WallPiece>(entity))
                    deletedWalls.Add(entity);
            }
            C3EntityDeletion.Breach(EntityManager, deletedWalls, currentTick);
            return C3AuthorityCommandOutcome.None;
        }

        // The one place a scheduled command's outcome reaches its sender.
        private void Reply(C3ReplyAddress reply, C3AuthorityCommandOutcome outcome, ulong tick)
        {
            if (outcome.IsEconomy)
                C3EconomyReplies.Send(EntityManager, reply, new C3EconomyCommandResult
                {
                    RequestId = reply.RequestId, Reason = outcome.Reason, Placement = outcome.Placement, Tick = tick
                });
            if (outcome.IsSquad)
                C3SquadReplies.Send(EntityManager, reply, outcome.Officer, outcome.SquadResult, outcome.SquadId,
                    outcome.SquadMembers ?? Array.Empty<ulong>());
        }

        private bool TryBuildAuthoritativePlan(
            C3ScheduledFormationMoveCommand command,
            List<C3FormationMoveMember> members,
            out C3FormationPlan plan, bool creatingSquad = false, bool fillingSquad = false)
        {
            memberSnapshots.Clear();
            memberEntities.Clear();
            validatedFormationMembers.Clear();
            C3NavigationTraversalKind? commandTraversal = null;
            if (members.Count == 0 ||
                definitionCatalogs.CalculateEntityCount() != 1 ||
                navigationMaps.CalculateEntityCount() != 1)
            {
                plan = default;
                return false;
            }

            C3NationUnitCatalogReference catalog =
                definitionCatalogs.GetSingleton<
                    C3NationUnitCatalogReference>();
            if (!catalog.Blob.IsCreated)
            {
                plan = default;
                return false;
            }

            // One Burst pass over the members: an order to thousands of units
            // spent its tick here in per-unit lookups.
            var ids = new ulong[members.Count];
            for (int index = 0; index < members.Count; index++) ids[index] = members[index].EntityId;
            using var memberIds = new NativeArray<ulong>(ids, Allocator.TempJob);
            using var validated = new NativeList<Entity>(members.Count, Allocator.TempJob);
            using var snapshots = new NativeList<C3FormationMemberSnapshot>(members.Count, Allocator.TempJob);
            using var outcome = new NativeReference<ValidatedFormation>(Allocator.TempJob);
            new ValidateFormationMembersJob
            {
                Ids = memberIds,
                EntitiesById = entitiesById.Native,
                Recipients = formationMoveRecipients.GetEntityQueryMask(),
                ExitCorridors = GetComponentLookup<C3ExitCorridor>(true),
                TransportCorridors = GetComponentLookup<C3TransportCorridor>(true),
                Revisions = GetComponentLookup<C3UnitOrderRevision>(true),
                Owners = GetComponentLookup<WorldEntityOwner>(true),
                Definitions = GetComponentLookup<C3NationUnitIndex>(true),
                Traversals = GetComponentLookup<C3UnitNavigationTraversal>(true),
                Transforms = GetComponentLookup<LocalTransform>(true),
                Catalog = catalog.Blob,
                PlayerSlot = command.PlayerSlot,
                Members = validated,
                Snapshots = snapshots,
                Outcome = outcome
            }.Run();
            if (!outcome.Value.Valid)
            {
                plan = default;
                return false;
            }

            commandTraversal = outcome.Value.Traversal;
            foreach (Entity entity in validated) validatedFormationMembers.Add(entity);
            foreach (C3FormationMemberSnapshot snapshot in snapshots) memberSnapshots.Add(snapshot);

            C3NavigationMap navigationMap =
                navigationMaps.GetSingleton<C3NavigationMap>();
            if (!navigationMap.Blob.IsCreated)
            {
                plan = default;
                return false;
            }

            C3NavigationObstacleSystem obstacles = World
                .GetExistingSystemManaged<C3NavigationObstacleSystem>();
            if (obstacles == null)
            {
                plan = default;
                return false;
            }

            ref C3NavigationMapBlob map = ref navigationMap.Blob.Value;
            if (!C3NavigationTopologyQueries.TryGetSnapshot(
                    EntityManager,
                    out C3NavigationTopologySnapshot topology))
            {
                plan = default;
                return false;
            }

            C3NavigationTraversalProfile traversalProfile =
                C3NavigationTraversalProfileResolver.Resolve(
                    commandTraversal.GetValueOrDefault());
            if (!C3NavigationTargetResolution.TryResolveFormationCenter(
                    navigationMap.Blob,
                    topology,
                    obstacles.DynamicTags,
                    command.TargetPosition,
                    traversalProfile,
                    out float2 resolvedAnchor))
            {
                plan = default;
                return false;
            }

            if (command.FormationDefinitionId != 0)
            {
                if (!TryBuildSquadPlan(command.FormationDefinitionId, resolvedAnchor,
                        command.TargetDirection, out plan, creatingSquad, fillingSquad, command.CenterOnFirstRow))
                    return false;
            }
            else
            {
                if (!C3FormationPlanner.TryBuild(
                    memberSnapshots,
                    resolvedAnchor,
                    command.TargetDirection,
                    out plan, command.CenterOnFirstRow))
                {
                    return false;
                }

                for (int index = 0; index < plan.EntityIds.Length; index++)
                {
                    int cell = plan.OccupiedCells[index];
                    memberEntities.Add(validatedFormationMembers[
                        plan.CellMembers[cell]]);
                }
            }

            // As in the original's path search, a slot with no passable cell
            // within the search radius takes the next valid slot's target
            // exactly, round-robin within the command. The resolved anchor
            // already stands for its repair of a batch with no valid target.
            float2[] destinations = plan.Destinations;
            bool[] valid = new bool[destinations.Length];
            for (int index = 0; index < destinations.Length; index++)
                valid[index] = C3NavigationTargetResolution.TryResolve(
                    ref map, obstacles.DynamicTags, destinations[index], traversalProfile, out _);
            int donor = -1;
            for (int index = 0; index < destinations.Length; index++)
            {
                if (valid[index]) continue;
                for (int step = 1; step <= destinations.Length; step++)
                {
                    int candidate = (donor + step) % destinations.Length;
                    if (!valid[candidate]) continue;
                    destinations[index] = destinations[candidate];
                    donor = candidate;
                    break;
                }
            }

            return true;
        }

        private void ApplyFormationPlan(
            in C3FormationPlan plan,
            uint playerSlot,
            ulong formationId,
            C3OrderQueueMode queueMode,
            bool attackMove,
            bool attackPoint,
            int formationDefinitionId,
            bool resetSquadBonuses = false,
            float2? requestedTarget = null,
            bool releaseHold = true)
        {
            C3NationUnitCatalogReference catalog = definitionCatalogs.GetSingleton<C3NationUnitCatalogReference>();
            ref C3NationUnitCatalogBlob units = ref catalog.Blob.Value;
            ulong tick = CurrentTick();
            bool moveSpread = C3SimulationOptions.Of(EntityManager).MoveSpread;
            if (formationDefinitionId == 0)
            {
                using var members = new NativeArray<Entity>(memberEntities.ToArray(), Allocator.TempJob);
                using var entityIds = new NativeArray<ulong>(plan.EntityIds, Allocator.TempJob);
                using var destinations = new NativeArray<float2>(plan.Destinations, Allocator.TempJob);
                new ApplyLoosePlanJob
                {
                    Members = members,
                    EntityIds = entityIds,
                    Destinations = destinations,
                    Center = plan.Center,
                    Direction = plan.Direction,
                    HasRequestedTarget = requestedTarget.HasValue,
                    RequestedTarget = requestedTarget.GetValueOrDefault(),
                    Tick = tick,
                    FormationId = formationId,
                    PlayerSlot = playerSlot,
                    QueueMode = queueMode,
                    AttackMove = attackMove,
                    AttackPoint = attackPoint,
                    MoveSpread = moveSpread,
                    ReleaseHold = releaseHold,
                    Catalog = catalog.Blob,
                    Definitions = GetComponentLookup<C3NationUnitIndex>(true),
                    Locomotions = GetComponentLookup<C3UnitLocomotion>(true),
                    Transforms = GetComponentLookup<LocalTransform>(true),
                    Transports = GetComponentLookup<C3Transport>(true),
                    Recipients = C3OrderCommands.RecipientLookups.Create(ref CheckedStateRef),
                    StateRequests = GetBufferLookup<C3CombatStateRequest>()
                }.Run();
                return;
            }
            for (int index = 0; index < memberEntities.Count; index++)
            {
                // The original ignores a point order for units that may not take it.
                if (attackPoint && !GroundFireAllowed(memberEntities[index]))
                {
                    continue;
                }

                // Every unit, squad members included, lands up to 0.55 of its
                // own radius off its cell, in a random direction; a point
                // attack aims at its cell. A unit already standing where it
                // could land stays there, so the same order sent again neither
                // steps nor turns it.
                float2 destination = plan.Destinations[index];
                float radius = units.DefinitionAt(
                    EntityManager.GetComponentData<C3NationUnitIndex>(memberEntities[index]).BlobArrayIndex).FormationRadiusTiles;
                float reach = moveSpread ? 0.55f * radius : 0f;
                float2 standing = EntityManager.GetComponentData<LocalTransform>(memberEntities[index]).Position.xz;
                if (!attackPoint && math.distancesq(standing, destination) <= reach * reach)
                    destination = standing;
                else if (!attackPoint && moveSpread)
                {
                    var random = Unity.Mathematics.Random.CreateFromIndex(math.hash(new uint4(
                        (uint)plan.EntityIds[index], (uint)(plan.EntityIds[index] >> 32), (uint)tick, (uint)formationId)));
                    float spread = (0.5f - random.NextFloat()) * 1.1f * radius;
                    math.sincos(random.NextFloat(2 * math.PI), out float sin, out float cos);
                    destination += new float2(cos, sin) * spread;
                }

                // A ferry sent where its water ends lands there, facing the
                // clicked point; a map ship moves as its own squad.
                bool landing = !attackPoint && !attackMove && requestedTarget is float2 target &&
                    EntityManager.HasComponent<C3Transport>(memberEntities[index]) &&
                    math.distancesq(plan.Center, target) > 0.000001f;
                float2 direction = landing
                    ? math.normalizesafe(requestedTarget!.Value - destination, plan.Direction)
                    : plan.Direction;
                ulong squadId = EntityManager.GetComponentData<C3SquadRuntime>(memberEntities[index]).SquadId;
                // The original moves the group as the order is given, before
                // any member walks or a queued order starts.
                if (EntityManager.HasBuffer<C3SquadRequest>(memberEntities[index]))
                    EntityManager.GetBuffer<C3SquadRequest>(memberEntities[index]).Add(new C3SquadRequest
                    {
                        Placed = 1, GroupCenter = plan.Middle, GroupFacing = plan.Direction,
                        GroupFrontRow = (plan.Rows - 1) * 0.5f * plan.Spacing
                    });
                var order = new C3UnitOrder
                {
                    Kind = attackPoint ? C3UnitOrderKind.AttackPoint : C3UnitOrderKind.Move,
                    Flags = attackMove ? C3UnitOrderFlags.AttackMove
                        : landing ? C3UnitOrderFlags.Landing : C3UnitOrderFlags.None,
                    Destination = destination,
                    TargetDirection = direction,
                    CommandPlayerSlot = playerSlot,
                    FormationId = squadId != 0 && !disbandedSquads.Contains(squadId) ? squadId : formationId,
                    FormationDefinitionId = formationDefinitionId,
                    FormationSlotIndex = squadSlotIndices[index],
                    ResetSquadBonuses = resetSquadBonuses ? (byte)1 : (byte)0,
                    FormationWidth = plan.Columns,
                    FormationHeight = plan.Rows
                };
                // A member committed to a corridor or an interior keeps
                // its order; the squad's other members still re-form.
                // Its slot follows the plan all the same, or it would
                // come back onto a slot the squad gave to someone else.
                if (!C3OrderCommands.CanReceiveOrders(EntityManager, memberEntities[index]))
                {
                    if (squadId != 0 && !disbandedSquads.Contains(squadId))
                        EntityManager.GetBuffer<C3SquadRequest>(memberEntities[index]).Add(new C3SquadRequest { Order = order });
                    continue;
                }
                EntityManager.GetBuffer<C3OrderRequest>(memberEntities[index]).Add(
                    new C3OrderRequest
                    {
                        Kind = C3OrderRequestKind.Apply,
                        QueueMode = queueMode,
                        CancelCombat = queueMode == C3OrderQueueMode.Append ? (byte)0 : (byte)1,
                        Order = order
                    });

                // Every unit given a move or a point order leaves stand-ground.
                if (releaseHold && EntityManager.HasBuffer<C3CombatStateRequest>(memberEntities[index]))
                    EntityManager.GetBuffer<C3CombatStateRequest>(memberEntities[index]).Add(
                        new C3CombatStateRequest { Kind = C3CombatStateRequestKind.ReleaseHold });
            }
        }

        private struct ValidatedFormation
        {
            public bool Valid;
            public C3NavigationTraversalKind Traversal;
        }

        // TryBuildAuthoritativePlan's members: each must stand ready for a
        // move order of the commanding slot, and all must share a traversal.
        [BurstCompile]
        private struct ValidateFormationMembersJob : IJob
        {
            [ReadOnly] public NativeArray<ulong> Ids;
            [ReadOnly] public NativeParallelHashMap<ulong, Entity>.ReadOnly EntitiesById;
            public EntityQueryMask Recipients;
            [ReadOnly] public ComponentLookup<C3ExitCorridor> ExitCorridors;
            [ReadOnly] public ComponentLookup<C3TransportCorridor> TransportCorridors;
            [ReadOnly] public ComponentLookup<C3UnitOrderRevision> Revisions;
            [ReadOnly] public ComponentLookup<WorldEntityOwner> Owners;
            [ReadOnly] public ComponentLookup<C3NationUnitIndex> Definitions;
            [ReadOnly] public ComponentLookup<C3UnitNavigationTraversal> Traversals;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            public uint PlayerSlot;
            public NativeList<Entity> Members;
            public NativeList<C3FormationMemberSnapshot> Snapshots;
            public NativeReference<ValidatedFormation> Outcome;

            public void Execute()
            {
                ref C3NationUnitCatalogBlob units = ref Catalog.Value;
                bool hasTraversal = false;
                C3NavigationTraversalKind traversal = default;
                for (int index = 0; index < Ids.Length; index++)
                {
                    if (!EntitiesById.TryGetValue(Ids[index], out Entity entity) ||
                        !Recipients.MatchesIgnoreFilter(entity) ||
                        ExitCorridors.HasComponent(entity) ||
                        TransportCorridors.HasComponent(entity) ||
                        Revisions[entity].Value == uint.MaxValue ||
                        Owners[entity].SlotId.Value != PlayerSlot)
                        return;

                    C3NationUnitIndex definitionIndex = Definitions[entity];
                    if (!definitionIndex.IsResolved ||
                        definitionIndex.BlobArrayIndex >= units.NationUnits.Length)
                        return;

                    ref C3GameplayDefinitionBlob definition = ref units.DefinitionAt(definitionIndex.BlobArrayIndex);
                    if ((definition.Capabilities & C3GameplayCapabilityFlags.Movement) == 0)
                        return;

                    C3UnitNavigationTraversal memberTraversal = Traversals[entity];
                    if (hasTraversal && traversal != memberTraversal.Kind)
                        return;

                    hasTraversal = true;
                    traversal = memberTraversal.Kind;
                    Members.Add(entity);
                    Snapshots.Add(new C3FormationMemberSnapshot(
                        Ids[index],
                        Transforms[entity].Position.xz,
                        definition.FormationRadiusTiles));
                }

                Outcome.Value = new ValidatedFormation { Valid = true, Traversal = traversal };
            }
        }

        // ApplyFormationPlan for loose units, in member order. A unit that
        // refuses the order keeps stand-ground.
        [BurstCompile]
        private struct ApplyLoosePlanJob : IJob
        {
            [ReadOnly] public NativeArray<Entity> Members;
            [ReadOnly] public NativeArray<ulong> EntityIds;
            [ReadOnly] public NativeArray<float2> Destinations;
            public float2 Center;
            public float2 Direction;
            public bool HasRequestedTarget;
            public float2 RequestedTarget;
            public ulong Tick;
            public ulong FormationId;
            public uint PlayerSlot;
            public C3OrderQueueMode QueueMode;
            public bool AttackMove;
            public bool AttackPoint;
            public bool MoveSpread;
            public bool ReleaseHold;
            [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            [ReadOnly] public ComponentLookup<C3NationUnitIndex> Definitions;
            [ReadOnly] public ComponentLookup<C3UnitLocomotion> Locomotions;
            [ReadOnly] public ComponentLookup<LocalTransform> Transforms;
            [ReadOnly] public ComponentLookup<C3Transport> Transports;
            public C3OrderCommands.RecipientLookups Recipients;
            public BufferLookup<C3CombatStateRequest> StateRequests;

            public void Execute()
            {
                ref C3NationUnitCatalogBlob units = ref Catalog.Value;
                for (int index = 0; index < Members.Length; index++)
                {
                    Entity member = Members[index];
                    C3NationUnitIndex definition = Definitions[member];
                    // The original ignores a point order for units that may not take it.
                    if (AttackPoint && !(Recipients.CanAcceptAttack(member) && definition.IsResolved &&
                            definition.BlobArrayIndex < units.NationUnits.Length &&
                            C3GroundFire.Allowed(ref units.DefinitionAt(definition.BlobArrayIndex))))
                        continue;

                    // Landing off the cell, as for squad members above.
                    float2 destination = Destinations[index];
                    float radius = units.DefinitionAt(definition.BlobArrayIndex).FormationRadiusTiles;
                    float reach = MoveSpread ? 0.55f * radius : 0f;
                    if (Locomotions.TryGetComponent(member, out C3UnitLocomotion locomotion))
                        reach = math.max(reach, locomotion.ArrivalDistance);
                    float2 standing = Transforms[member].Position.xz;
                    if (!AttackPoint && math.distancesq(standing, destination) <= reach * reach)
                        destination = standing;
                    else if (!AttackPoint && MoveSpread)
                    {
                        var random = Unity.Mathematics.Random.CreateFromIndex(math.hash(new uint4(
                            (uint)EntityIds[index], (uint)(EntityIds[index] >> 32), (uint)Tick, (uint)FormationId)));
                        float spread = (0.5f - random.NextFloat()) * 1.1f * radius;
                        math.sincos(random.NextFloat(2 * math.PI), out float sin, out float cos);
                        destination += new float2(cos, sin) * spread;
                    }

                    // A ferry sent where its water ends lands there, facing the
                    // clicked point.
                    bool landing = !AttackPoint && !AttackMove && HasRequestedTarget &&
                        Transports.HasComponent(member) && math.distancesq(Center, RequestedTarget) > 0.000001f;
                    float2 direction = landing ? math.normalizesafe(RequestedTarget - destination, Direction) : Direction;
                    bool accepts = AttackPoint ? Recipients.CanAcceptAttack(member) : Recipients.CanMove(member);
                    if (!accepts || !math.all(math.isfinite(destination)) ||
                        !math.all(math.isfinite(direction)) || math.lengthsq(direction) <= 0.000001f)
                        continue;
                    var order = new C3UnitOrder
                    {
                        Kind = AttackPoint ? C3UnitOrderKind.AttackPoint : C3UnitOrderKind.Move,
                        Flags = AttackPoint ? C3UnitOrderFlags.None
                            : AttackMove ? C3UnitOrderFlags.AttackMove
                            : landing ? C3UnitOrderFlags.Landing : C3UnitOrderFlags.None,
                        Destination = destination,
                        TargetDirection = math.normalize(direction),
                        CommandPlayerSlot = PlayerSlot,
                        FormationId = landing ? 0 : FormationId
                    };
                    Recipients.Requests[member].Add(new C3OrderRequest
                    {
                        Kind = C3OrderRequestKind.Apply,
                        Order = order,
                        QueueMode = QueueMode,
                        CancelCombat = QueueMode != C3OrderQueueMode.Append ? (byte)1 : (byte)0
                    });
                    // Every unit given a move or a point order leaves stand-ground.
                    if (ReleaseHold && StateRequests.TryGetBuffer(member, out DynamicBuffer<C3CombatStateRequest> state))
                        state.Add(new C3CombatStateRequest { Kind = C3CombatStateRequestKind.ReleaseHold });
                }
            }
        }

        // Land units that are not buildings board their owner's moored ferry.
        // Only the nearest units by path get an order, one per free seat, and
        // each reserves its seat. The original disbands the squad of every
        // unit it orders aboard; under the squads in ships rule a squad boards
        // whole or not at all.
        private void ExecuteBoard(in C3ScheduledAttackCommand command, DynamicBuffer<C3AttackCommandMember> members,
            EntityCommandBuffer commands)
        {
            mineCandidates.Clear();
            if (!entitiesById.TryGetValue(command.TargetEntityId, out Entity ferry) ||
                !EntityManager.HasComponent<C3Transport>(ferry) ||
                EntityManager.GetComponentData<C3Transport>(ferry).Moored == 0 ||
                !EntityManager.GetComponentData<C3LifeState>(ferry).IsAlive ||
                EntityManager.GetComponentData<WorldEntityOwner>(ferry).SlotId.Value != command.PlayerSlot ||
                navigationMaps.CalculateEntityCount() != 1 ||
                !C3NavigationTopologyQueries.TryGetSnapshot(EntityManager, out C3NavigationTopologySnapshot topology))
            {
                return;
            }

            C3TransportSystem transports = World.GetExistingSystemManaged<C3TransportSystem>();
            DynamicBuffer<C3TransportReservedBoarder> reserved = EntityManager.GetBuffer<C3TransportReservedBoarder>(ferry);
            int free = transports.Capacity(ferry) - EntityManager.GetBuffer<C3TransportPassenger>(ferry).Length -
                reserved.Length;
            C3NavigationObstacleSystem obstacles = World.GetExistingSystemManaged<C3NavigationObstacleSystem>();
            C3NavigationMap navigationMap = navigationMaps.GetSingleton<C3NavigationMap>();
            if (free <= 0 || !navigationMap.Blob.IsCreated || obstacles == null) return;

            float2 landing = EntityManager.GetComponentData<C3Transport>(ferry).LandingPoint;
            C3NationUnitCatalog gameplayCatalog = C3WorldCatalogAccess.Get(EntityManager).NationUnits;
            ref C3NavigationMapBlob map = ref navigationMap.Blob.Value;
            using C3NavigationStaticPathWorkspace pathfinder = new(
                math.max(1, topology.Zones.Length), checked(map.Width * map.Height), Allocator.Temp);
            using NativeList<float2> waypoints = new(Allocator.Temp);
            bool keepSquads = SystemAPI.TryGetSingleton(out C3MatchRuleSet rules) && rules.Rules.SquadsInShips;
            foreach (C3AttackCommandMember member in ExpandSquadAttackMembers(members))
            {
                if (!entitiesById.TryGetValue(member.EntityId, out Entity unit) ||
                    EntityManager.GetComponentData<WorldEntityOwner>(unit).SlotId.Value != command.PlayerSlot ||
                    !EntityManager.HasComponent<C3UnitNavigationTraversal>(unit) ||
                    EntityManager.GetComponentData<C3UnitNavigationTraversal>(unit).Kind !=
                        C3NavigationTraversalKind.Land ||
                    HoldsSeat(reserved, member.EntityId))
                {
                    continue;
                }

                // A Shift order leaves units reserved for another container.
                int inside = C3InsideReservation.Count(EntityManager, entitiesById, unit);
                if (inside > 0 && command.QueueMode == C3OrderQueueMode.Append) continue;

                float2 start = EntityManager.GetComponentData<LocalTransform>(unit).Position.xz;
                // A unit shoved onto a building's edge walks off it first, as
                // the path system moves it: plan from there.
                if (C3NavigationTargetResolution.TryResolveStart(ref map, topology, obstacles.DynamicTags, start,
                        C3NavigationTraversalProfiles.Land, out float2 resolvedStart, out _))
                    start = resolvedStart;
                waypoints.Clear();
                if (!pathfinder.FindLandPath(ref map, topology, obstacles.DynamicTags, start, landing, waypoints).HasPath)
                    continue;
                // Busy peasants go last, by the inside orders they hold.
                int ahead = C3MineAuthority.IsPeasant(EntityManager, unit, gameplayCatalog) ? inside : 0;
                mineCandidates.Add(new C3MineAdmissionCandidate(unit, member.EntityId,
                    PathDistance(start, landing, waypoints) + 100000f * ahead));
            }

            mineCandidates.Sort(static (left, right) =>
            {
                int key = left.Key.CompareTo(right.Key);
                return key != 0 ? key : left.WorkerId.CompareTo(right.WorkerId);
            });
            boardingSquads.Clear();
            C3ScheduledAttackCommand board = command;
            for (int index = 0; index < mineCandidates.Count && free > 0; index++)
            {
                Entity unit = mineCandidates[index].Worker;
                ulong squad = SquadOf(unit);
                if (squad == 0)
                {
                    if (OrderAboard(unit, mineCandidates[index].WorkerId)) free--;
                    continue;
                }
                if (!boardingSquads.Add(squad)) continue;
                if (!keepSquads)
                {
                    if (!OrderAboard(unit, mineCandidates[index].WorkerId)) continue;
                    free--;
                    foreach (Entity squadMember in squadMembersById[squad]!)
                        EntityManager.GetBuffer<C3SquadRequest>(squadMember).Add(new C3SquadRequest { Disband = 1 });
                    disbandedSquads.Add(squad);
                    continue;
                }
                // The whole squad goes, each member with its seat, or none of it.
                List<Entity> squadMembers = squadMembersById[squad]!;
                if (squadMembers.Count > free ||
                    !squadMembers.TrueForAll(squadMember => mineCandidates.Exists(candidate => candidate.Worker == squadMember)))
                    continue;
                foreach (Entity squadMember in squadMembers)
                    if (OrderAboard(squadMember, EntityManager.GetComponentData<WorldEntityIdentity>(squadMember).Id.Value))
                        free--;
            }

            bool OrderAboard(Entity unit, ulong id)
            {
                if (C3OrderCommands.Board(EntityManager, unit, board.TargetEntityId, landing,
                        board.PlayerSlot, board.QueueMode) != C3UnitCommandResult.Applied)
                    return false;
                reserved.Add(new C3TransportReservedBoarder { UnitEntityId = id });
                // Deferred: the member buffers stay valid for the remaining commands.
                commands.AddComponent(unit, new C3TransportBoarder { FerryEntityId = board.TargetEntityId });
                return true;
            }
        }

        private readonly HashSet<ulong> boardingSquads = new();

        // A squad this tick's commands still hold, or 0.
        private ulong SquadOf(Entity unit)
        {
            if (!EntityManager.HasComponent<C3SquadRuntime>(unit)) return 0;
            ulong squad = EntityManager.GetComponentData<C3SquadRuntime>(unit).SquadId;
            return squad != 0 && !disbandedSquads.Contains(squad) && TryGetSquadMembers(squad, out _) ? squad : 0;
        }

        private static bool HoldsSeat(DynamicBuffer<C3TransportReservedBoarder> reserved, ulong unit)
        {
            foreach (C3TransportReservedBoarder seat in reserved)
                if (seat.UnitEntityId == unit) return true;
            return false;
        }

        private bool GroundFireAllowed(Entity entity)
        {
            if (!C3OrderCommands.CanAcceptAttack(EntityManager, entity) ||
                definitionCatalogs.CalculateEntityCount() != 1 ||
                !EntityManager.HasComponent<C3NationUnitIndex>(entity))
                return false;
            C3NationUnitCatalogReference catalog = definitionCatalogs
                .GetSingleton<C3NationUnitCatalogReference>();
            C3NationUnitIndex index = EntityManager.GetComponentData<C3NationUnitIndex>(entity);
            return catalog.Blob.IsCreated && index.IsResolved &&
                index.BlobArrayIndex < catalog.Blob.Value.NationUnits.Length &&
                C3GroundFire.Allowed(ref catalog.Blob.Value.DefinitionAt(index.BlobArrayIndex));
        }

        private bool TryExecuteAttackPoint(
            in C3ScheduledFormationMoveCommand command,
            DynamicBuffer<C3FormationMoveMember> members)
        {
            memberEntities.Clear();
            if (members.Length == 0 || definitionCatalogs.CalculateEntityCount() != 1)
            {
                return false;
            }

            C3NationUnitCatalogReference catalog = definitionCatalogs
                .GetSingleton<C3NationUnitCatalogReference>();
            if (!catalog.Blob.IsCreated)
                return false;

            for (int index = 0; index < members.Length; index++)
            {
                if (!entitiesById.TryGetValue(members[index].EntityId,
                        out Entity entity) ||
                    !C3OrderCommands.CanAcceptAttack(EntityManager, entity) ||
                    !EntityManager.HasComponent<C3LifeState>(entity) ||
                    !EntityManager.GetComponentData<C3LifeState>(entity).IsAlive ||
                    !EntityManager.HasComponent<WorldEntityOwner>(entity) ||
                    (EntityManager.GetComponentData<WorldEntityOwner>(entity)
                         .SlotId.Value != command.PlayerSlot) ||
                    EntityManager.GetComponentData<C3UnitOrderRevision>(entity)
                        .Value == uint.MaxValue)
                {
                    memberEntities.Clear();
                    return false;
                }

                C3NationUnitIndex definitionIndex = EntityManager
                    .GetComponentData<C3NationUnitIndex>(entity);
                if (!definitionIndex.IsResolved ||
                    definitionIndex.BlobArrayIndex >= catalog.Blob.Value.NationUnits.Length)
                    return false;
                ref C3GameplayDefinitionBlob definition = ref
                    catalog.Blob.Value.DefinitionAt(definitionIndex.BlobArrayIndex);
                // A mixed selection fires with the members that may.
                if (!C3GroundFire.Allowed(ref definition))
                    continue;

                memberEntities.Add(entity);
            }

            if (memberEntities.Count == 0)
                return false;

            for (int index = 0; index < memberEntities.Count; index++)
            {
                C3OrderCommands.AttackPoint(
                    EntityManager,
                    memberEntities[index],
                    command.TargetPosition,
                    command.TargetDirection,
                    command.PlayerSlot,
                    0,
                    command.QueueMode);
            }

            return true;
        }

        // The command receiver resolves the entities a command names through
        // this index before it enqueues the command. The index stays owned
        // here; synchronizing is a no-op while target membership is unchanged.
        internal bool TryGetIndexedEntity(ulong id, out Entity entity)
        {
            SynchronizeEntityIndex();
            return entitiesById.TryGetValue(id, out entity);
        }

        private void SynchronizeEntityIndex()
        {
            entitiesById.Synchronize(EntityManager, targets);
        }

        // An attack or guard command's members, checked in one Burst pass in
        // command order. An attack's requests go out in the same pass;
        // memberEntities then holds the members a replacing attack stops, or
        // a guard's members.
        private bool TryValidateAttack(
            in C3ScheduledAttackCommand command,
            List<C3AttackCommandMember> members)
        {
            memberEntities.Clear();
            if (!entitiesById.TryGetValue(
                    command.TargetEntityId,
                    out Entity target) ||
                !EntityManager.HasComponent<C3LifeState>(target) ||
                !EntityManager.GetComponentData<C3LifeState>(target).IsAlive ||
                EntityManager.HasComponent<C3Interior>(target) ||
                !EntityManager.HasComponent<WorldEntityOwner>(target) ||
                members.Count == 0)
            {
                return false;
            }

            if (definitionCatalogs.CalculateEntityCount() != 1)
            {
                return false;
            }

            C3NationUnitCatalogReference catalog = definitionCatalogs
                .GetSingleton<C3NationUnitCatalogReference>();
            if (!catalog.Blob.IsCreated)
            {
                return false;
            }

            // What a healer's attack needs of the target: hurt, and a
            // definition its weapons can heal.
            C3NationUnitIndex targetIndex = EntityManager.HasComponent<C3NationUnitIndex>(target)
                ? EntityManager.GetComponentData<C3NationUnitIndex>(target) : default;
            bool healable = EntityManager.HasComponent<C3Health>(target) &&
                EntityManager.HasBuffer<C3HealthRequest>(target) &&
                EntityManager.HasComponent<C3NationUnitIndex>(target) &&
                EntityManager.GetComponentData<C3Health>(target).CurrentHitPoints <
                EntityManager.GetComponentData<C3Health>(target).MaximumHitPoints &&
                targetIndex.IsResolved && targetIndex.BlobArrayIndex < catalog.Blob.Value.NationUnits.Length;
            var ids = new NativeArray<ulong>(members.Count, Allocator.TempJob);
            for (int index = 0; index < members.Count; index++) ids[index] = members[index].EntityId;
            using var managed = new NativeList<Entity>(Allocator.TempJob);
            using var valid = new NativeReference<bool>(Allocator.TempJob);
            new AttackMembersJob
            {
                Command = command,
                Target = target,
                TargetOwner = EntityManager.GetComponentData<WorldEntityOwner>(target).SlotId.Value,
                TargetHealable = healable,
                TargetDefinition = targetIndex.BlobArrayIndex,
                Members = ids,
                EntitiesById = entitiesById.Native,
                Catalog = catalog.Blob,
                Diplomacy = diplomacy,
                Recipients = C3OrderCommands.RecipientLookups.Create(ref CheckedStateRef),
                StateRequests = GetBufferLookup<C3CombatStateRequest>(),
                Lives = GetComponentLookup<C3LifeState>(true),
                Owners = GetComponentLookup<WorldEntityOwner>(true),
                Definitions = GetComponentLookup<C3NationUnitIndex>(true),
                Managed = managed,
                Valid = valid
            }.Run();
            ids.Dispose();
            foreach (Entity member in managed) memberEntities.Add(member);
            return valid.Value;
        }

        [BurstCompile]
        private struct AttackMembersJob : IJob
        {
            public C3ScheduledAttackCommand Command;
            public Entity Target;
            public uint TargetOwner;
            public bool TargetHealable;
            public int TargetDefinition;
            [ReadOnly] public NativeArray<ulong> Members;
            [ReadOnly] public NativeParallelHashMap<ulong, Entity>.ReadOnly EntitiesById;
            [ReadOnly] public BlobAssetReference<C3NationUnitCatalogBlob> Catalog;
            [ReadOnly] public C3DiplomacySnapshot Diplomacy;
            public C3OrderCommands.RecipientLookups Recipients;
            public BufferLookup<C3CombatStateRequest> StateRequests;
            [ReadOnly] public ComponentLookup<C3LifeState> Lives;
            [ReadOnly] public ComponentLookup<WorldEntityOwner> Owners;
            [ReadOnly] public ComponentLookup<C3NationUnitIndex> Definitions;
            public NativeList<Entity> Managed;
            public NativeReference<bool> Valid;

            public void Execute()
            {
                ref C3NationUnitCatalogBlob catalog = ref Catalog.Value;
                bool attack = Command.Kind == C3CombatEntityCommandKind.Attack;
                for (int index = 0; index < Members.Length; index++)
                {
                    // Guard accepts non-capturable mobile units (unarmed included) and self-targets.
                    if (!EntitiesById.TryGetValue(Members[index], out Entity member) ||
                        (attack && member == Target) ||
                        (!attack && (!Recipients.CanMove(member) ||
                            !Definitions.TryGetComponent(member, out C3NationUnitIndex guardDefinition) ||
                            !guardDefinition.IsResolved ||
                            guardDefinition.BlobArrayIndex >= catalog.NationUnits.Length ||
                            !C3Guard.Allowed(ref catalog.DefinitionAt(guardDefinition.BlobArrayIndex)))) ||
                        Recipients.ExitCorridors.HasComponent(member) ||
                        Recipients.TransportCorridors.HasComponent(member) ||
                        !Lives.TryGetComponent(member, out C3LifeState life) ||
                        !Owners.TryGetComponent(member, out WorldEntityOwner owner) ||
                        !life.IsAlive || owner.SlotId.Value != Command.PlayerSlot)
                        return;
                    if (!attack) continue;
                    // A healer in a mixed attack takes the order like the original
                    // priest; combat then drops it.
                    C3NationUnitIndex definition = Definitions[member];
                    bool healer = definition.IsResolved && definition.BlobArrayIndex < catalog.NationUnits.Length &&
                        catalog.DefinitionAt(definition.BlobArrayIndex).IsHealer;
                    bool hostile = C3Diplomacy.MayAttack(in Diplomacy, owner.SlotId.Value, TargetOwner);
                    if (healer ? !hostile && !(TargetHealable && C3CombatDefinitions.CanTargetMaterial(
                            ref catalog.DefinitionAt(definition.BlobArrayIndex),
                            ref catalog.DefinitionAt(TargetDefinition), explicitOrder: true)) : !hostile)
                        return;
                }

                Valid.Value = true;
                for (int index = 0; index < Members.Length; index++)
                {
                    Entity member = EntitiesById[Members[index]];
                    if (!attack)
                    {
                        if (Recipients.CanMove(member)) Managed.Add(member);
                        continue;
                    }
                    bool accepts = Recipients.CanAcceptAttack(member);
                    if (!accepts)
                    {
                        if (Command.QueueMode == C3OrderQueueMode.Replace) Managed.Add(member);
                        continue;
                    }
                    // The original releases stand-ground and enables the search
                    // for every unit and squad given an attack.
                    if (StateRequests.TryGetBuffer(member, out DynamicBuffer<C3CombatStateRequest> state))
                        state.Add(new C3CombatStateRequest { Kind = C3CombatStateRequestKind.StartAttack });
                    C3OrderCommands.Attack(ref Recipients, member, Command.TargetEntityId, Command.QueueMode,
                        Command.PlayerSlot, Command.PreferLongRange);
                }
            }
        }

        private bool TryValidateCapture(
            in C3ScheduledAttackCommand command,
            DynamicBuffer<C3AttackCommandMember> members)
        {
            memberEntities.Clear();
            if (!entitiesById.TryGetValue(
                    command.TargetEntityId,
                    out Entity target) ||
                !EntityManager.HasComponent<C3LifeState>(target) ||
                !EntityManager.GetComponentData<C3LifeState>(target).IsAlive ||
                EntityManager.HasComponent<C3Interior>(target) ||
                !EntityManager.HasComponent<WorldEntityOwner>(target) ||
                members.Length == 0)
            {
                return false;
            }

            for (int index = 0; index < members.Length; index++)
            {
                if (!entitiesById.TryGetValue(
                        members[index].EntityId,
                        out Entity captor) ||
                    captor == target ||
                    !EntityManager.HasComponent<C3LifeState>(captor) ||
                    !EntityManager.GetComponentData<C3LifeState>(captor).IsAlive ||
                    EntityManager.HasComponent<C3Interior>(captor) ||
                    !EntityManager.HasComponent<WorldEntityOwner>(captor) ||
                    (EntityManager.GetComponentData<WorldEntityOwner>(captor)
                         .SlotId.Value != command.PlayerSlot))
                {
                    memberEntities.Clear();
                    return false;
                }

                memberEntities.Add(captor);
            }

            return true;
        }

        private bool TryExecuteMineGather(
            in C3ScheduledGatherCommand command,
            DynamicBuffer<C3GatherCommandMember> members,
            Entity mine)
        {
            mineCandidates.Clear();
            if (members.Length == 0 ||
                !C3MineAuthority.IsCompletedBoundMine(
                    EntityManager,
                    mine,
                    command.PlayerSlot) ||
                navigationMaps.CalculateEntityCount() != 1 ||
                !C3NavigationTopologyQueries.TryGetSnapshot(
                    EntityManager,
                    out C3NavigationTopologySnapshot topology))
            {
                return false;
            }

            C3ConstructionSite site = EntityManager.GetComponentData<
                C3ConstructionSite>(mine);
            if (!entitiesById.TryGetValue(
                    site.BoundDepositEntityId,
                    out Entity deposit) ||
                !EntityManager.HasComponent<C3ResourceDeposit>(deposit))
            {
                return false;
            }

            C3MineRuntime runtime = EntityManager.GetComponentData<C3MineRuntime>(
                mine);
            C3ResourceDeposit resource = EntityManager.GetComponentData<
                C3ResourceDeposit>(deposit);
            ulong mineId = EntityManager.GetComponentData<WorldEntityIdentity>(
                mine).Id.Value;
            if (resource.Kind != runtime.ResourceKind ||
                resource.ClaimedByEntityId != mineId)
            {
                return false;
            }

            int available = runtime.Capacity -
                EntityManager.GetBuffer<C3MineOccupant>(mine).Length -
                EntityManager.GetBuffer<C3MineReservedWorker>(mine).Length;
            if (available <= 0)
            {
                return true;
            }

            C3NationUnitCatalog gameplayCatalog =
                C3WorldCatalogAccess.Get(EntityManager).NationUnits;
            C3NavigationMap navigationMap = navigationMaps.GetSingleton<
                C3NavigationMap>();
            C3NavigationObstacleSystem obstacles = World
                .GetExistingSystemManaged<C3NavigationObstacleSystem>();
            if (!navigationMap.Blob.IsCreated || obstacles == null)
            {
                return false;
            }

            DynamicBuffer<C3MineExitPoint> minePoints = EntityManager.GetBuffer<
                C3MineExitPoint>(mine);
            float2 approach = C3MineAuthority.WorldPoint(
                EntityManager,
                mine,
                minePoints.Length - 1).xz;
            ref C3NavigationMapBlob map = ref navigationMap.Blob.Value;
            using C3NavigationStaticPathWorkspace pathfinder = new(
                math.max(1, topology.Zones.Length),
                checked(map.Width * map.Height),
                Allocator.Temp);
            using NativeList<float2> waypoints = new(Allocator.Temp);
            for (int index = 0; index < members.Length; index++)
            {
                ulong workerId = members[index].EntityId;
                if (workerId == mineId ||
                    !entitiesById.TryGetValue(workerId, out Entity worker) ||
                    !C3OrderCommands.CanGather(EntityManager, worker) ||
                    EntityManager.HasComponent<C3ExitCorridor>(worker) ||
                    EntityManager.HasComponent<C3TransportCorridor>(worker) ||
                    !EntityManager.HasComponent<C3LifeState>(worker) ||
                    !EntityManager.GetComponentData<C3LifeState>(worker).IsAlive ||
                    !EntityManager.HasComponent<WorldEntityOwner>(worker) ||
                    EntityManager.GetComponentData<WorldEntityOwner>(worker)
                        .SlotId.Value != command.PlayerSlot ||
                    EntityManager.HasComponent<C3MineReservation>(worker) ||
                    EntityManager.HasComponent<C3Interior>(worker) ||
                    EntityManager.HasComponent<C3MineCorridor>(worker) ||
                    !C3MineAuthority.IsPeasant(
                        EntityManager,
                        worker,
                        gameplayCatalog))
                {
                    continue;
                }

                float2 start = EntityManager.GetComponentData<LocalTransform>(
                    worker).Position.xz;
                // A worker out of a full mine can stand on the mine's own
                // edge, where its exit walk ends: its walk in starts where
                // the path system moves it off the edge, so plan from there.
                if (C3NavigationTargetResolution.TryResolveStart(
                        ref map,
                        topology,
                        obstacles.DynamicTags,
                        start,
                        C3NavigationTraversalProfiles.Land,
                        out float2 resolvedStart,
                        out _))
                {
                    start = resolvedStart;
                }

                waypoints.Clear();
                C3NavigationStaticPathResult path = pathfinder.FindLandPath(
                    ref map,
                    topology,
                    obstacles.DynamicTags,
                    start,
                    approach,
                    waypoints);
                if (!path.HasPath)
                {
                    continue;
                }

                // A Shift order leaves units reserved for another container.
                int inside = C3InsideReservation.Count(EntityManager, entitiesById, worker);
                if (inside > 0 && command.QueueMode == C3OrderQueueMode.Append)
                {
                    continue;
                }

                float distance = PathDistance(start, approach, waypoints);
                mineCandidates.Add(new C3MineAdmissionCandidate(
                    worker,
                    workerId,
                    distance + 100000f * inside));
            }

            mineCandidates.Sort(static (left, right) =>
            {
                int key = left.Key.CompareTo(right.Key);
                return key != 0 ? key : left.WorkerId.CompareTo(right.WorkerId);
            });
            int accepted = math.min(available, mineCandidates.Count);
            for (int index = 0; index < accepted; index++)
            {
                C3MineAuthority.TryQueueAdmission(
                    EntityManager,
                    mine,
                    mineCandidates[index].Worker,
                    command.PlayerSlot,
                    gameplayCatalog);
            }

            return true;
        }

        private static float PathDistance(
            float2 start,
            float2 target,
            NativeList<float2> waypoints)
        {
            float result = 0f;
            float2 previous = start;
            for (int index = 0; index < waypoints.Length; index++)
            {
                result += math.distance(previous, waypoints[index]);
                previous = waypoints[index];
            }

            return result + math.distance(previous, target);
        }

        private bool TryValidateSurfaceGather(
            in C3ScheduledGatherCommand command,
            DynamicBuffer<C3GatherCommandMember> members,
            out float2 targetPosition,
            out C3ResourceKind resourceKind)
        {
            memberEntities.Clear();
            if (!entitiesById.TryGetValue(
                    command.TargetEntityId,
                    out Entity target) ||
                 !EntityManager.Exists(target) ||
                 !EntityManager.HasComponent<LocalTransform>(target) ||
                 !EntityManager.HasComponent<C3SurfaceResource>(target) ||
                 members.Length == 0)
            {
                targetPosition = default;
                resourceKind = default;
                return false;
            }

            C3SurfaceResource resource = EntityManager.GetComponentData<
                C3SurfaceResource>(target);
            if (!resource.IsAvailable)
            {
                targetPosition = default;
                resourceKind = default;
                return false;
            }

            targetPosition = EntityManager.GetComponentData<LocalTransform>(
                target).Position.xz;
            resourceKind = resource.Kind;
            for (int index = 0; index < members.Length; index++)
            {
                if (members[index].EntityId == command.TargetEntityId ||
                    !entitiesById.TryGetValue(
                        members[index].EntityId,
                        out Entity member) ||
                     !C3OrderCommands.CanGather(EntityManager, member) ||
                     EntityManager.HasComponent<C3ExitCorridor>(member) ||
                    EntityManager.HasComponent<C3TransportCorridor>(member) ||
                     !EntityManager.HasComponent<C3SurfaceGatherer>(member) ||
                     !EntityManager.HasComponent<C3SurfaceWorkerCargo>(member) ||
                    !EntityManager.HasComponent<C3LifeState>(member) ||
                    !EntityManager.GetComponentData<C3LifeState>(member).IsAlive ||
                    !EntityManager.HasComponent<WorldEntityOwner>(member) ||
                    (EntityManager.GetComponentData<WorldEntityOwner>(member)
                         .SlotId.Value != command.PlayerSlot))
                {
                    targetPosition = default;
                    resourceKind = default;
                    memberEntities.Clear();
                    return false;
                }

                memberEntities.Add(member);
            }

            return true;
        }

        private readonly struct C3MineAdmissionCandidate
        {
            public C3MineAdmissionCandidate(
                Entity worker,
                ulong workerId,
                float key)
            {
                Worker = worker;
                WorkerId = workerId;
                Key = key;
            }

            public Entity Worker { get; }
            public ulong WorkerId { get; }
            public float Key { get; }
        }

        private ulong CurrentTick()
        {
            return SystemAPI.GetSingleton<C3SimulationClock>().Tick;
        }

        private static ProfilerCounterValue<int> Counter(string name) =>
            new(
                ProfilerCategory.Scripts,
                name,
                ProfilerMarkerDataUnit.Count,
                ProfilerCounterOptions.FlushOnEndOfFrame |
                ProfilerCounterOptions.ResetToZeroOnFlush);

        private readonly struct C3ReadyAuthorityCommand
        {
            public C3ReadyAuthorityCommand(Entity entity, C3ScheduledCommand header)
            {
                Entity = entity;
                Header = header;
            }

            public Entity Entity { get; }
            public C3ScheduledCommand Header { get; }
        }

        private sealed class C3ReadyAuthorityCommandComparer :
            IComparer<C3ReadyAuthorityCommand>
        {
            public static readonly C3ReadyAuthorityCommandComparer Instance = new();

            public int Compare(
                C3ReadyAuthorityCommand left,
                C3ReadyAuthorityCommand right)
            {
                int sequence = left.Header.Sequence.CompareTo(right.Header.Sequence);
                return sequence != 0
                    ? sequence
                    : new C3EntityComparer().Compare(left.Entity, right.Entity);
            }
        }
    }
}
