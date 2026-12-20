// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using Unity.Collections;

namespace C3World
{
    // The codes of the actions table. Append only:
    // a file stores the number, so a renumbered member misreads older files.
    internal enum C3ActionKind : byte
    {
        Move = 1,
        Attack = 2,
        Combat = 3,
        Gather = 4,
        Delete = 5,
        Construct = 6,
        CancelConstruction = 7,
        Production = 8,
        Research = 9,
        MarketTrade = 10,
        ResourceTransfer = 11,
        CreateSquad = 12,
        Chat = 13,
        Surrender = 14
    }

    internal enum C3ActionOutcome : byte
    {
        Accepted = 1,
        // Admitted for some named entities, refused for the rest.
        Partial = 2,
        Rejected = 3
    }

    internal enum C3ActionReason : byte
    {
        None = 0,
        NotJoined = 1,
        NotControlled = 2,
        UnknownEntity = 3,
        Ineligible = 4,
        Malformed = 5,
        OutOfBounds = 6,
        // Admitted, but no part of it could be scheduled.
        Refused = 7,
        RateLimited = 8
    }

    // One row of a match file's actions table: what a player or a bot asked
    // the authority for and what admission made of it. Tick is stamped by
    // the recorder that takes it.
    internal readonly struct C3MatchAction
    {
        public C3MatchAction(uint slot, bool bot, C3ActionKind kind, C3ActionOutcome outcome, C3ActionReason reason,
            byte[] body)
        {
            Slot = slot;
            Bot = bot;
            Kind = kind;
            Outcome = outcome;
            Reason = reason;
            Body = body;
        }

        // The country the action is for; 0 when the sender controls none.
        public uint Slot { get; }
        public bool Bot { get; }
        public C3ActionKind Kind { get; }
        public C3ActionOutcome Outcome { get; }
        // Why admission refused all or part of it; None when accepted.
        public C3ActionReason Reason { get; }
        // The kind's packet as the network carries it, after the request id;
        // empty for a malformed one.
        public byte[] Body { get; }
    }

    internal static class C3MatchActions
    {
        internal static C3ActionReason Reason(C3CommandRejectReason reason) => reason switch
        {
            C3CommandRejectReason.NotJoined => C3ActionReason.NotJoined,
            C3CommandRejectReason.NotControlled => C3ActionReason.NotControlled,
            C3CommandRejectReason.UnknownEntity => C3ActionReason.UnknownEntity,
            C3CommandRejectReason.Ineligible => C3ActionReason.Ineligible,
            _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, null)
        };

        // A command as its client would send it: the target slot of a
        // country command, then its codec's body. A bot's reads as a
        // client's of the same order.
        internal static byte[] Body(object payload, uint targetSlot, C3WorldCatalogs catalogs)
        {
            C3PlayerCommand kind = C3PlayerCommands.Of(payload);
            return Write(64, (ref C3WireWriter writer) =>
            {
                if (targetSlot != 0) writer.WriteVarUInt32(targetSlot);
                kind.Write(payload, ref writer, catalogs);
            });
        }

        internal static byte[] ChatBody(string text, bool alliesOnly) => Write(64,
            (ref C3WireWriter writer) => C3ChatSendCodec.Marshal(new C3ChatSend(text, alliesOnly), ref writer));

        // What a row's body says, for analysis rather than playback: the
        // command's fields by name, entities by id, catalog entries by SID,
        // enums by snake_case name. Empty for an empty body (a surrender, a
        // malformed command). Only a body of this build's protocol version
        // reads; any other may throw
        // C3WireFormatException or read wrong.
        internal static IReadOnlyList<(string Name, object Value)> Read(C3ActionKind kind, byte[] body,
            C3WorldCatalogs catalogs)
        {
            var fields = new List<(string Name, object Value)>();
            if (body.Length == 0) return fields;
            var reader = new C3WireReader(body);
            if (kind is C3ActionKind.Construct or C3ActionKind.Production or C3ActionKind.Research or
                C3ActionKind.MarketTrade or C3ActionKind.ResourceTransfer)
                C3CountryCommand.ReadTargetSlot(ref reader);
            void Add(string name, object value) => fields.Add((name, value));
            try
            {
                switch (kind)
                {
                    case C3ActionKind.Move:
                    {
                        C3MoveFormationCommand move = C3MoveFormationCommandCodec.Unmarshal(ref reader);
                        Add("units", Ids(move.EntityIds));
                        Add("x", move.TargetPosition.x);
                        Add("y", move.TargetPosition.y);
                        Add("queue", Name(move.QueueMode));
                        Add("mode", move.Patrol ? "patrol" : move.AttackPoint ? "attack_point" : move.AttackMove ? "attack_move" : "move");
                        Add("formation", move.FormationDefinitionId);
                        break;
                    }
                    case C3ActionKind.Attack:
                    {
                        C3AttackEntitiesCommand attack = C3AttackEntitiesCommandCodec.Unmarshal(ref reader);
                        Add("units", Ids(attack.EntityIds));
                        Add("target", attack.TargetEntityId.Value);
                        Add("queue", Name(attack.QueueMode));
                        Add("long_range", attack.PreferLongRange);
                        break;
                    }
                    case C3ActionKind.Combat:
                    {
                        C3CombatEntitiesCommand combat = C3CombatEntitiesCommandCodec.Unmarshal(ref reader);
                        Add("units", Ids(combat.EntityIds));
                        Add("order", Name(combat.Kind));
                        Add("target", combat.TargetEntityId.Value);
                        Add("queue", Name(combat.QueueMode));
                        break;
                    }
                    case C3ActionKind.Gather:
                    {
                        C3GatherEntitiesCommand gather = C3GatherEntitiesCommandCodec.Unmarshal(ref reader);
                        Add("units", Ids(gather.EntityIds));
                        Add("target", gather.TargetEntityId.Value);
                        Add("queue", Name(gather.QueueMode));
                        break;
                    }
                    case C3ActionKind.Delete:
                        Add("units", Ids(C3DeleteEntitiesCommandCodec.Unmarshal(ref reader).EntityIds));
                        break;
                    case C3ActionKind.Construct:
                    {
                        C3ConstructBuildingCommand construct = C3ConstructBuildingCommandCodec.Unmarshal(ref reader, catalogs);
                        Add("units", Ids(construct.Builders));
                        Add("building", construct.Definition.ToString());
                        Add("queue", Name(construct.QueueMode));
                        C3ConstructionTarget target = construct.Target;
                        Add("site", Name(target.Kind));
                        switch (target.Kind)
                        {
                            case C3ConstructionTargetKind.Ground:
                                Add("x", target.GroundPosition.x);
                                Add("y", target.GroundPosition.y);
                                break;
                            case C3ConstructionTargetKind.WallLine:
                                Add("cells", target.WallCells.Select(cell => new[] { cell.x, cell.y }).ToArray());
                                break;
                            case C3ConstructionTargetKind.Sites:
                                Add("sites", target.Sites.Select(site => new[] { site.x, site.y }).ToArray());
                                break;
                            default:
                                Add("target", target.DepositEntityId.Value);
                                break;
                        }
                        break;
                    }
                    case C3ActionKind.CancelConstruction:
                    {
                        ulong host = reader.ReadVarUInt64();
                        reader.EnsureComplete();
                        Add("target", host);
                        break;
                    }
                    case C3ActionKind.Production:
                    {
                        C3ProductionCommand production = C3ProductionCommandCodec.Unmarshal(ref reader, catalogs);
                        Add("order", Name(production.Kind));
                        Add("units", Ids(production.Producers));
                        if (production.Product.IsValid) Add("product", production.Product.ToString());
                        if (production.Kind == C3ProductionCommandKind.SetRallyPoint)
                        {
                            Add("x", production.RallyPoint.x);
                            Add("y", production.RallyPoint.y);
                        }
                        else if (production.Kind is C3ProductionCommandKind.Enqueue or C3ProductionCommandKind.Cancel or
                                 C3ProductionCommandKind.Unload or C3ProductionCommandKind.ReleaseMineWorkers)
                            Add("amounts", production.Amounts);
                        break;
                    }
                    case C3ActionKind.Research:
                    {
                        C3ResearchCommand research = C3ResearchCommandCodec.Unmarshal(ref reader, catalogs);
                        Add("order", Name(research.Kind));
                        Add("units", Ids(research.Hosts));
                        Add("research", research.Research.ToString());
                        break;
                    }
                    case C3ActionKind.MarketTrade:
                    {
                        C3MarketTradeCommand trade = C3MarketCodec.UnmarshalTrade(ref reader);
                        Add("target", trade.Market.Value);
                        Add("sell", Name(trade.Sell));
                        Add("buy", Name(trade.Buy));
                        Add("amount", trade.Amount);
                        break;
                    }
                    case C3ActionKind.ResourceTransfer:
                    {
                        C3ResourceTransferCommand transfer = C3ResourceTransferCodec.Read(ref reader);
                        Add("recipient", transfer.Recipient.Value);
                        Add("resource", Name(transfer.Resource));
                        Add("amount", transfer.Amount);
                        break;
                    }
                    case C3ActionKind.CreateSquad:
                    {
                        ulong officer = reader.ReadVarUInt64();
                        int formation = reader.ReadInt32();
                        C3NationUnitId troop = C3CatalogWire.ReadObject(ref reader, catalogs);
                        WorldEntityId[] members = C3SquadMembersCodec.Read(ref reader);
                        reader.EnsureComplete();
                        Add("officer", officer);
                        Add("formation", formation);
                        Add("troop", troop.ToString());
                        Add("members", Ids(members));
                        break;
                    }
                    case C3ActionKind.Chat:
                    {
                        C3ChatSend chat = C3ChatSendCodec.Unmarshal(ref reader);
                        Add("text", chat.Text);
                        Add("allies", chat.AlliesOnly);
                        break;
                    }
                    default:
                        throw new C3WireFormatException($"A {Name(kind)} action has no body.");
                }
            }
            catch (ArgumentOutOfRangeException)
            {
                throw new C3WireFormatException("An action names an identity outside its valid range.");
            }
            return fields;
        }

        private static ulong[] Ids(WorldEntityId[] ids) => Array.ConvertAll(ids, id => id.Value);

        // PascalCase member names as the actions table's codes read.
        internal static string Name<T>(T value) where T : Enum
        {
            string pascal = value.ToString();
            var snake = new System.Text.StringBuilder(pascal.Length + 4);
            for (int index = 0; index < pascal.Length; index++)
            {
                if (index > 0 && char.IsUpper(pascal[index])) snake.Append('_');
                snake.Append(char.ToLowerInvariant(pascal[index]));
            }
            return snake.ToString();
        }

        private static byte[] Write(int capacity, C3WireWriteAction write)
        {
            C3WireWriter writer = new(capacity, Allocator.Temp);
            try
            {
                write(ref writer);
                return writer.ToArray();
            }
            finally
            {
                writer.Dispose();
            }
        }
    }
}
