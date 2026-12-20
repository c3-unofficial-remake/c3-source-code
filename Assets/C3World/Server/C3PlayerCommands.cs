// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;

namespace C3World
{
    // Where admission enqueues one owner slot's share of a command.
    internal readonly struct C3CommandIntake
    {
        public C3CommandIntake(Unity.Entities.EntityManager entities, uint slot, IReadOnlyList<WorldEntityId> owned,
            ulong tick, C3ReplyAddress reply)
        {
            Entities = entities;
            Slot = slot;
            Owned = owned;
            Tick = tick;
            Reply = reply;
        }

        public Unity.Entities.EntityManager Entities { get; }
        public uint Slot { get; }

        // The named entities of the command that this slot owns.
        public IReadOnlyList<WorldEntityId> Owned { get; }
        public ulong Tick { get; }

        // The sender's address, for a kind whose execution replies.
        public C3ReplyAddress Reply { get; }
    }

    // What admission and the match file's actions know of one player command
    // kind; every kind has exactly one.
    internal sealed class C3PlayerCommand
    {
        internal delegate object ReadBody(ref C3WireReader reader, C3WorldCatalogs catalogs);

        internal delegate void WriteBody(object command, ref C3WireWriter writer, C3WorldCatalogs catalogs);

        internal delegate bool EnqueueShare(in C3CommandIntake intake, object command,
            ref C3AuthorityCommandSequence sequence);

        public C3PlayerCommand(C3NetworkPacketKind packet, C3ActionKind action, C3AuthorityCommandKind authority,
            Type payload, bool country,
            bool economy, bool forCountryAlone, bool keepsGone, ReadBody read, WriteBody write,
            Func<object, WorldEntityId[]> named, Func<object, WorldEntityId> target,
            Func<C3AuthorityCommandReceiverSystem, object, bool> inBounds,
            Func<C3AuthorityCommandReceiverSystem, object, WorldEntityId, bool> eligible, EnqueueShare enqueue)
        {
            Packet = packet;
            Action = action;
            Authority = authority;
            Payload = payload;
            Country = country;
            Economy = economy;
            ForCountryAlone = forCountryAlone;
            KeepsGone = keepsGone;
            Read = read;
            Write = write;
            Named = named;
            Target = target;
            InBounds = inBounds;
            Eligible = eligible;
            Enqueue = enqueue;
        }

        public C3NetworkPacketKind Packet { get; }
        public C3ActionKind Action { get; }

        // The authority command kind it schedules.
        public C3AuthorityCommandKind Authority { get; }
        public Type Payload { get; }

        // Acts for one country, whose slot the packet names after the
        // request id; the sender must control it.
        public bool Country { get; }

        // Owes its sender an economy reply for every part it schedules, or
        // one refusal for all of it.
        public bool Economy { get; }

        // Names no entity: it acts for its country alone.
        public bool ForCountryAlone { get; }

        // A named entity gone in flight leaves the rest to run: its part
        // answers for itself when it executes.
        public bool KeepsGone { get; }

        public ReadBody Read { get; }
        public WriteBody Write { get; }

        // The entities the command acts with; they must be the sender's.
        public Func<object, WorldEntityId[]> Named { get; }

        // The entity the command acts on, if any; default when none.
        public Func<object, WorldEntityId> Target { get; }

        // Whether every position, id and formation it names exists in the
        // world; a command outside refuses whole.
        public Func<C3AuthorityCommandReceiverSystem, object, bool> InBounds { get; }

        // Whether one of the sender's named entities may take this command.
        public Func<C3AuthorityCommandReceiverSystem, object, WorldEntityId, bool> Eligible { get; }

        // Schedules one owner slot's share; false when the share is malformed.
        public EnqueueShare Enqueue { get; }
    }

    internal static class C3PlayerCommands
    {
        private delegate T ReadBody<T>(ref C3WireReader reader, C3WorldCatalogs catalogs);

        private delegate void WriteBody<T>(T command, ref C3WireWriter writer, C3WorldCatalogs catalogs);

        private delegate bool EnqueueShare<T>(in C3CommandIntake intake, T command,
            ref C3AuthorityCommandSequence sequence);

        public static readonly IReadOnlyList<C3PlayerCommand> All = new[]
        {
            Of<C3MoveFormationCommand>(C3NetworkPacketKind.MoveFormationCommand, C3ActionKind.Move,
                C3AuthorityCommandKind.Move,
                (ref C3WireReader reader, C3WorldCatalogs _) => C3MoveFormationCommandCodec.Unmarshal(ref reader),
                (C3MoveFormationCommand move, ref C3WireWriter writer, C3WorldCatalogs _) =>
                    C3MoveFormationCommandCodec.Marshal(move, ref writer),
                move => move.EntityIds,
                (in C3CommandIntake intake, C3MoveFormationCommand move, ref C3AuthorityCommandSequence sequence) =>
                    C3AuthorityFormationMoveIngress.TryEnqueue(intake.Entities, intake.Slot, intake.Owned,
                        move.TargetPosition, move.TargetDirection, intake.Tick, ref sequence, move.QueueMode,
                        move.AttackMove, move.AttackPoint, move.FormationDefinitionId, move.Patrol,
                        move.CenterOnFirstRow, move.OnPoint, move.KeepFacing, move.LoosePosition, move.LooseFacing),
                inBounds: (receiver, move) => receiver.PositionOnMap(move.TargetPosition) &&
                    (move.FormationDefinitionId == 0 || receiver.ValidFormation(move.FormationDefinitionId)),
                eligible: (receiver, move, id) => !move.AttackPoint || receiver.GroundFireAllowed(id)),
            Of<C3AttackEntitiesCommand>(C3NetworkPacketKind.AttackEntitiesCommand, C3ActionKind.Attack,
                C3AuthorityCommandKind.Attack,
                (ref C3WireReader reader, C3WorldCatalogs _) => C3AttackEntitiesCommandCodec.Unmarshal(ref reader),
                (C3AttackEntitiesCommand attack, ref C3WireWriter writer, C3WorldCatalogs _) =>
                    C3AttackEntitiesCommandCodec.Marshal(attack, ref writer),
                attack => attack.EntityIds,
                (in C3CommandIntake intake, C3AttackEntitiesCommand attack, ref C3AuthorityCommandSequence sequence) =>
                    C3AuthorityAttackIngress.TryEnqueue(intake.Entities, intake.Slot, intake.Owned,
                        attack.TargetEntityId, attack.QueueMode, intake.Tick, ref sequence,
                        preferLongRange: attack.PreferLongRange),
                target: attack => attack.TargetEntityId,
                inBounds: (receiver, attack) => receiver.Exists(attack.TargetEntityId)),
            Of<C3CombatEntitiesCommand>(C3NetworkPacketKind.CombatEntitiesCommand, C3ActionKind.Combat,
                C3AuthorityCommandKind.Attack,
                (ref C3WireReader reader, C3WorldCatalogs _) => C3CombatEntitiesCommandCodec.Unmarshal(ref reader),
                (C3CombatEntitiesCommand combat, ref C3WireWriter writer, C3WorldCatalogs _) =>
                    C3CombatEntitiesCommandCodec.Marshal(combat, ref writer),
                combat => combat.EntityIds,
                (in C3CommandIntake intake, C3CombatEntitiesCommand combat, ref C3AuthorityCommandSequence sequence) =>
                    C3AuthorityAttackIngress.TryEnqueue(intake.Entities, intake.Slot, intake.Owned,
                        combat.TargetEntityId, combat.QueueMode, intake.Tick, ref sequence, combat.Kind,
                        reply: intake.Reply),
                target: combat => combat.TargetEntityId,
                inBounds: (receiver, combat) =>
                    !combat.TargetEntityId.IsValid || receiver.Exists(combat.TargetEntityId)),
            Of<C3GatherEntitiesCommand>(C3NetworkPacketKind.GatherEntitiesCommand, C3ActionKind.Gather,
                C3AuthorityCommandKind.Gather,
                (ref C3WireReader reader, C3WorldCatalogs _) => C3GatherEntitiesCommandCodec.Unmarshal(ref reader),
                (C3GatherEntitiesCommand gather, ref C3WireWriter writer, C3WorldCatalogs _) =>
                    C3GatherEntitiesCommandCodec.Marshal(gather, ref writer),
                gather => gather.EntityIds,
                (in C3CommandIntake intake, C3GatherEntitiesCommand gather, ref C3AuthorityCommandSequence sequence) =>
                    C3AuthorityGatherIngress.TryEnqueue(intake.Entities, intake.Slot, intake.Owned,
                        gather.TargetEntityId, gather.QueueMode, intake.Tick, ref sequence),
                inBounds: (receiver, gather) => receiver.Exists(gather.TargetEntityId)),
            Of<C3DeleteEntitiesCommand>(C3NetworkPacketKind.DeleteEntitiesCommand, C3ActionKind.Delete,
                C3AuthorityCommandKind.DeleteEntities,
                (ref C3WireReader reader, C3WorldCatalogs _) => C3DeleteEntitiesCommandCodec.Unmarshal(ref reader),
                (C3DeleteEntitiesCommand delete, ref C3WireWriter writer, C3WorldCatalogs _) =>
                    C3DeleteEntitiesCommandCodec.Marshal(delete, ref writer),
                delete => delete.EntityIds,
                (in C3CommandIntake intake, C3DeleteEntitiesCommand _, ref C3AuthorityCommandSequence sequence) =>
                    C3AuthorityDeletionIngress.TryEnqueue(intake.Entities, intake.Slot, intake.Owned, intake.Tick,
                        ref sequence)),
            Of<C3ConstructBuildingCommand>(C3NetworkPacketKind.ConstructBuildingCommand, C3ActionKind.Construct,
                C3AuthorityCommandKind.Construction,
                (ref C3WireReader reader, C3WorldCatalogs catalogs) =>
                    C3ConstructBuildingCommandCodec.Unmarshal(ref reader, catalogs),
                (C3ConstructBuildingCommand construct, ref C3WireWriter writer, C3WorldCatalogs catalogs) =>
                    C3ConstructBuildingCommandCodec.Marshal(construct, catalogs, ref writer),
                construct => construct.Builders,
                (in C3CommandIntake intake, C3ConstructBuildingCommand construct,
                    ref C3AuthorityCommandSequence sequence) =>
                    C3AuthorityConstructionIngress.TryEnqueue(intake.Entities, intake.Slot, intake.Owned,
                        construct.Definition, construct.Target.Kind, construct.Target.GroundPosition,
                        construct.Target.DepositEntityId.Value, intake.Tick, ref sequence, intake.Reply,
                        construct.QueueMode, construct.Target.WallCells, construct.Target.Sites),
                country: true, economy: true,
                inBounds: (receiver, construct) => construct.Target.Kind switch
                {
                    C3ConstructionTargetKind.Ground => receiver.PositionOnMap(construct.Target.GroundPosition),
                    C3ConstructionTargetKind.WallLine => receiver.ValidWall(construct.Target.WallCells),
                    C3ConstructionTargetKind.Sites => receiver.ValidSites(construct.Target.Sites),
                    _ => receiver.Exists(construct.Target.DepositEntityId)
                }),
            Of<C3AuthorityCommandReceiverSystem.CancelConstruction>(C3NetworkPacketKind.CancelConstructionCommand,
                C3ActionKind.CancelConstruction,
                C3AuthorityCommandKind.CancelConstruction,
                (ref C3WireReader reader, C3WorldCatalogs _) =>
                {
                    ulong host = reader.ReadVarUInt64();
                    reader.EnsureComplete();
                    if (host == 0) throw new C3WireFormatException("Invalid construction cancellation.");
                    return new C3AuthorityCommandReceiverSystem.CancelConstruction(host);
                },
                (C3AuthorityCommandReceiverSystem.CancelConstruction cancel, ref C3WireWriter writer,
                    C3WorldCatalogs _) => writer.WriteVarUInt64(cancel.Host),
                cancel => new[] { new WorldEntityId(cancel.Host) },
                (in C3CommandIntake intake, C3AuthorityCommandReceiverSystem.CancelConstruction cancel,
                    ref C3AuthorityCommandSequence sequence) =>
                {
                    if (sequence.Next == ulong.MaxValue)
                        throw new C3WireFormatException("Invalid construction cancellation.");
                    C3ScheduledCommands.Enqueue(intake.Entities, intake.Tick, ref sequence,
                        C3AuthorityCommandKind.CancelConstruction,
                        new C3ScheduledCancelConstructionCommand { HostId = cancel.Host, PlayerSlot = intake.Slot },
                        reply: intake.Reply);
                    return true;
                },
                economy: true),
            Of<C3ProductionCommand>(C3NetworkPacketKind.ProductionCommand, C3ActionKind.Production,
                C3AuthorityCommandKind.Production,
                (ref C3WireReader reader, C3WorldCatalogs catalogs) =>
                    C3ProductionCommandCodec.Unmarshal(ref reader, catalogs),
                (C3ProductionCommand production, ref C3WireWriter writer, C3WorldCatalogs catalogs) =>
                    C3ProductionCommandCodec.Marshal(production, catalogs, ref writer),
                production => production.Producers,
                (in C3CommandIntake intake, C3ProductionCommand production, ref C3AuthorityCommandSequence sequence) =>
                    C3AuthorityProductionIngress.TryEnqueue(intake.Entities, intake.Slot, production, intake.Tick,
                        ref sequence, intake.Reply),
                country: true, economy: true, keepsGone: true,
                inBounds: (receiver, production) => production.Kind != C3ProductionCommandKind.SetRallyPoint ||
                    receiver.PositionOnMap(production.RallyPoint)),
            Of<C3ResearchCommand>(C3NetworkPacketKind.ResearchCommand, C3ActionKind.Research,
                C3AuthorityCommandKind.Research,
                (ref C3WireReader reader, C3WorldCatalogs catalogs) =>
                    C3ResearchCommandCodec.Unmarshal(ref reader, catalogs),
                (C3ResearchCommand research, ref C3WireWriter writer, C3WorldCatalogs catalogs) =>
                    C3ResearchCommandCodec.Marshal(research, catalogs, ref writer),
                research => research.Hosts,
                (in C3CommandIntake intake, C3ResearchCommand research, ref C3AuthorityCommandSequence sequence) =>
                    C3AuthorityResearchIngress.TryEnqueue(intake.Entities, intake.Slot, research, intake.Tick,
                        ref sequence, intake.Reply),
                country: true, economy: true),
            Of<C3MarketTradeCommand>(C3NetworkPacketKind.MarketTradeCommand, C3ActionKind.MarketTrade,
                C3AuthorityCommandKind.MarketTrade,
                (ref C3WireReader reader, C3WorldCatalogs _) => C3MarketCodec.UnmarshalTrade(ref reader),
                (C3MarketTradeCommand trade, ref C3WireWriter writer, C3WorldCatalogs _) =>
                    C3MarketCodec.Marshal(trade, ref writer),
                trade => new[] { trade.Market },
                (in C3CommandIntake intake, C3MarketTradeCommand trade, ref C3AuthorityCommandSequence sequence) =>
                    C3AuthorityMarketIngress.TryEnqueue(intake.Entities, intake.Slot, trade, intake.Tick,
                        ref sequence, intake.Reply),
                country: true, economy: true),
            Of<C3ResourceTransferCommand>(C3NetworkPacketKind.ResourceTransferCommand, C3ActionKind.ResourceTransfer,
                C3AuthorityCommandKind.ResourceTransfer,
                (ref C3WireReader reader, C3WorldCatalogs _) => C3ResourceTransferCodec.Read(ref reader),
                (C3ResourceTransferCommand transfer, ref C3WireWriter writer, C3WorldCatalogs _) =>
                    C3ResourceTransferCodec.Marshal(transfer, ref writer),
                _ => Array.Empty<WorldEntityId>(),
                (in C3CommandIntake intake, C3ResourceTransferCommand transfer,
                    ref C3AuthorityCommandSequence sequence) =>
                    C3ResourceTransfer.Enqueue(intake.Entities, intake.Slot, transfer, intake.Tick, ref sequence,
                        intake.Reply),
                country: true, economy: true, forCountryAlone: true),
            Of<C3AuthorityCommandReceiverSystem.SquadCreation>(C3NetworkPacketKind.CreateSquadCommand,
                C3ActionKind.CreateSquad,
                C3AuthorityCommandKind.CreateSquad,
                (ref C3WireReader reader, C3WorldCatalogs catalogs) =>
                {
                    ulong officer = reader.ReadVarUInt64();
                    int formation = reader.ReadInt32();
                    C3NationUnitId troop = C3CatalogWire.ReadObject(ref reader, catalogs);
                    WorldEntityId[] members = C3SquadMembersCodec.Read(ref reader);
                    reader.EnsureComplete();
                    if (officer == 0 || formation <= 0)
                        throw new C3WireFormatException("Invalid squad creation command.");
                    return new C3AuthorityCommandReceiverSystem.SquadCreation(officer, formation, troop, members);
                },
                (C3AuthorityCommandReceiverSystem.SquadCreation squad, ref C3WireWriter writer,
                    C3WorldCatalogs catalogs) =>
                {
                    writer.WriteVarUInt64(squad.Officer);
                    writer.WriteInt32(squad.Formation);
                    C3CatalogWire.WriteObject(ref writer, catalogs, squad.Troop);
                    C3SquadMembersCodec.Write(squad.Members, ref writer);
                },
                squad => new[] { new WorldEntityId(squad.Officer) },
                (in C3CommandIntake intake, C3AuthorityCommandReceiverSystem.SquadCreation squad,
                    ref C3AuthorityCommandSequence sequence) =>
                {
                    if (sequence.Next == ulong.MaxValue)
                        throw new C3WireFormatException("Invalid squad creation command.");
                    C3ScheduledCommands.Enqueue(intake.Entities, intake.Tick, ref sequence,
                        C3AuthorityCommandKind.CreateSquad,
                        new C3ScheduledSquadCreation
                        {
                            OfficerId = squad.Officer, FormationId = squad.Formation,
                            Troop = C3WorldCatalogAccess.Get(intake.Entities).Match.IndexOrNone(squad.Troop),
                            PlayerSlot = intake.Slot
                        },
                        squad.Members, id => new C3FormationMoveMember { EntityId = id },
                        reply: intake.Reply);
                    return true;
                },
                inBounds: (receiver, squad) => receiver.ValidFormation(squad.Formation))
        };

        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly Dictionary<C3NetworkPacketKind, C3PlayerCommand> ByPacket = Index(command => command.Packet);
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly Dictionary<Type, C3PlayerCommand> ByPayload = Index(command => command.Payload);

        public static bool TryGet(C3NetworkPacketKind packet,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out C3PlayerCommand? command) =>
            ByPacket.TryGetValue(packet, out command);

        public static C3PlayerCommand Of(object payload) =>
            payload != null && ByPayload.TryGetValue(payload.GetType(), out C3PlayerCommand? command)
                ? command
                : throw new ArgumentException("Unsupported player command.", nameof(payload));

        private static Dictionary<TKey, C3PlayerCommand> Index<TKey>(Func<C3PlayerCommand, TKey> key)
        {
            Dictionary<TKey, C3PlayerCommand> index = new();
            foreach (C3PlayerCommand command in All) index.Add(key(command), command);
            return index;
        }

        private static C3PlayerCommand Of<T>(C3NetworkPacketKind packet, C3ActionKind action,
            C3AuthorityCommandKind authority, ReadBody<T> read,
            WriteBody<T> write, Func<T, WorldEntityId[]> named, EnqueueShare<T> enqueue, bool country = false,
            bool economy = false, bool forCountryAlone = false, bool keepsGone = false,
            Func<T, WorldEntityId>? target = null,
            Func<C3AuthorityCommandReceiverSystem, T, bool>? inBounds = null,
            Func<C3AuthorityCommandReceiverSystem, T, WorldEntityId, bool>? eligible = null) where T : notnull
        {
            Func<object, WorldEntityId> targetOf = _ => default;
            if (target != null) targetOf = command => target((T)command);
            Func<C3AuthorityCommandReceiverSystem, object, bool> inBoundsOf = (_, _) => true;
            if (inBounds != null) inBoundsOf = (receiver, command) => inBounds(receiver, (T)command);
            Func<C3AuthorityCommandReceiverSystem, object, WorldEntityId, bool> eligibleOf = (_, _, _) => true;
            if (eligible != null) eligibleOf = (receiver, command, id) => eligible(receiver, (T)command, id);
            return new C3PlayerCommand(packet, action, authority, typeof(T), country, economy, forCountryAlone, keepsGone,
                (ref C3WireReader reader, C3WorldCatalogs catalogs) => read(ref reader, catalogs),
                (object command, ref C3WireWriter writer, C3WorldCatalogs catalogs) =>
                    write((T)command, ref writer, catalogs),
                command => named((T)command), targetOf, inBoundsOf, eligibleOf,
                (in C3CommandIntake intake, object command, ref C3AuthorityCommandSequence sequence) =>
                    enqueue(intake, (T)command, ref sequence));
        }
    }
}
