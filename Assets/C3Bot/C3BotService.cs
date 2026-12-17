// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3Navigation;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Debug = UnityEngine.Debug;

namespace C3Bot
{
    // A call the bot got wrong; the message is what its script is told.
    internal sealed class C3BotCallException : Exception
    {
        public C3BotCallException(string message) : base(message)
        {
        }
    }

    // The bot API of one authority world: each call is
    // made for one slot, sees what that slot sees and commands through the
    // client's admission path. Runs on the main thread, between ticks.
    internal sealed partial class C3BotService : IDisposable
    {
        private const int MaximumEventKindLength = 64;
        private const int MaximumEventFieldsLength = 4096;
        private const int MaximumLogLineLength = 4096;

        private readonly World world;
        private readonly Func<C3ReplayRecorder?>? recorder;
        private readonly EntityQuery clocks;
        private readonly EntityQuery ruleSets;
        private readonly EntityQuery peace;
        private C3MatchRules cachedRules;
        private RuleSet? cachedRuleSet;
        private readonly C3BotTerrain terrain;

        public C3BotService(World world, Func<C3ReplayRecorder?>? recorder = null)
        {
            this.world = world;
            this.recorder = recorder;
            terrain = new C3BotTerrain(world);
            EntityManager entities = world.EntityManager;
            clocks = entities.CreateEntityQuery(ComponentType.ReadOnly<C3SimulationClock>());
            ruleSets = entities.CreateEntityQuery(ComponentType.ReadOnly<C3MatchRuleSet>());
            peace = entities.CreateEntityQuery(ComponentType.ReadOnly<C3PeacePeriod>());
            navigation = entities.CreateEntityQuery(ComponentType.ReadOnly<C3NavigationMap>());
            terrains = entities.CreateEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
            production = entities.CreateEntityQuery(ComponentType.ReadOnly<C3ProductionOrder>(),
                ComponentType.ReadOnly<WorldEntityOwner>());
        }

        public ulong Tick => clocks.GetSingleton<C3SimulationClock>().Tick;

        internal C3BotTerrain BotTerrain => terrain;

        public RuleSet Match()
        {
            EntityManager entities = world.EntityManager;
            C3MatchRules rules = ruleSets.IsEmpty ? C3MatchRules.Default : C3Rules.Live(entities, ruleSets);
            ulong endTick = peace.TryGetSingleton(out C3PeacePeriod period) ? period.EndTick : 0;
            if (cachedRuleSet != null && cachedRules.Equals(rules) && cachedRuleSet.PeaceEndTick == endTick)
                return cachedRuleSet;
            RuleSet response = new() { PeaceEndTick = endTick };
            foreach (C3MatchRule rule in C3MatchRules.Definitions)
                response.Rules.Add(new MatchRule { Key = rule.Key, Value = rule.TextOf(rules) });
            // The bans and limits too, when the match has any.
            var content = new Dictionary<string, string>();
            rules.Content.AddTo(content);
            foreach ((string key, string value) in content)
                response.Rules.Add(new MatchRule { Key = key, Value = value });
            cachedRules = rules;
            cachedRuleSet = response;
            return response;
        }

        // One event of what the bot decided, for the match file; fields is a
        // JSON object of scalars.
        public void Report(uint slot, string kind, string fields)
        {
            if (kind.Length is < 1 or > MaximumEventKindLength || fields.Length > MaximumEventFieldsLength)
                throw new C3BotCallException("A bot event is malformed.");
            if (recorder?.Invoke()?.RecordBotEvents(slot, new[] { (slot, Tick, kind, fields) }) == false)
                throw new C3BotCallException("The slot's events wait for the recording; report them later.");
        }

        // Where the bots' log lines go instead of the match file; tests read them.
        internal Action<C3BotLogRow>? LogSink { get; set; }

        // A line of a slot's bot's log, or why a think of it failed, for the
        // match file; a match that records none keeps none.
        public void Log(uint slot, ulong turn, bool error, string text)
        {
            if (text.Length > MaximumLogLineLength) text = text[..MaximumLogLineLength];
            C3BotLogRow line = new(slot, Tick, turn, error, text);
            if (LogSink != null) LogSink(line);
            else recorder?.Invoke()?.RecordBotLog(line);
        }

        // The command a client's packet of the same kind decodes to, through
        // that packet's own decoder, so a bot passes the same checks a client
        // does: finite positions, amounts, unique builders, queue modes, wall
        // length. Reads nothing but the catalogs, so any thread shapes.
        internal static object Shape(Command? command, C3WorldCatalogs catalogs)
        {
            object payload = Record(command ?? throw Invalid("The command is empty."), catalogs);
            return payload switch
            {
                C3MoveFormationCommand move => Decoded(move, C3MoveFormationCommandCodec.Marshal,
                    C3MoveFormationCommandCodec.Unmarshal),
                C3AttackEntitiesCommand attack => Decoded(attack, C3AttackEntitiesCommandCodec.Marshal,
                    C3AttackEntitiesCommandCodec.Unmarshal),
                C3CombatEntitiesCommand combat => Decoded(combat, C3CombatEntitiesCommandCodec.Marshal,
                    C3CombatEntitiesCommandCodec.Unmarshal),
                C3GatherEntitiesCommand gather => Decoded(gather, C3GatherEntitiesCommandCodec.Marshal,
                    C3GatherEntitiesCommandCodec.Unmarshal),
                C3DeleteEntitiesCommand delete => Decoded(delete, C3DeleteEntitiesCommandCodec.Marshal,
                    C3DeleteEntitiesCommandCodec.Unmarshal),
                C3ConstructBuildingCommand construct => Decoded(construct,
                    (C3ConstructBuildingCommand value, ref C3WireWriter writer) =>
                        C3ConstructBuildingCommandCodec.Marshal(value, catalogs, ref writer),
                    (ref C3WireReader reader) => C3ConstructBuildingCommandCodec.Unmarshal(ref reader, catalogs)),
                C3ProductionCommand production => Decoded(production,
                    (C3ProductionCommand value, ref C3WireWriter writer) =>
                        C3ProductionCommandCodec.Marshal(value, catalogs, ref writer),
                    (ref C3WireReader reader) => C3ProductionCommandCodec.Unmarshal(ref reader, catalogs)),
                C3ResearchCommand research => Decoded(research,
                    (C3ResearchCommand value, ref C3WireWriter writer) =>
                        C3ResearchCommandCodec.Marshal(value, catalogs, ref writer),
                    (ref C3WireReader reader) => C3ResearchCommandCodec.Unmarshal(ref reader, catalogs)),
                C3MarketTradeCommand trade => Decoded(trade, C3MarketCodec.Marshal, C3MarketCodec.UnmarshalTrade),
                C3ResourceTransferCommand transfer => Decoded(transfer, C3ResourceTransferCodec.Marshal,
                    C3ResourceTransferCodec.Read),
                // Checked when created, as the ingress does for their packets.
                _ => payload
            };
        }

        private delegate void Encode<in T>(T value, ref C3WireWriter writer);
        private delegate T Decode<out T>(ref C3WireReader reader);

        private static T Decoded<T>(T value, Encode<T> encode, Decode<T> decode)
        {
            // Persistent: a worker thread has no temporary allocator.
            C3WireWriter writer = new(64, Allocator.Persistent);
            try
            {
                encode(value, ref writer);
                C3WireReader reader = new(writer.AsSpan());
                return decode(ref reader);
            }
            catch (C3WireFormatException error)
            {
                throw Invalid(error.Message);
            }
            finally
            {
                writer.Dispose();
            }
        }

        internal static object Record(Command command, C3WorldCatalogs catalogs)
        {
            object? record = null;
            int given = 0;
            void Take<T>(T? part, Func<T, object> convert) where T : class
            {
                if (part == null) return;
                given++;
                record = convert(part);
            }

            Take(command.Move, move => new C3MoveFormationCommand(Ids(move.UnitIds), move.To,
                move.Facing, move.Queue, move.AttackMove, move.AttackPoint, move.Formation,
                move.Patrol, move.FirstRow));
            Take(command.Attack, attack => new C3AttackEntitiesCommand(Ids(attack.UnitIds), Id(attack.TargetId),
                attack.Queue, preferLongRange: attack.PreferLongRange));
            Take(command.Combat, combat => new C3CombatEntitiesCommand(Ids(combat.UnitIds),
                combat.TargetId == 0 ? default : Id(combat.TargetId), combat.Queue,
                Enum.IsDefined(typeof(C3CombatEntityCommandKind), combat.Kind)
                    ? combat.Kind
                    : throw Invalid("The combat command names no kind.")));
            Take(command.Gather, gather => new C3GatherEntitiesCommand(Ids(gather.UnitIds), Id(gather.TargetId),
                gather.Queue));
            Take(command.Delete, delete => new C3DeleteEntitiesCommand(Ids(delete.EntityIds)));
            Take(command.Construct, construct => new C3ConstructBuildingCommand(Ids(construct.BuilderIds),
                Definition(construct.Definition, catalogs), Target(construct), construct.Queue));
            Take(command.CancelConstruction, cancel =>
                Checked(() => new C3AuthorityCommandReceiverSystem.CancelConstruction(cancel.SiteId)));
            Take(command.Production, production => new C3ProductionCommand(Id(production.HostId),
                Enum.IsDefined(typeof(C3ProductionCommandKind), production.Kind)
                    ? production.Kind
                    : throw Invalid("The production command names no kind."),
                string.IsNullOrEmpty(production.Product) ? default : Definition(production.Product, catalogs), production.Amount,
                production.RallyPoint ?? default));
            Take(command.Research, research => new C3ResearchCommand(Id(research.HostId), Research(research.Research, catalogs),
                research.Cancel ? C3ResearchCommandKind.Cancel : C3ResearchCommandKind.Start));
            Take(command.MarketTrade, trade => new C3MarketTradeCommand(Id(trade.MarketId), trade.Sell, trade.Buy,
                trade.Amount));
            Take(command.ResourceTransfer, transfer => Checked(() => new C3ResourceTransferCommand(
                new PlayerSlotId(transfer.RecipientSlot), transfer.Resource, transfer.Amount)));
            Take(command.CreateSquad, squad => Checked(() => new C3AuthorityCommandReceiverSystem.SquadCreation(
                squad.OfficerId, squad.Formation, Definition(squad.Troop, catalogs))));
            return given == 1 ? record! : throw Invalid("A command is exactly one of its kinds.");
        }

        private static C3ConstructionTarget Target(ConstructCommand construct)
        {
            int given = (construct.Ground != null ? 1 : 0) + (construct.DepositId != 0 ? 1 : 0) +
                (construct.ExistingId != 0 ? 1 : 0) + (construct.Wall != null ? 1 : 0) + (construct.Sites.Length != 0 ? 1 : 0);
            if (given != 1) throw Invalid("A construction has exactly one target.");
            if (construct.Ground != null) return C3ConstructionTarget.Ground(construct.Ground.Value);
            if (construct.DepositId != 0) return C3ConstructionTarget.Deposit(Id(construct.DepositId));
            if (construct.ExistingId != 0) return C3ConstructionTarget.Existing(Id(construct.ExistingId));
            if (construct.Sites.Length != 0) return C3ConstructionTarget.Ground(construct.Sites);
            WallLine wall = construct.Wall!;
            if (wall.CellsX.Length != wall.CellsZ.Length || wall.CellsX.Length == 0)
                throw Invalid("A wall line needs as many x as z cells, at least one.");
            int2[] cells = new int2[wall.CellsX.Length];
            for (int index = 0; index < cells.Length; index++) cells[index] = new int2(wall.CellsX[index], wall.CellsZ[index]);
            return C3ConstructionTarget.Wall(cells);
        }

        // A definition the catalogs know, as a client can only name one.
        private static C3NationUnitId Definition(string? name, C3WorldCatalogs catalogs) =>
            C3BotNames.TryParse(name ?? string.Empty, out C3NationUnitId id) && catalogs.NationUnits.TryGet(id, out _)
                ? id
                : throw Invalid($"\"{name}\" is no known country/object definition.");

        private static C3ResearchId Research(string? name, C3WorldCatalogs catalogs)
        {
            name ??= string.Empty;
            int separator = name.IndexOf('/');
            if (separator > 0 && separator < name.Length - 1)
            {
                C3ResearchId id = new(name[..separator], name[(separator + 1)..]);
                if (catalogs.Research.TryGet(id, out _)) return id;
            }

            throw Invalid($"\"{name}\" is no known country/research.");
        }

        // As many as a client's command may name.
        private static WorldEntityId[] Ids(ulong[] ids)
        {
            if (ids.Length > C3MatchRules.MaximumWorldObjects)
                throw Invalid($"A command names at most {C3MatchRules.MaximumWorldObjects} entities.");
            WorldEntityId[] result = new WorldEntityId[ids.Length];
            for (int index = 0; index < result.Length; index++) result[index] = Id(ids[index]);
            return result;
        }

        private static WorldEntityId Id(ulong id) => id != 0 ? new WorldEntityId(id) : throw Invalid("Entity id 0 does not exist.");

        // Values a client's packet decoder would reject.
        private static T Checked<T>(Func<T> create)
        {
            try
            {
                return create();
            }
            catch (ArgumentOutOfRangeException error)
            {
                throw Invalid(error.Message);
            }
        }

        private static C3BotCallException Invalid(string message) => new(message);

        partial void DisposeDirect();

        public void Dispose()
        {
            DisposeDirect();
            terrain.Dispose();
            clocks.Dispose();
            ruleSets.Dispose();
            peace.Dispose();
        }
    }
}
