// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3Lua;
using C3World;
using Unity.Mathematics;

namespace C3Bot
{
    // The bot API's schema: what crosses between a bot's script and the
    // server. C3LuaRecordGenerator writes the
    // marshalling and the Luau types from these. A null reference is nil in
    // Lua. A point on the ground is a float2 of its x and z, a vector with
    // y 0 in Lua.

    // The seat a bot plays; its script holds it as c3.seat, with the seat's
    // options beside these.
    [C3LuaRecord(Sdk = "bot")]
    internal sealed class Seat
    {
        public uint Slot;
        public int Team;
        // The country's id, as definitions are named by it.
        public string Nation = string.Empty;
        public int Color;
        // The bot name's key (C3BotPlayerNames), or empty.
        public string Name = string.Empty;
        public string Package = string.Empty;
        // The bot type within the package.
        public string Type = string.Empty;
        public uint Seed;
    }

    // c3.economy(): the slot's stock, population, housing and match state,
    // the market's rates by resource order, and its peasants by what they do.
    [C3LuaRecord(Sdk = "bot")]
    internal sealed class Economy
    {
        public double Food;
        public double Wood;
        public double Stone;
        public double Gold;
        public double Iron;
        public double Coal;
        public int Population;
        public int Housing;
        public C3PlayerResult Result;
        public bool Famine;
        public bool Peace;
        public List<double> Buy = new();
        public List<double> Sell = new();
        public EconomyPeasants Peasants = new();
    }

    [C3LuaRecord]
    internal sealed class EconomyPeasants
    {
        public int Idle;
        public int Building;
        public int Mines;
        public int Food;
        public int Wood;
        public int Stone;
        public int Gold;
        public int Iron;
        public int Coal;
    }

    [C3LuaRecord(Sdk = "bot")]
    internal sealed class HostOptions
    {
        public ulong HostId;
        public List<ObjectOption> Options = new();
        public List<ResearchOption> Research = new();
    }

    [C3LuaRecord]
    internal sealed class Cost
    {
        public C3ResourceKind Kind;
        public int Amount;
    }

    [C3LuaRecord]
    internal sealed class ObjectOption
    {
        public string Definition = string.Empty;
        // What a command names to get Definition: a mine's menu item builds
        // whichever mine its deposit takes.
        public string CommandDefinition = string.Empty;
        public List<Cost> Costs = new();
        public C3EconomyBlockReason Access;
        public List<string> RequiredBuildings = new();
        // How many the slot may have: the match's limit or the original's; 0
        // without one.
        public int QuantityLimit;
    }

    [C3LuaRecord]
    internal sealed class ResearchOption
    {
        public string Research = string.Empty;
        public int Level;
        public int Branch;
        public C3UpgradeEffectType Effect;
        public float Value;
        public List<string> Targets = new();
        public List<Cost> Costs = new();
        public float Seconds;
        public C3EconomyBlockReason Access;
        public List<string> RequiredBuildings = new();
        public List<string> RequiredResearch = new();
        public bool Running;
    }

    [C3LuaRecord]
    internal sealed class DefinitionFacts
    {
        public string Definition = string.Empty;
        // The number rows name it by; 0 for an unknown definition.
        public int Index;
        public bool Known;
        public C3ObjectUsage Usage;
        public bool Building;
        public int Score;
        public int Housing;
        public bool Market;
        public float2? CollisionMaskSize;
        public int AttackMask;
        public int MaterialMask;
        public float AttackRange;
        public float VisionRadius;
        public List<string> Products = new();
        public C3ResourceKind? MineResource;
        public bool Armed;
        public int AiRole;
        public int AiForce;
        public C3ObjectMedium Medium;
        public int MaxHitPoints;
        public int Shield;
        public List<Cost> BaseCosts = new();
        public List<Cost> Upkeep = new();
        public float BuildSeconds;
        public bool Mercenary;
        public bool Artillery;
        public bool Wall;
        public bool Gate;
        public bool Capturable;
        public bool CanCapture;
        public int TransportCapacity;
        public int MineCapacity;
        public List<string> RequiredBuildings = new();
        public List<string> RequiredResearch = new();
        public List<string> Research = new();
        public float Speed;
        public SquadRecruitment? Recruitment;
        public float AttackMinimumRange;
        public int AttackDamage;
    }

    [C3LuaRecord]
    internal sealed class SquadRecruitment
    {
        public string Drummer = string.Empty;
        public bool NeedsDrummer;
        public List<string> Troops = new();
        public List<SquadFormation> Formations = new();
    }

    [C3LuaRecord]
    internal sealed class SquadFormation
    {
        public int Id;
        public int Group;
        public int Units;
        public int Width;
        public int Height;
    }

    // The engine's rules that are no gameplay data: c3.engine().
    [C3LuaRecord(Sdk = "bot")]
    internal sealed class EngineRules
    {
        // An endless order whose item costs food waits while its owner holds
        // less food than this.
        public int EndlessFoodReserve;
        // How long a squad stands its ground before its formation's standing
        // bonuses hold.
        public float StandingSeconds;
        // The ai_role of a nation member that is a market.
        public int MarketAiRole;
        // How far from a mill the ground it sows its fields on reaches.
        public float MillFieldReach;
    }

    [C3LuaRecord]
    internal sealed class MatchRule
    {
        public string Key = string.Empty;
        public string Value = string.Empty;
    }

    [C3LuaRecord(Sdk = "bot")]
    internal sealed class RuleSet
    {
        public List<MatchRule> Rules = new();
        public ulong PeaceEndTick;
    }

    internal enum MapCell : byte
    {
        Land,
        Water,
        Blocked
    }

    [C3LuaRecord]
    internal sealed class StartPosition
    {
        public uint Slot;
        public float2 Position;
    }

    // The public map in coarse cells, row by row from the corner at
    // -HalfSize.
    [C3LuaRecord]
    internal sealed record MapResponse
    {
        public float2 HalfSize;
        public float CellSize;
        public int Columns;
        public int Rows;
        // One byte a cell, a MapCell.
        public string Cells = string.Empty;
        // The landmass or water body of each cell; 0 for a blocked one.
        public uint[] Regions = Array.Empty<uint>();
        public List<StartPosition> Starts = new();
        // False while the world still loads its navigation map.
        public bool Known;
    }

    // Exactly one of its commands.
    [C3LuaRecord(Sdk = "bot")]
    internal sealed class Command
    {
        public MoveCommand? Move;
        public AttackCommand? Attack;
        public CombatCommand? Combat;
        public GatherCommand? Gather;
        public DeleteCommand? Delete;
        public ConstructCommand? Construct;
        public CancelConstructionCommand? CancelConstruction;
        public ProductionCommand? Production;
        public ResearchCommand? Research;
        public MarketTradeCommand? MarketTrade;
        public ResourceTransferCommand? ResourceTransfer;
        public CreateSquadCommand? CreateSquad;
        public BoardCommand? Board;
        public LandCommand? Land;
        public UnloadCommand? Unload;
    }

    // The units walk to a moored ferry's landing and go aboard: the
    // client's board command (direct API).
    [C3LuaRecord]
    internal sealed class BoardCommand
    {
        public ulong[] UnitIds = Array.Empty<ulong>();
        public int Army;
        public ulong Ferry;
        public C3OrderQueueMode Queue;
    }

    // The ferries sail to a shore (c3.shores) and moor there, each at its
    // own landing point, resolved when the command is admitted: the
    // client's move of a ferry onto land (direct API).
    [C3LuaRecord]
    internal sealed class LandCommand
    {
        public ulong[] FerryIds = Array.Empty<ulong>();
        public int Shore;
    }

    // Passengers of a moored ferry go ashore: all, or Amount of one
    // Definition (direct API).
    [C3LuaRecord]
    internal sealed class UnloadCommand
    {
        public ulong Ferry;
        public string Definition = string.Empty;
        public int Amount;
    }

    // A unit command may name an own army (Army) for its
    // units, with or beside UnitIds.
    [C3LuaRecord]
    internal sealed class MoveCommand
    {
        public ulong[] UnitIds = Array.Empty<ulong>();
        public int Army;
        public float2 To;
        // Where the formation faces; zero for the way from the units to the point.
        public float2 Facing;
        public C3OrderQueueMode Queue;
        public bool AttackMove;
        public bool AttackPoint;
        public int Formation;
        public bool Patrol;
        // Whether a squad's first row, rather than its centre, stands on the point.
        public bool FirstRow;
    }

    [C3LuaRecord]
    internal sealed class AttackCommand
    {
        public ulong[] UnitIds = Array.Empty<ulong>();
        public int Army;
        public ulong TargetId;
        public C3OrderQueueMode Queue;
        public bool PreferLongRange;
    }

    [C3LuaRecord]
    internal sealed class CombatCommand
    {
        public ulong[] UnitIds = Array.Empty<ulong>();
        public int Army;
        public ulong TargetId;
        public C3OrderQueueMode Queue;
        public C3CombatEntityCommandKind Kind;
    }

    // Exactly one of TargetId and Patch: a patch is resolved when the
    // command is admitted, among the cells the team sees then.
    [C3LuaRecord]
    internal sealed class GatherCommand
    {
        public ulong[] UnitIds = Array.Empty<ulong>();
        public int Army;
        public ulong TargetId;
        public int Patch;
        public C3OrderQueueMode Queue;
    }

    [C3LuaRecord]
    internal sealed class DeleteCommand
    {
        public ulong[] EntityIds = Array.Empty<ulong>();
    }

    [C3LuaRecord]
    internal sealed class WallLine
    {
        public int[] CellsX = Array.Empty<int>();
        public int[] CellsZ = Array.Empty<int>();
    }

    // Exactly one of Ground, DepositId, ExistingId, Wall and Sites says
    // where: Sites are ground sites laid in order.
    [C3LuaRecord]
    internal sealed class ConstructCommand
    {
        public ulong[] BuilderIds = Array.Empty<ulong>();
        public string Definition = string.Empty;
        public float2? Ground;
        public ulong DepositId;
        public ulong ExistingId;
        public WallLine? Wall;
        public float2[] Sites = Array.Empty<float2>();
        public C3OrderQueueMode Queue;
    }

    [C3LuaRecord]
    internal sealed class CancelConstructionCommand
    {
        public ulong SiteId;
    }

    [C3LuaRecord]
    internal sealed class ProductionCommand
    {
        public ulong HostId;
        public C3ProductionCommandKind Kind;
        public string Product = string.Empty;
        public int Amount;
        public float2? RallyPoint;
    }

    [C3LuaRecord]
    internal sealed class ResearchCommand
    {
        public ulong HostId;
        public string Research = string.Empty;
        public bool Cancel;
    }

    [C3LuaRecord]
    internal sealed class MarketTradeCommand
    {
        public ulong MarketId;
        public C3ResourceKind Sell;
        public C3ResourceKind Buy;
        public int Amount;
    }

    [C3LuaRecord]
    internal sealed class ResourceTransferCommand
    {
        public uint RecipientSlot;
        public C3ResourceKind Resource;
        public int Amount;
    }

    [C3LuaRecord]
    internal sealed class CreateSquadCommand
    {
        public ulong OfficerId;
        public int Formation;
        public string Troop = string.Empty;
    }

    [C3LuaRecord(Read = true)]
    internal sealed class SubmitRequest
    {
        public Command[] Commands = Array.Empty<Command>();
    }

}
