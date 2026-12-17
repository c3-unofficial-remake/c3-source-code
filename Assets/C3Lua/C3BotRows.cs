// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using C3Lua;
using C3World;

namespace C3Bot
{
    // The rows the direct bot API answers with: fixed
    // layouts a query copies into a Luau buffer, read in a script through
    // the accessors C3LuaRecordGenerator writes from these declarations.
    // Ids are numbers, as every Lua number is a double; a definition is its
    // index (c3.definition names it).

    // What an object is to a bot, from its definition.
    internal enum C3BotObjectClass : byte
    {
        Other,
        Peasant,
        Foot,
        Horse,
        Artillery,
        Warship,
        Ferry,
        Ship,
        Building
    }

    // The commands an own object can take now, by the shared rules
    // (C3CommandRules) the command panel enables its buttons by.
    [System.Flags]
    internal enum C3BotCommands : byte
    {
        FormUp = 1,
        StandGround = 2,
        // Go aboard a moored ferry.
        Load = 4,
        // A moored ferry with passengers.
        Unload = 8,
        // A moored ferry with room.
        Fill = 16
    }

    // What a ferry is doing, by the server's mooring rule: a ferry that
    // just stopped at a shore reads as landing until its ladder is down.
    internal enum C3BotFerryState : byte
    {
        None,
        Sailing,
        Landing,
        Moored,
        // Stopped, ladder up, no order.
        Idle,
        // Its last landing found no free land ahead; until its next order.
        CannotLand
    }

    internal enum C3BotWeaponKind : byte
    {
        Melee = 1,
        Ranged,
        Artillery
    }

    // How a slot stands to the team that asks.
    internal enum C3BotRelation : byte
    {
        Own,
        Ally,
        Hostile,
        Neutral
    }

    internal enum C3BotEventKind : byte
    {
        // Own objects: Id is the object, Definition its definition.
        Made = 1,
        Finished,
        Died,
        // An own object in a cell lost health this turn: one row a cell, at
        // the cell's centre. Other is the attacker's slot and Definition its
        // definition when the team saw one hit there, else 0; Extra the cell.
        Attacked,
        // Another slot's object the team saw dying.
        SeenDying,
        // The first object of another slot the team saw: Slot is its slot.
        SlotMet,
        // Armies: Id is the army, Other the army it split from or merged into.
        ArmyAppeared,
        ArmySplit,
        ArmyMerged,
        ArmyLost,
        ArmyDestroyed,
        // An economy notice of the slot (C3GameplayEventKind in Reason).
        Notice,
        // A command of the seat's the server refused: Id is its number,
        // Reason the C3BotRefusal, Other the economy or placement reason.
        Refused,
        // Own orders, Other the kind of the order (C3UnitOrderKind): a unit
        // went idle, its order finished, or failed with Reason a
        // C3BotOrderFailure. A command of the seat's that replaced an order
        // ends it with neither.
        Idle,
        OrderFinished,
        OrderFailed,
        // A turn's order rows past the cap: Other says how many more.
        MoreOrders,
        // An object changed owner, either way: Slot its owner now, Other its
        // owner before.
        OwnerChanged,
        // Another slot's object the team saw for the first time.
        FirstSeen,
        // The slot finished a research: Definition the research as its
        // notice names it, Id the host.
        ResearchFinished,
        // A slot's result changed since the seat's last think, as every
        // player sees it: Other is the result now (C3PlayerResult).
        SlotResult
    }

    // Why an own order failed.
    [C3LuaEnum]
    internal enum C3BotOrderFailure : byte
    {
        // Its way was not found.
        CannotReach = 1,
        // What it was for is gone: a site, a ferry, a unit to guard.
        TargetGone,
        // A site it was to build stands unfinished and no builder works it.
        SiteBlocked,
        // A ferry's landing found no free land ahead of it.
        CannotLand
    }

    // Why a command was refused, as its sender may know it.
    [C3LuaEnum]
    internal enum C3BotRefusal : byte
    {
        // C3CommandRejectReason in Other.
        Admission = 1,
        // C3EconomyBlockReason in Other, C3ConstructionPlacementResult in Extra.
        Economy,
        // A gather at a patch the team does not know.
        UnknownPatch,
        // An army that is not the seat's own, or no longer is.
        UnknownArmy,
        // The server failed to admit it.
        Internal,
        // A land command's shore has no landing point free for the ferry.
        NoLanding,
        // An order at an object the team did not see at the turn's start.
        NotInSight,
        // A capture whose captors do not all stand within the capture
        // reach of its target.
        OutOfReach,
        // A capture of what cannot be captured, or by a unit that cannot
        // capture it.
        CannotCapture,
        // An attack or a capture of what is no enemy's.
        NotHostile
    }

    // An own object, whole.
    [C3LuaRecord(Row = true)]
    internal struct OwnRow
    {
        public double Id;
        // What its order or weapon aims at; 0 for nothing.
        public double Target;
        public double Squad;
        // The number of the seat's last admitted command naming it; 0 for none.
        public double LastCommand;
        // The tick that command was admitted at; 0 for none.
        public double Admitted;
        // The last build's tick at which anything of it but its reload
        // changed: what c3.own's changed filter reads.
        public double Changed;
        // The building or ship it is inside; 0 when outside.
        public double Inside;
        public float X;
        public float Z;
        // Radians from +z towards +x.
        public float Facing;
        // Seconds until its weapon is ready; 0 when ready or unarmed.
        public float Reload;
        // A site's progress from 0 to 1; -1 for what is no site.
        public float Progress;
        public int Definition;
        public int Health;
        public int MaximumHealth;
        // The army it stands in; 0 for none.
        public int Army;
        public C3BotObjectClass Class;
        // 0 when it has no order.
        public C3UnitOrderKind Order;
        public C3UnitActivityKind Activity;
        // A C3ResourceKind it gathers; -1 for none.
        public sbyte Gathered;
        public C3CombatPolicyFlags Stance;
        public bool CanTakeOrders;
        public C3BotCommands Commands;
        public bool Engaged;
        public byte MineOccupants;
        public byte MineCapacity;
        public ushort Aboard;
        // A ferry's room, research counted; 0 for what is no ferry.
        public ushort Capacity;
        public C3BotFerryState Ferry;
    }

    // Another slot's object as the team knows it.
    [C3LuaRecord(Row = true)]
    internal struct SeenRow
    {
        public double Id;
        // The tick it was last seen; the index's tick while visible.
        public double SeenTick;
        public float X;
        public float Z;
        // While visible; 0 otherwise.
        public float Facing;
        public int Definition;
        // While visible, its hit points and their maximum as a health bar
        // shows them; -1 otherwise.
        public int Health;
        public int MaximumHealth;
        public int Army;
        public C3BotObjectClass Class;
        public byte Owner;
        public bool Visible;
        public bool Hostile;
    }

    [C3LuaRecord(Row = true)]
    internal struct ArmyRow
    {
        public double SeenTick;
        public float X;
        public float Z;
        public float Radius;
        // Its centre's displacement a second, between two builds.
        public float VelocityX;
        public float VelocityZ;
        public float Strength;
        public float HitPoints;
        // The share of its units the team sees now, 0 to 1.
        public float InSight;
        public int Id;
        // The army it split from; 0 for none.
        public int SplitFrom;
        public int Units;
        public int Landmass;
        public ushort Foot;
        public ushort Horse;
        public ushort Artillery;
        public ushort Warships;
        public ushort Ferries;
        public byte Owner;
        public C3BotRelation Relation;
        public C3ObjectMedium Medium;
        public bool Engaged;
    }

    // One kind of resource in one patch tile, as the team knows it.
    [C3LuaRecord(Row = true)]
    internal struct PatchRow
    {
        // The last tick a cell of it was seen.
        public double SeenTick;
        public double Amount;
        // The centre of what is left.
        public float X;
        public float Z;
        public float Danger;
        // The route length from the point the query gave; -1 when it gave
        // none or there is no route.
        public float Route;
        public int Id;
        // How many of the kind the team last saw there.
        public int Resources;
        public int Gatherers;
        public int Landmass;
        public C3ResourceKind Kind;
        public bool Visible;
    }

    [C3LuaRecord(Row = true)]
    internal struct DepositRow
    {
        public double Id;
        public double SeenTick;
        public float X;
        public float Z;
        public float Danger;
        public int Landmass;
        public C3ResourceKind Kind;
        public bool Free;
        public bool Visible;
    }

    // Where land meets a water body: the land point and the water point a
    // ferry stops at.
    [C3LuaRecord(Row = true)]
    internal struct ShoreRow
    {
        public float X;
        public float Z;
        public float MooringX;
        public float MooringZ;
        public float LandDanger;
        public float WaterDanger;
        public int Id;
        public int Landmass;
        public int Water;
        // The team's ferries moored there, and bound there by a land command.
        public byte Moored;
        public byte Bound;
    }

    // A part of a landmass that chokes close off.
    [C3LuaRecord(Row = true)]
    internal struct AreaRow
    {
        // Its widest ground.
        public float X;
        public float Z;
        // Square world units.
        public float Size;
        // How far open ground reaches every way at its widest.
        public float Room;
        public int Id;
        public int Landmass;
        // Its chokes in c3.areas()'s rims: from Rim, 0-based, Chokes of them.
        public int Rim;
        public int Chokes;
    }

    // Narrow ground where two areas meet: its middle and its two ends.
    [C3LuaRecord(Row = true)]
    internal struct ChokeRow
    {
        public float X;
        public float Z;
        public float LeftX;
        public float LeftZ;
        public float RightX;
        public float RightZ;
        public float Width;
        // The land route from one area's widest ground through it to the
        // other's; -1 when the route graph does not pass it.
        public float Route;
        public int Id;
        public int First;
        public int Second;
        public int Landmass;
    }

    // Open ground with room for a town, with what the team knows in reach.
    [C3LuaRecord(Row = true)]
    internal struct BaseSpotRow
    {
        public float X;
        public float Z;
        public float Room;
        public float Danger;
        // The land route from the query's point; -1 when it gave none or
        // there is no route.
        public float Route;
        public int Id;
        public int Area;
        public int Landmass;
        // Known surface resources in reach, by kind.
        public int Food;
        public int Wood;
        public int Stone;
        // Known deposits in reach, by kind, and how many of them are free.
        public int Gold;
        public int Iron;
        public int Coal;
        public int Free;
    }

    [C3LuaRecord(Row = true)]
    internal struct CensusRow
    {
        public float Strength;
        public int Definition;
        // Seen and not seen to die.
        public int Known;
        public int Lost;
    }

    // A known hostile source of fire: the objects of one definition in one
    // cell, at their mean position, with one of their ids.
    [C3LuaRecord(Row = true)]
    internal struct SourceRow
    {
        public double Id;
        public float X;
        public float Z;
        // Its longest weapon's dead ground and reach.
        public float MinimumRange;
        public float Range;
        // What all of them deal a second to a target on land and on water.
        public float FireOnLand;
        public float FireOnWater;
        public int Definition;
        public int Objects;
        // The kind of its longest weapon.
        public C3BotWeaponKind Kind;
        public C3BotObjectClass Class;
    }

    // A group c3.cluster made: rows nearer each other than its gap.
    [C3LuaRecord(Row = true)]
    internal struct ClusterRow
    {
        public float X;
        public float Z;
        public float Radius;
        public float Strength;
        public int Units;
        // 0 when its rows have more than one owner.
        public byte Owner;
    }

    [C3LuaRecord(Row = true)]
    internal struct BuildPointRow
    {
        public float X;
        public float Z;
        public float Danger;
    }

    // A site or wall cell of c3.query.placement, in its order: the snapped
    // site or the cell as given, and its placement as the team knows the ground.
    [C3LuaRecord(Row = true)]
    internal struct PlacementRow
    {
        public float X;
        public float Z;
        public C3ConstructionPlacementResult Placement;
    }

    // An own squad: its formation, by the id commands name it by, its
    // living members against the formation's troops, and its stand.
    [C3LuaRecord(Row = true)]
    internal struct SquadRow
    {
        public double Id;
        // How far its standing has come, 0 to 1; at 1 the formation's
        // standing bonuses hold.
        public float Progress;
        public int Formation;
        public int Members;
        // The formation's troops; 0 for none.
        public int Size;
        // Every member stands its ground.
        public bool Standing;
    }

    // An order in an own host's queue, head first: its product's
    // definition, the items left, whether it repeats without end, and the
    // current item's progress.
    [C3LuaRecord(Row = true)]
    internal struct QueueRow
    {
        public double Host;
        // The head's progress from 0 to 1, 0 for a field; -1 behind the head.
        public float Progress;
        public int Product;
        // Items left; 0 for an endless order.
        public int Amount;
        public bool Endless;
    }

    // A start of the public map with its slot's result and score as the
    // seat's player sees them: c3.map()'s starts without the map.
    [C3LuaRecord(Row = true)]
    internal struct StartRow
    {
        public float X;
        public float Z;
        // 0: a start point the room's preview showed without its owner.
        public int Slot;
        // The slot's team as the roster shows it; 0 is none.
        public int Team;
        // -1 where the seat's player sees none.
        public int Score;
        public C3PlayerResult Result;
        public C3BotRelation Relation;
        // Whether the seat's player knows where the start is; the position
        // is zero where it does not.
        public bool Known;
    }

    [C3LuaRecord(Row = true)]
    internal struct EventRow
    {
        public double Tick;
        public double Id;
        public float X;
        public float Z;
        public int Definition;
        public int Other;
        public int Extra;
        public C3BotEventKind Kind;
        public byte Slot;
        public byte Reason;
    }
}
