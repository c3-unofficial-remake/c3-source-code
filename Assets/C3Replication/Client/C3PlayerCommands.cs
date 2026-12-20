// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Profiling;
using C3World;

namespace C3Replication
{
    public enum PlayerCommandSubmissionResult : byte
    {
        Queued,
        SessionInactive,
        TransportUnavailable,
        BootstrapUnavailable,
        ReplicationUnavailable,
        InvalidMemberList,
        InvalidDestination,
        InvalidDirection,
        InvalidFormationDefinition,
        InvalidTarget,
        PayloadTooLarge
    }

    public sealed class PlayerCommandGateway
    {
        [C3Runtime.C3ProcessShared("a profiler counter, which sums across worlds by nature")]
        private static ProfilerCounterValue<int> MoveCommandsSubmitted =
            new(
                ProfilerCategory.Scripts,
                "C3 Move Commands Submitted",
                ProfilerMarkerDataUnit.Count,
                ProfilerCounterOptions.FlushOnEndOfFrame |
                    ProfilerCounterOptions.ResetToZeroOnFlush);

        private readonly World world;

        // Every command starts with a request id; economy replies and command
        // rejections name it.
        public ulong LastRequestId { get; private set; }
        // Issued commands are private presentation markers, even if the authority
        // later rejects them. Gameplay still records replicated results only.
        internal event Action<ulong>? Submitted;
        private readonly Func<bool> isSessionActive;

        private ulong NextRequestId() => checked(++LastRequestId);

        private delegate void CommandWriter(ref C3WireWriter writer);

        private PlayerCommandSubmissionResult CheckReady(bool needsBootstrap = true)
        {
            if (!world.IsCreated ||
                !C3ClientTransportBridge.TryGet(world, out C3ClientTransportControl? transport) ||
                transport?.IsConnected != true)
                return PlayerCommandSubmissionResult.TransportUnavailable;
            if (needsBootstrap &&
                world.GetExistingSystemManaged<C3ClientContentStreamingSystem>()?.Bootstrap == null)
                return PlayerCommandSubmissionResult.BootstrapUnavailable;
            if (world.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>()?.IsReady != true)
                return PlayerCommandSubmissionResult.ReplicationUnavailable;
            return PlayerCommandSubmissionResult.Queued;
        }

        private static PlayerCommandSubmissionResult CopyUniqueMembers(
            IReadOnlyList<WorldEntityId>? entityIds,
            int maximumCount,
            out WorldEntityId[] members,
            WorldEntityId disallowed = default,
            bool requireTarget = false,
            PlayerCommandSubmissionResult overLimit = PlayerCommandSubmissionResult.PayloadTooLarge)
        {
            members = Array.Empty<WorldEntityId>();
            if (entityIds == null || entityIds.Count == 0)
                return PlayerCommandSubmissionResult.InvalidMemberList;
            if (requireTarget && !disallowed.IsValid)
                return PlayerCommandSubmissionResult.InvalidTarget;
            if (entityIds.Count > maximumCount)
                return overLimit;

            members = new WorldEntityId[entityIds.Count];
            HashSet<ulong> unique = new(entityIds.Count);
            for (int index = 0; index < members.Length; index++)
            {
                WorldEntityId member = entityIds[index];
                if (!member.IsValid || member == disallowed || !unique.Add(member.Value))
                    return PlayerCommandSubmissionResult.InvalidMemberList;
                members[index] = member;
            }
            return PlayerCommandSubmissionResult.Queued;
        }

        private PlayerCommandSubmissionResult SendCommand(
            C3NetworkPacketKind kind,
            int capacity,
            CommandWriter write,
            uint targetSlot = 0,
            bool checkFit = false,
            Func<PlayerCommandSubmissionResult>? split = null,
            Action? onQueued = null)
        {
            C3WireWriter writer = new(capacity, Allocator.Temp);
            try
            {
                writer.WriteVarUInt64(NextRequestId());
                if (targetSlot != 0) writer.WriteVarUInt32(targetSlot);
                write(ref writer);
                if ((checkFit || split != null) && !C3NetworkBatcher.Fits(writer.Length))
                    return split != null ? split() : PlayerCommandSubmissionResult.PayloadTooLarge;
                C3NetworkOutbox.Enqueue(
                    world.EntityManager,
                    kind,
                    C3NetworkTarget.Server,
                    0,
                    ref writer);
            }
            finally
            {
                writer.Dispose();
            }

            onQueued?.Invoke();
            Submitted?.Invoke(LastRequestId);
            return PlayerCommandSubmissionResult.Queued;
        }

        private C3CommandPredictionSystem? Predictions =>
            world.IsCreated ? world.GetExistingSystemManaged<C3CommandPredictionSystem>() : null;

        // The replicated owner of an entity: the target slot of a country
        // command acting through it. Invalid when the replica is unknown.
        public PlayerSlotId OwnerOf(WorldEntityId id)
        {
            C3ClientReplicationReceiveSystem? replication = world.IsCreated
                ? world.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>()
                : null;
            return replication != null && replication.TryGetReplicaEntity(id.Value, out Entity entity) &&
                world.EntityManager.HasComponent<WorldEntityOwner>(entity)
                    ? world.EntityManager.GetComponentData<WorldEntityOwner>(entity).SlotId
                    : default;
        }

        internal PlayerCommandGateway(
            World world,
            Func<bool> isSessionActive)
        {
            this.world = world;
            this.isSessionActive = isSessionActive;
        }

        public PlayerCommandSubmissionResult MoveFormation(
            IReadOnlyList<WorldEntityId> entityIds,
            float2 targetPosition,
            float2 targetDirection,
            bool append = false,
            int formationDefinitionId = 0,
            bool centerOnFirstRow = false,
            bool onPoint = false,
            bool keepFacing = false,
            float2 loosePosition = default,
            float2 looseFacing = default)
        {
            return MoveFormationInternal(
                entityIds, targetPosition, targetDirection, append, false,
                formationDefinitionId: formationDefinitionId, centerOnFirstRow: centerOnFirstRow, onPoint: onPoint,
                keepFacing: keepFacing, loosePosition: loosePosition, looseFacing: looseFacing);
        }

        public PlayerCommandSubmissionResult AttackMoveFormation(
            IReadOnlyList<WorldEntityId> entityIds,
            float2 targetPosition,
            float2 targetDirection,
            bool append = false,
            int formationDefinitionId = 0,
            bool centerOnFirstRow = false,
            bool onPoint = false,
            bool keepFacing = false,
            float2 loosePosition = default,
            float2 looseFacing = default)
        {
            return MoveFormationInternal(
                entityIds, targetPosition, targetDirection, append, true,
                formationDefinitionId: formationDefinitionId, centerOnFirstRow: centerOnFirstRow, onPoint: onPoint,
                keepFacing: keepFacing, loosePosition: loosePosition, looseFacing: looseFacing);
        }

        public PlayerCommandSubmissionResult AttackPointFormation(
            IReadOnlyList<WorldEntityId> entityIds,
            float2 targetPosition,
            float2 targetDirection,
            bool append = false,
            int formationDefinitionId = 0)
        {
            return MoveFormationInternal(
                entityIds, targetPosition, targetDirection, append, false, true,
                formationDefinitionId);
        }

        public PlayerCommandSubmissionResult PatrolEntities(
            IReadOnlyList<WorldEntityId> entityIds, float2 destination, bool append = false) =>
            MoveFormationInternal(entityIds, destination, new float2(0, 1), append, false, patrol: true);

        private PlayerCommandSubmissionResult MoveFormationInternal(
            IReadOnlyList<WorldEntityId> entityIds,
            float2 targetPosition,
            float2 targetDirection,
            bool append,
            bool attackMove,
            bool attackPoint = false,
            int formationDefinitionId = 0,
            bool patrol = false,
            bool centerOnFirstRow = false,
            bool onPoint = false,
            bool keepFacing = false,
            float2 loosePosition = default,
            float2 looseFacing = default)
        {
            if (!isSessionActive()) return PlayerCommandSubmissionResult.SessionInactive;
            PlayerCommandSubmissionResult check = CopyUniqueMembers(
                entityIds, C3MoveFormationCommandCodec.MaximumMemberCount, out WorldEntityId[] members);
            if (check != PlayerCommandSubmissionResult.Queued) return check;
            if (!math.all(math.isfinite(targetPosition))) return PlayerCommandSubmissionResult.InvalidDestination;
            if (formationDefinitionId < 0) return PlayerCommandSubmissionResult.InvalidFormationDefinition;
            if (!math.all(math.isfinite(targetDirection)) || math.lengthsq(targetDirection) <= 0.000001f)
                return PlayerCommandSubmissionResult.InvalidDirection;
            if (CheckReady() is var ready && ready != PlayerCommandSubmissionResult.Queued) return ready;

            C3MoveFormationCommand command = new(
                members,
                targetPosition,
                math.normalize(targetDirection),
                append ? C3OrderQueueMode.Append : C3OrderQueueMode.Replace,
                attackMove,
                attackPoint,
                formationDefinitionId, patrol, centerOnFirstRow, onPoint, keepFacing, loosePosition, looseFacing);
            // Halves would form two formations at one target.
            return SendCommand(
                C3NetworkPacketKind.MoveFormationCommand,
                32 + members.Length * 3,
                (ref C3WireWriter writer) => C3MoveFormationCommandCodec.Marshal(command, ref writer),
                checkFit: true,
                onQueued: () => MoveCommandsSubmitted.Value++);
        }

        public PlayerCommandSubmissionResult AttackEntities(
            IReadOnlyList<WorldEntityId> entityIds,
            WorldEntityId target,
            bool append = false,
            bool preferLongRange = false)
        {
            if (!isSessionActive()) return PlayerCommandSubmissionResult.SessionInactive;
            PlayerCommandSubmissionResult check = CopyUniqueMembers(
                entityIds, C3AttackEntitiesCommandCodec.MaximumMemberCount, out WorldEntityId[] members,
                disallowed: target, requireTarget: true);
            if (check != PlayerCommandSubmissionResult.Queued) return check;
            if (CheckReady() is var ready && ready != PlayerCommandSubmissionResult.Queued) return ready;

            C3AttackEntitiesCommand command = new(
                members,
                target,
                append ? C3OrderQueueMode.Append : C3OrderQueueMode.Replace,
                preferLongRange);
            return SendCommand(
                C3NetworkPacketKind.AttackEntitiesCommand,
                32 + members.Length * 3,
                (ref C3WireWriter writer) => C3AttackEntitiesCommandCodec.Marshal(command, ref writer),
                split: () => Split(entityIds, part => AttackEntities(part, target, append, preferLongRange)));
        }

        public PlayerCommandSubmissionResult GuardEntities(
            IReadOnlyList<WorldEntityId> entityIds,
            WorldEntityId target,
            bool append = false) =>
            SubmitSquadCommand(entityIds, C3CombatEntityCommandKind.Guard, target, append, requireTarget: true);

        public PlayerCommandSubmissionResult CaptureEntities(
            IReadOnlyList<WorldEntityId> entityIds,
            WorldEntityId target) =>
            SubmitSquadCommand(entityIds, C3CombatEntityCommandKind.Capture, target, requireTarget: true);

        // Members: the officer's troops and leaders as this client recruited
        // them, which the squad forms from; none leaves the server to
        // recruit.
        public PlayerCommandSubmissionResult CreateSquad(WorldEntityId officer, int formationDefinitionId,
            C3NationUnitId troop, IReadOnlyList<WorldEntityId>? members = null)
        {
            if (!isSessionActive()) return PlayerCommandSubmissionResult.SessionInactive;
            if (!officer.IsValid) return PlayerCommandSubmissionResult.InvalidMemberList;
            members ??= Array.Empty<WorldEntityId>();
            if (members.Count > C3SquadMembersCodec.MaximumMemberCount) return PlayerCommandSubmissionResult.InvalidMemberList;
            if (formationDefinitionId <= 0 || !world.IsCreated ||
                !C3WorldCatalogAccess.Get(world.EntityManager).NationUnits.TryGet(troop, out _))
                return PlayerCommandSubmissionResult.InvalidFormationDefinition;
            if (CheckReady(needsBootstrap: false) is var ready && ready != PlayerCommandSubmissionResult.Queued)
                return ready;

            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(world.EntityManager);
            return SendCommand(
                C3NetworkPacketKind.CreateSquadCommand,
                16 + members.Count * 5,
                (ref C3WireWriter writer) =>
                {
                    writer.WriteVarUInt64(officer.Value);
                    writer.WriteInt32(formationDefinitionId);
                    C3CatalogWire.WriteObject(ref writer, catalogs, troop);
                    C3SquadMembersCodec.Write(members, ref writer);
                });
        }

        // Land units walk aboard a moored ferry of their owner.
        public PlayerCommandSubmissionResult BoardTransport(IReadOnlyList<WorldEntityId> entityIds,
            WorldEntityId ferry, bool append = false)
        {
            if (!ferry.IsValid) return PlayerCommandSubmissionResult.InvalidTarget;
            return SubmitSquadCommand(entityIds, C3CombatEntityCommandKind.Board, ferry, append);
        }

        public PlayerCommandSubmissionResult DisbandSquads(IReadOnlyList<WorldEntityId> entityIds) =>
            SubmitSquadCommand(entityIds, C3CombatEntityCommandKind.DisbandSquad);

        public PlayerCommandSubmissionResult FillSquads(IReadOnlyList<WorldEntityId> entityIds) =>
            SubmitSquadCommand(entityIds, C3CombatEntityCommandKind.FillSquad);

        public PlayerCommandSubmissionResult StopUnits(IReadOnlyList<WorldEntityId> entityIds) =>
            SubmitSquadCommand(entityIds, C3CombatEntityCommandKind.Stop);

        public PlayerCommandSubmissionResult SetCombatStance(IReadOnlyList<WorldEntityId> entityIds, C3CombatEntityCommandKind kind)
        {
            if (kind is not (C3CombatEntityCommandKind.HoldPosition or C3CombatEntityCommandKind.ReleasePosition or
                C3CombatEntityCommandKind.EnableAttack or C3CombatEntityCommandKind.DisableAttack or C3CombatEntityCommandKind.CancelGuard))
                throw new ArgumentOutOfRangeException(nameof(kind));
            return SubmitSquadCommand(entityIds, kind);
        }

        private PlayerCommandSubmissionResult SubmitSquadCommand(
            IReadOnlyList<WorldEntityId> entityIds, C3CombatEntityCommandKind kind, WorldEntityId target = default,
            bool append = false, bool requireTarget = false)
        {
            if (!isSessionActive()) return PlayerCommandSubmissionResult.SessionInactive;
            if (requireTarget && !target.IsValid) return PlayerCommandSubmissionResult.InvalidTarget;
            PlayerCommandSubmissionResult check = CopyUniqueMembers(
                entityIds, C3CombatEntitiesCommandCodec.MaximumMemberCount, out WorldEntityId[] members,
                disallowed: kind == C3CombatEntityCommandKind.Guard ? default : target);
            if (check != PlayerCommandSubmissionResult.Queued) return check;
            if (CheckReady() is var ready && ready != PlayerCommandSubmissionResult.Queued) return ready;

            C3CombatEntitiesCommand command = new(
                members,
                target,
                append ? C3OrderQueueMode.Append : C3OrderQueueMode.Replace,
                kind);
            return SendCommand(
                C3NetworkPacketKind.CombatEntitiesCommand,
                32 + members.Length * 3,
                (ref C3WireWriter writer) => C3CombatEntitiesCommandCodec.Marshal(command, ref writer),
                split: () => Split(entityIds, part => SubmitSquadCommand(part, kind, target, append, requireTarget)));
        }

        // Builds for the target slot, the country whose builders these are.
        // predictedWallCells: the cells of a wall the caller's preview expects
        // laid, the only ones predicted; every cell when null.
        public PlayerCommandSubmissionResult ConstructBuilding(
            PlayerSlotId slot,
            IReadOnlyList<WorldEntityId> builders,
            C3NationUnitId definition,
            C3ConstructionTarget target,
            bool append = false,
            IReadOnlyCollection<int2>? predictedWallCells = null)
        {
            if (!isSessionActive()) return PlayerCommandSubmissionResult.SessionInactive;
            if (!C3CountryCommand.IsValidTargetSlot(slot)) return PlayerCommandSubmissionResult.InvalidTarget;
            PlayerCommandSubmissionResult check = CopyUniqueMembers(
                builders, C3ConstructBuildingCommandCodec.MaximumCommandBuilderCount, out WorldEntityId[] members,
                overLimit: PlayerCommandSubmissionResult.InvalidMemberList);
            if (check != PlayerCommandSubmissionResult.Queued) return check;

            if (!Enum.IsDefined(typeof(C3ConstructionTargetKind), target.Kind) ||
                (target.Kind == C3ConstructionTargetKind.Ground &&
                 !math.all(math.isfinite(target.GroundPosition))) ||
                (target.Kind == C3ConstructionTargetKind.WallLine &&
                 (target.WallCells.Count == 0 ||
                  target.WallCells.Count > C3ConstructBuildingCommandCodec.MaximumWallCellCount)) ||
                (target.Kind == C3ConstructionTargetKind.Sites &&
                 (target.Sites.Count == 0 || target.Sites.Count > C3ConstructBuildingCommandCodec.MaximumSiteCount ||
                  !AllFinite(target.Sites))) ||
                (target.Kind is C3ConstructionTargetKind.ResourceDeposit or
                     C3ConstructionTargetKind.ExistingBuilding &&
                 !target.DepositEntityId.IsValid))
            {
                return PlayerCommandSubmissionResult.InvalidTarget;
            }

            if (CheckReady() is var ready && ready != PlayerCommandSubmissionResult.Queued) return ready;

            C3ConstructBuildingCommand command = new(
                members,
                definition,
                target,
                append ? C3OrderQueueMode.Append : C3OrderQueueMode.Replace);
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(world.EntityManager);
            return SendCommand(
                C3NetworkPacketKind.ConstructBuildingCommand,
                64 + members.Length * 3 + target.WallCells.Count * 8 + target.Sites.Count * 8,
                (ref C3WireWriter writer) => C3ConstructBuildingCommandCodec.Marshal(command, catalogs, ref writer),
                targetSlot: slot.Value,
                checkFit: true,
                onQueued: () =>
                {
                    if (catalogs.Construction.TryGetDefinition(definition, out C3ConstructionDefinition? construction))
                        Predictions?.Construction(LastRequestId, slot, construction, target, predictedWallCells);
                });
        }

        // A command too large for one network message goes as two, each with
        // half the members: sent whole, it would cost the connection.
        internal static PlayerCommandSubmissionResult Split<T>(IReadOnlyList<T> members,
            Func<T[], PlayerCommandSubmissionResult> submit)
        {
            if (members.Count < 2) return PlayerCommandSubmissionResult.PayloadTooLarge;
            T[] all = new T[members.Count];
            for (int index = 0; index < all.Length; index++) all[index] = members[index];
            PlayerCommandSubmissionResult first = submit(all[..(all.Length / 2)]);
            return first == PlayerCommandSubmissionResult.Queued ? submit(all[(all.Length / 2)..]) : first;
        }

        private static int[] Indices(int count)
        {
            int[] indices = new int[count];
            for (int index = 0; index < count; index++) indices[index] = index;
            return indices;
        }

        private static bool AllFinite(IReadOnlyList<float2> positions)
        {
            foreach (float2 position in positions)
                if (!math.all(math.isfinite(position))) return false;
            return true;
        }

        public PlayerCommandSubmissionResult GatherEntities(
            IReadOnlyList<WorldEntityId> entityIds,
            WorldEntityId target,
            bool append = false)
        {
            if (!isSessionActive()) return PlayerCommandSubmissionResult.SessionInactive;
            PlayerCommandSubmissionResult check = CopyUniqueMembers(
                entityIds, C3GatherEntitiesCommandCodec.MaximumMemberCount, out WorldEntityId[] members,
                disallowed: target, requireTarget: true);
            if (check != PlayerCommandSubmissionResult.Queued) return check;
            if (CheckReady() is var ready && ready != PlayerCommandSubmissionResult.Queued) return ready;

            C3GatherEntitiesCommand command = new(
                members,
                target,
                append ? C3OrderQueueMode.Append : C3OrderQueueMode.Replace);
            return SendCommand(
                C3NetworkPacketKind.GatherEntitiesCommand,
                32 + members.Length * 3,
                (ref C3WireWriter writer) => C3GatherEntitiesCommandCodec.Marshal(command, ref writer),
                split: () => Split(entityIds, part => GatherEntities(part, target, append)));
        }

        public PlayerCommandSubmissionResult CancelConstruction(WorldEntityId site)
        {
            if (!isSessionActive()) return PlayerCommandSubmissionResult.SessionInactive;
            if (!site.IsValid) return PlayerCommandSubmissionResult.InvalidTarget;
            if (CheckReady(needsBootstrap: false) is var ready && ready != PlayerCommandSubmissionResult.Queued)
                return ready;
            return SendCommand(
                C3NetworkPacketKind.CancelConstructionCommand,
                24,
                (ref C3WireWriter writer) => writer.WriteVarUInt64(site.Value));
        }

        public PlayerCommandSubmissionResult DeleteEntities(
            IReadOnlyList<WorldEntityId> entityIds)
        {
            if (!isSessionActive()) return PlayerCommandSubmissionResult.SessionInactive;
            PlayerCommandSubmissionResult check = CopyUniqueMembers(
                entityIds, C3DeleteEntitiesCommandCodec.MaximumEntityCount, out WorldEntityId[] ids);
            if (check != PlayerCommandSubmissionResult.Queued) return check;
            if (CheckReady(needsBootstrap: false) is var ready && ready != PlayerCommandSubmissionResult.Queued)
                return ready;

            C3DeleteEntitiesCommand command = new(ids);
            return SendCommand(
                C3NetworkPacketKind.DeleteEntitiesCommand,
                8 + ids.Length * 3,
                (ref C3WireWriter writer) => C3DeleteEntitiesCommandCodec.Marshal(command, ref writer),
                split: () => Split(entityIds, DeleteEntities));
        }

        // Researches for the target slot, the country that owns the host.
        public PlayerCommandSubmissionResult SubmitResearch(PlayerSlotId slot, WorldEntityId host,
            C3ResearchId research, C3ResearchCommandKind kind) => SubmitResearch(slot, new[] { host }, research, kind);

        public PlayerCommandSubmissionResult SubmitResearch(PlayerSlotId slot, WorldEntityId[] hosts,
            C3ResearchId research, C3ResearchCommandKind kind)
        {
            if (!isSessionActive()) return PlayerCommandSubmissionResult.SessionInactive;
            if (!C3CountryCommand.IsValidTargetSlot(slot) || hosts.Length == 0 || !hosts.All(host => host.IsValid) ||
                !research.IsValid ||
                kind is not (C3ResearchCommandKind.Start or C3ResearchCommandKind.Cancel))
                return PlayerCommandSubmissionResult.InvalidTarget;
            if (CheckReady() is var ready && ready != PlayerCommandSubmissionResult.Queued) return ready;

            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(world.EntityManager);
            return SendCommand(
                C3NetworkPacketKind.ResearchCommand,
                128,
                (ref C3WireWriter writer) => C3ResearchCommandCodec.Marshal(
                    new C3ResearchCommand(hosts, research, kind), catalogs, ref writer),
                targetSlot: slot.Value,
                onQueued: () =>
                {
                    foreach (WorldEntityId host in hosts) Predictions?.Research(LastRequestId, host, research, kind);
                });
        }

        // Sends only a request; balances change on the authority.
        public PlayerCommandSubmissionResult SendResources(PlayerSlotId slot, C3ResourceTransferCommand transfer)
        {
            if (!isSessionActive()) return PlayerCommandSubmissionResult.SessionInactive;
            if (!C3CountryCommand.IsValidTargetSlot(slot) || !transfer.IsValid)
                return PlayerCommandSubmissionResult.InvalidTarget;
            if (CheckReady() is var ready && ready != PlayerCommandSubmissionResult.Queued) return ready;

            return SendCommand(
                C3NetworkPacketKind.ResourceTransferCommand,
                32,
                (ref C3WireWriter writer) => C3ResourceTransferCodec.Marshal(transfer, ref writer),
                targetSlot: slot.Value);
        }

        // Trades at a market of the target slot, the country that owns it.
        public PlayerCommandSubmissionResult SubmitMarketTrade(PlayerSlotId slot, C3MarketTradeCommand trade)
        {
            if (!isSessionActive()) return PlayerCommandSubmissionResult.SessionInactive;
            if (!C3CountryCommand.IsValidTargetSlot(slot) || !trade.IsValid)
                return PlayerCommandSubmissionResult.InvalidTarget;
            if (CheckReady() is var ready && ready != PlayerCommandSubmissionResult.Queued) return ready;

            return SendCommand(
                C3NetworkPacketKind.MarketTradeCommand,
                32,
                (ref C3WireWriter writer) => C3MarketCodec.Marshal(trade, ref writer),
                targetSlot: slot.Value,
                onQueued: () => Predictions?.MarketTrade(LastRequestId, trade));
        }

        // Produces for the target slot, the country that owns the producer.
        public PlayerCommandSubmissionResult SubmitProduction(
            PlayerSlotId slot,
            WorldEntityId producer,
            C3Gameplay.C3ProductionCommandKind kind,
            C3Gameplay.C3NationUnitId product = default,
            int amount = 1,
            float2 rallyPoint = default) =>
            SubmitProduction(slot, new[] { producer }, kind, product, new[] { amount }, rallyPoint);

        // Hosts of any controlled country: one command per owner, each
        // host's amount in order. Queued when every command was.
        public PlayerCommandSubmissionResult SubmitProduction(
            IReadOnlyList<(WorldEntityId Host, int Amount)> orders,
            C3Gameplay.C3ProductionCommandKind kind,
            C3Gameplay.C3NationUnitId product = default,
            float2 rallyPoint = default)
        {
            if (orders.Count == 0) return PlayerCommandSubmissionResult.InvalidTarget;
            var owners = new Dictionary<PlayerSlotId, (List<WorldEntityId> Hosts, List<int> Amounts)>();
            foreach ((WorldEntityId host, int amount) in orders)
            {
                PlayerSlotId owner = OwnerOf(host);
                if (!owners.TryGetValue(owner, out var group)) owners[owner] = group = (new(), new());
                group.Hosts.Add(host);
                group.Amounts.Add(amount);
            }

            PlayerCommandSubmissionResult result = PlayerCommandSubmissionResult.Queued;
            foreach ((PlayerSlotId owner, var group) in owners)
            {
                PlayerCommandSubmissionResult submitted = SubmitProduction(owner, group.Hosts.ToArray(), kind, product,
                    group.Amounts.ToArray(), rallyPoint);
                if (submitted != PlayerCommandSubmissionResult.Queued) result = submitted;
            }
            return result;
        }

        // One command for several producers of the slot: producers[i] takes
        // amounts[i], in order.
        public PlayerCommandSubmissionResult SubmitProduction(
            PlayerSlotId slot,
            WorldEntityId[] producers,
            C3Gameplay.C3ProductionCommandKind kind,
            C3Gameplay.C3NationUnitId product,
            int[] amounts,
            float2 rallyPoint = default)
        {
            if (!isSessionActive()) return PlayerCommandSubmissionResult.SessionInactive;

            bool amounted = kind is C3Gameplay.C3ProductionCommandKind.Enqueue or
                C3Gameplay.C3ProductionCommandKind.Cancel or C3Gameplay.C3ProductionCommandKind.Unload;
            if (!C3CountryCommand.IsValidTargetSlot(slot) || producers.Length == 0 ||
                amounts.Length != producers.Length ||
                Array.Exists(producers, producer => !producer.IsValid) ||
                !Enum.IsDefined(typeof(C3Gameplay.C3ProductionCommandKind), kind) ||
                amounted && !product.IsValid ||
                amounted && Array.Exists(amounts, amount => amount == 0 || amount < -1) ||
                kind == C3Gameplay.C3ProductionCommandKind.ReleaseMineWorkers && Array.Exists(amounts, amount => amount <= 0) ||
                kind == C3Gameplay.C3ProductionCommandKind.SetRallyPoint &&
                !math.all(math.isfinite(rallyPoint)))
            {
                return PlayerCommandSubmissionResult.InvalidTarget;
            }

            if (CheckReady() is var ready && ready != PlayerCommandSubmissionResult.Queued) return ready;

            C3ProductionCommand command = new(producers, kind, product, amounts, rallyPoint);
            C3WorldCatalogs catalogs = C3WorldCatalogAccess.Get(world.EntityManager);
            return SendCommand(
                C3NetworkPacketKind.ProductionCommand,
                64 + producers.Length * 8,
                (ref C3WireWriter writer) => C3ProductionCommandCodec.Marshal(command, catalogs, ref writer),
                targetSlot: slot.Value,
                split: () => Split(Indices(producers.Length), part => SubmitProduction(
                    slot, Array.ConvertAll(part, i => producers[i]), kind, product,
                    Array.ConvertAll(part, i => amounts[i]), rallyPoint)),
                onQueued: () =>
                {
                    for (int index = 0; index < producers.Length; index++)
                        Predictions?.Production(LastRequestId, producers[index], kind, product, amounts[index],
                            rallyPoint);
                });
        }
    }
}
