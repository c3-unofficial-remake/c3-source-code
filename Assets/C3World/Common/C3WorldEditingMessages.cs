// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace C3World
{
    internal readonly struct C3SideControl
    {
        public C3SideControl(PlayerSlotId side, bool accepted = true) => (Side, Accepted) = (side, accepted);
        // An invalid side controls none: the editor watching as a spectator.
        public PlayerSlotId Side { get; }
        public bool Accepted { get; }
    }

    // One object at each position: a click places one, a Shift-drag a batch.
    internal readonly struct C3ObjectPlacement
    {
        public const int MaximumPositions = 2048;

        public C3ObjectPlacement(PlayerSlotId side, C3NationUnitId definition, float2 position,
            float facing = 0f) : this(side, definition, new[] { position }, facing)
        {
        }

        public C3ObjectPlacement(PlayerSlotId side, C3NationUnitId definition, float2[] positions,
            float facing = 0f)
        {
            Side = side;
            Definition = definition;
            Positions = positions;
            Facing = facing;
        }
        public PlayerSlotId Side { get; }
        public C3NationUnitId Definition { get; }
        public float2[] Positions { get; }
        // Gameplay yaw in Unity degrees.
        public float Facing { get; }
    }

    // A wall line as the wall tool lays it: adjacent Unity cells.
    internal readonly struct C3WallPlacement
    {
        public C3WallPlacement(PlayerSlotId side, C3NationUnitId definition, int2[] cells)
        {
            Side = side;
            Definition = definition;
            Cells = cells;
        }
        public PlayerSlotId Side { get; }
        public C3NationUnitId Definition { get; }
        public int2[] Cells { get; }
    }

    public enum C3ObjectPlacementResult : byte { Placed, Forbidden, InvalidDefinition, Blocked, Capacity }

    public readonly struct C3ObjectPlacementReply
    {
        public C3ObjectPlacementReply(C3ObjectPlacementResult result, params ulong[] entityIds)
        {
            Result = result;
            this.entityIds = entityIds;
        }
        public C3ObjectPlacementResult Result { get; }
        // Every object placed, the first first.
        public ulong[] EntityIds => entityIds ?? Array.Empty<ulong>();
        public ulong EntityId => EntityIds.Length == 0 ? 0 : EntityIds[0];
        private readonly ulong[]? entityIds;
    }

    internal static class C3SideControlCodec
    {
        public static byte[] Packet(C3NetworkPacketKind kind, PlayerSlotId side) => C3NetworkProtocol.Packet(
            kind, side, static (in PlayerSlotId s, ref C3WireWriter writer) => writer.WriteVarUInt32(s.Value), 16);

        public static C3SideControl Read(ref C3WireReader reader)
        {
            uint slot = reader.ReadVarUInt32();
            reader.EnsureComplete();
            if (slot > C3ControlSet.MaximumSlot) throw new C3WireFormatException("Invalid controlled side.");
            return new C3SideControl(slot == 0 ? default : new PlayerSlotId(slot));
        }

        public static void WriteReply(ref C3WireWriter writer, bool accepted, PlayerSlotId side)
        {
            writer.WriteByte(accepted ? (byte)1 : (byte)0);
            writer.WriteVarUInt32(side.Value);
        }

        public static C3SideControl ReadReply(ref C3WireReader reader)
        {
            byte accepted = reader.ReadByte();
            uint slot = reader.ReadVarUInt32();
            reader.EnsureComplete();
            if (accepted > 1 || slot > C3ControlSet.MaximumSlot) throw new C3WireFormatException("Invalid controlled side.");
            return new C3SideControl(slot == 0 ? default : new PlayerSlotId(slot), accepted == 1);
        }
    }

    internal static class C3ObjectPlacementCodec
    {
        public static byte[] Packet(in C3ObjectPlacement placement) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.PlaceObject, placement, static (in C3ObjectPlacement p, ref C3WireWriter writer) =>
            {
                writer.WriteVarUInt32(p.Side.Value);
                writer.WriteString(p.Definition.NationSid.ToString());
                writer.WriteString(p.Definition.ObjectSid.ToString());
                writer.WriteVarUInt32((uint)p.Positions.Length);
                foreach (float2 position in p.Positions)
                {
                    writer.WriteFloat(position.x);
                    writer.WriteFloat(position.y);
                }
                writer.WriteFloat(p.Facing);
            }, 128);

        public static C3ObjectPlacement Read(ref C3WireReader reader)
        {
            uint slot = C3CountryCommand.ReadTargetSlot(ref reader);
            string country = reader.ReadString(60);
            string objectSid = reader.ReadString(120);
            uint count = reader.ReadVarUInt32();
            if (count == 0 || count > C3ObjectPlacement.MaximumPositions)
                throw new C3WireFormatException("Invalid object placement count.");
            float2[] positions = new float2[count];
            for (int index = 0; index < positions.Length; index++)
            {
                positions[index] = new float2(reader.ReadFloat(), reader.ReadFloat());
                if (!math.all(math.isfinite(positions[index])))
                    throw new C3WireFormatException("Invalid object placement.");
            }
            float facing = reader.ReadFloat();
            reader.EnsureComplete();
            if (string.IsNullOrWhiteSpace(country) || string.IsNullOrWhiteSpace(objectSid) || !math.isfinite(facing))
                throw new C3WireFormatException("Invalid object placement.");
            try
            {
                return new C3ObjectPlacement(new PlayerSlotId(slot), new C3NationUnitId(country, objectSid),
                    positions, facing);
            }
            catch (System.ArgumentException exception)
            {
                throw new C3WireFormatException("Invalid placement definition.", exception);
            }
        }

        public static byte[] Reply(C3ObjectPlacementReply reply) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.ObjectPlaced, reply, static (in C3ObjectPlacementReply r, ref C3WireWriter writer) =>
            {
                writer.WriteByte((byte)r.Result);
                writer.WriteVarUInt32((uint)r.EntityIds.Length);
                foreach (ulong id in r.EntityIds) writer.WriteVarUInt64(id);
            }, 16);

        public static C3ObjectPlacementReply ReadReply(ref C3WireReader reader)
        {
            byte result = reader.ReadByte();
            uint count = reader.ReadVarUInt32();
            if (result > (byte)C3ObjectPlacementResult.Capacity || (result == 0) != (count != 0) ||
                count > C3MatchRules.MaximumWorldObjects) throw new C3WireFormatException("Invalid object placement reply.");
            var ids = new ulong[count];
            for (int index = 0; index < ids.Length; index++)
                if ((ids[index] = reader.ReadVarUInt64()) == 0) throw new C3WireFormatException("Invalid object placement reply.");
            reader.EnsureComplete();
            return new C3ObjectPlacementReply((C3ObjectPlacementResult)result, ids);
        }
    }

    internal static class C3WallPlacementCodec
    {
        // As many cells as a wall build command carries.
        private const int MaximumCells = C3MatchRules.MaximumWorldObjects;

        public static byte[] Packet(in C3WallPlacement placement) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.PlaceWall, placement, static (in C3WallPlacement p, ref C3WireWriter writer) =>
            {
                writer.WriteVarUInt32(p.Side.Value);
                writer.WriteString(p.Definition.NationSid.ToString());
                writer.WriteString(p.Definition.ObjectSid.ToString());
                writer.WriteVarUInt32((uint)p.Cells.Length);
                foreach (int2 cell in p.Cells)
                {
                    writer.WriteInt32(cell.x);
                    writer.WriteInt32(cell.y);
                }
            }, 64 + placement.Cells.Length * 8);

        public static C3WallPlacement Read(ref C3WireReader reader)
        {
            uint slot = C3CountryCommand.ReadTargetSlot(ref reader);
            string country = reader.ReadString(60);
            string objectSid = reader.ReadString(120);
            uint count = reader.ReadVarUInt32();
            if (count == 0 || count > MaximumCells || count > reader.RemainingBytes / 8)
                throw new C3WireFormatException("Invalid wall cell count.");
            int2[] cells = new int2[count];
            for (int index = 0; index < cells.Length; index++) cells[index] = new int2(reader.ReadInt32(), reader.ReadInt32());
            reader.EnsureComplete();
            if (string.IsNullOrWhiteSpace(country) || string.IsNullOrWhiteSpace(objectSid))
                throw new C3WireFormatException("Invalid wall placement.");
            try
            {
                return new C3WallPlacement(new PlayerSlotId(slot), new C3NationUnitId(country, objectSid), cells);
            }
            catch (System.ArgumentException exception)
            {
                throw new C3WireFormatException("Invalid wall definition.", exception);
            }
        }
    }

    // One object an edit places: a country unit its owner owns, or
    // scenery (an environment object, Country empty) nobody owns. Yaw is
    // gameplay yaw in Unity degrees.
    public readonly struct C3EditedWall
    {
        public C3EditedWall(byte sprite, bool open = false) { Sprite = sprite; Open = open; }
        public byte Sprite { get; }
        public bool Open { get; }
    }

    public readonly struct C3EditedObject
    {
        public C3EditedObject(PlayerSlotId owner, string country, string sid, float2 position, float yaw,
            C3EditedWall? wall = null)
        {
            Owner = owner;
            Country = country;
            Sid = sid;
            Position = position;
            Yaw = yaw;
            Wall = wall;
        }
        public PlayerSlotId Owner { get; }
        public string Country { get; }
        public string Sid { get; }
        public float2 Position { get; }
        public float Yaw { get; }
        public C3EditedWall? Wall { get; }
        public bool IsScenery => Country.Length == 0;

        public C3EditedObject At(float2 position, float yaw) => new(Owner, Country, Sid, position, yaw, Wall);
    }

    public enum C3ObjectEditKind : byte { Place, Delete, Move, Undo, Redo, ChangeOwner, MakeGate }

    // The editor's object edit: place objects, delete or move (turn each in
    // place by Turn degrees, or about Pivot, then shift by Offset) objects by id, or undo
    // and redo the editor's edits. A Joins place or delete continues the
    // last one as a single undo entry: a brush stroke's steps.
    public readonly struct C3ObjectEdit
    {
        public C3ObjectEdit(C3ObjectEditKind kind, C3EditedObject[]? objects = null, ulong[]? ids = null,
            float2 offset = default, float turn = 0f, PlayerSlotId owner = default, bool joins = false, float2? pivot = null)
        {
            Pivot = pivot;
            Kind = kind;
            Joins = joins;
            Objects = objects ?? System.Array.Empty<C3EditedObject>();
            Ids = ids ?? System.Array.Empty<ulong>();
            Offset = offset;
            Turn = turn;
            Owner = owner;
        }
        public C3ObjectEditKind Kind { get; }
        public C3EditedObject[] Objects { get; }
        public ulong[] Ids { get; }
        public float2 Offset { get; }
        public float Turn { get; }
        public float2? Pivot { get; }
        public PlayerSlotId Owner { get; }
        public bool Joins { get; }
    }

    // Applied: whether the edit changed anything. Ids: the objects it left
    // in place of what it took (placed, moved, restored), which the editor
    // selects.
    public readonly struct C3ObjectEditReply
    {
        public C3ObjectEditReply(bool applied, ulong[] ids, bool canUndo, bool canRedo)
        {
            Applied = applied;
            Ids = ids;
            CanUndo = canUndo;
            CanRedo = canRedo;
        }
        public bool Applied { get; }
        public ulong[] Ids { get; }
        public bool CanUndo { get; }
        public bool CanRedo { get; }
    }

    // The match's rules (the balloon rule among them), the players with a
    // balloon of their own, and the players whose group sees the whole map
    // under the rule.
    public readonly struct C3FogState
    {
        public C3FogState(C3MatchRules rules, C3ControlSet balloons, C3ControlSet revealed)
        {
            Rules = rules;
            Balloons = balloons;
            Revealed = revealed;
        }
        public C3MatchRules Rules { get; }
        public C3BalloonRule Rule => Rules.Balloon;
        public C3ControlSet Balloons { get; }
        public C3ControlSet Revealed { get; }
    }

    // Client world singleton: the players whose group the server shows the
    // whole map under an edited fog state or the With balloon rule.
    // A spectator watching a player reads it (C3ClientFogSystem).
    public struct C3ClientEditedFog : IComponentData
    {
        public uint Revealed;
    }

    // One edit of the match: what it leaves null stays as it is, and an
    // edit of nothing only asks for the fog state. A match rule, a player's
    // own balloon and a player's resources are the server's; the rest is
    // each client's presentation, which the server passes on.
    public struct C3WorldEdit
    {
        // The original's wind components stay well inside this.
        public const float MaximumWind = 100f;
        public const float MaximumClockSpeed = 1000f;
        // The original's weather: 0 to 99, a cloud level per ten.
        public const int MaximumWeather = 99;
        // Precipitation strength in steps; none at zero.
        public const int MaximumPrecipitation = 10;
        // A set stock leaves room below int.MaxValue: income adds checked
        // (C3PlayerResourceLedger.Credit), and an overflow would stop every
        // player's deliveries.
        public const int MaximumResourceAmount = 1_000_000_000;

        // The map's own start hour (WorldEnvironmentBlueprint.Hour); false
        // clears it.
        public float? Hours;
        public bool? HourSet;
        // The original's wind X and Z.
        public float2? Wind;
        public bool? Cycle;
        // Game seconds a second.
        public float? ClockSpeed;
        public int? Weather;
        public int? Precipitation;
        // With RuleValue, one match rule (EditableRule), as Continue would set it.
        public string? RuleKey;
        public string RuleValue;
        // With Balloon, that player's own balloon.
        public PlayerSlotId? BalloonPlayer;
        public bool Balloon;
        // With ResourceKind and ResourceAmount, that player's stock of it.
        public PlayerSlotId? ResourcePlayer;
        public C3ResourceKind ResourceKind;
        public int ResourceAmount;

        public readonly bool IsValid => Valid(allowCheatsRule: false);
        internal readonly bool IsValidForAuthority => Valid(allowCheatsRule: true);

        private readonly bool Valid(bool allowCheatsRule) => (Hours is not { } hours || hours is >= 0f and < 24f) &&
            (Wind is not { } wind || math.all(math.abs(wind) <= MaximumWind)) &&
            (ClockSpeed is not { } speed || speed is >= 0f and <= MaximumClockSpeed) &&
            (Weather is not { } weather || weather is >= 0 and <= MaximumWeather) &&
            (Precipitation is not { } precipitation || precipitation is >= 0 and <= MaximumPrecipitation) &&
            (RuleKey is not { } key || (key == C3MatchRules.WorldObjectLimitKey
                ? C3MatchRules.TryParseWorldObjectLimit(RuleValue, out _)
                : EditableRule(key, allowCheatsRule)?.TryParse(RuleValue, out _) == true ||
                    C3ContentSelects.Bans(key, RuleValue ?? string.Empty))) &&
            (BalloonPlayer is not { } player || player.IsValid && player.Value <= C3ControlSet.MaximumSlot) &&
            (ResourcePlayer is not { } owner || owner.IsValid && owner.Value <= C3ControlSet.MaximumSlot &&
                System.Enum.IsDefined(typeof(C3ResourceKind), ResourceKind) && ResourceAmount is >= 0 and <= MaximumResourceAmount);

        // The rules a player may edit. The authority can change cheats
        // without relying on the editor staying available.
        public static C3MatchRule? EditableRule(string key) => EditableRule(key, allowCheatsRule: false);

        private static C3MatchRule? EditableRule(string key, bool allowCheatsRule)
        {
            foreach (C3MatchRule rule in C3MatchRules.Definitions)
            {
                if (rule.Key == key && rule.ChangesOnContinue &&
                    (allowCheatsRule || key != "cheats") &&
                    key is not ("helpers" or "game-speed" or "adjustable-speed" or "start-paused"))
                    return rule;
            }
            return null;
        }
    }

    // The whole sky of a map as the editor set it, one value on the server
    // (C3MapState.Sky) and on the wire. Hour is the map's own start hour
    // (null when the map has none); AnchorHour and HourTick anchor the running
    // clock without altering Hour when cycle or speed changes. What it shows
    // at a moment is C3Weather's: Wind, Weather and Precipitation are what
    // the weather holds, Seed varies the wind (none at zero) and Drawn,
    // when set, draws the clouds and precipitation in their place; a change
    // eases from ChangeFrom, what the sky showed at ChangeTick.
    public struct C3WorldSky : System.IEquatable<C3WorldSky>
    {
        public float2 Wind;
        public int Weather;
        public int Precipitation;
        public bool Cycle;
        public float ClockSpeed;
        public float? Hour;
        public float? AnchorHour;
        public ulong HourTick;
        public uint Seed;
        public C3WeatherStrengthRule? Drawn;
        public ulong? ChangeTick;
        public C3WeatherState ChangeFrom;
        // How far the wind had carried things at ChangeTick (C3Weather.Drift).
        public double2 DriftFrom;
        // Fog follows the heading at a constant speed. Its prior path
        // cannot be recovered from the gust-weighted precipitation drift.
        public double2 FogDriftFrom;
        // How wet the ground was at ChangeTick (C3Weather.Wetness).
        public float WetFrom;

        public readonly bool IsValid => (Hour is not { } hour || hour is >= 0f and < 24f) &&
            (AnchorHour is not { } anchor || anchor is >= 0f and < 24f) &&
            math.all(math.abs(Wind) <= C3WorldEdit.MaximumWind) &&
            ClockSpeed is >= 0f and <= C3WorldEdit.MaximumClockSpeed &&
            Weather is >= 0 and <= C3WorldEdit.MaximumWeather &&
            Precipitation is >= 0 and <= C3WorldEdit.MaximumPrecipitation &&
            (Drawn is not { } drawn || System.Enum.IsDefined(typeof(C3WeatherStrengthRule), drawn)) &&
            (ChangeTick == null || ChangeFrom.IsValid && math.all(math.isfinite(DriftFrom)) &&
                math.all(math.isfinite(FogDriftFrom)) && WetFrom is >= 0f and <= 1f);

        internal static C3WorldSky From(float2 wind, int weather, int precipitation, bool cycle, float clockSpeed, float? hour,
            ulong hourTick = 0, float? anchorHour = null) =>
            new()
            {
                Wind = math.all(math.isfinite(wind)) ? math.clamp(wind, -C3WorldEdit.MaximumWind, C3WorldEdit.MaximumWind) : float2.zero,
                Weather = math.clamp(weather, 0, C3WorldEdit.MaximumWeather),
                Precipitation = math.clamp(precipitation, 0, C3WorldEdit.MaximumPrecipitation),
                Cycle = cycle,
                ClockSpeed = float.IsFinite(clockSpeed) ? math.clamp(clockSpeed, 0f, C3WorldEdit.MaximumClockSpeed) : 0f,
                Hour = hour is { } h && float.IsFinite(h) ? WrapHour(h) : null,
                AnchorHour = anchorHour is { } a && float.IsFinite(a) ? WrapHour(a) : null,
                HourTick = hourTick
            };

        private static float WrapHour(double hour)
        {
            double wrapped = hour % 24d;
            if (wrapped < 0d) wrapped += 24d;
            float value = (float)wrapped;
            return value >= 24f ? 0f : value;
        }

        // The weather this sky holds and draws, with the rest of another.
        internal readonly C3WorldSky WithWeatherOf(in C3WorldSky other)
        {
            C3WorldSky sky = this;
            (sky.Seed, sky.Drawn, sky.ChangeTick, sky.ChangeFrom, sky.DriftFrom, sky.FogDriftFrom, sky.WetFrom) =
                (other.Seed, other.Drawn, other.ChangeTick, other.ChangeFrom, other.DriftFrom, other.FogDriftFrom, other.WetFrom);
            return sky;
        }

        // A change of the clouds, the precipitation or the wind eases in
        // from what this sky shows at the tick, and one of the clouds or
        // the precipitation holds them in place of the drawn weather.
        internal readonly C3WorldSky With(in C3WorldEdit change, ulong tick, int ticksPerSecond, double initialHour = 0d)
        {
            C3WorldSky next = WithClock(change, tick, ticksPerSecond, initialHour).WithWeatherOf(this);
            bool weather = change.Weather.HasValue || change.Precipitation.HasValue;
            if (!weather && !change.Wind.HasValue) return next;
            if (weather && Drawn is { })
            {
                // The drawn weather of the moment stays, but for what the edit sets.
                C3WeatherState shown = C3Weather.Target(this, ticksPerSecond > 0 ? (double)tick / ticksPerSecond : 0d);
                next.Weather = change.Weather ?? (int)math.round(shown.Clouds);
                next.Precipitation = change.Precipitation ?? (int)math.round(shown.Precipitation);
                next.Drawn = null;
            }
            return next.Changing(this, tick, ticksPerSecond);
        }

        // This sky easing in at the tick from what before showed then.
        internal readonly C3WorldSky Changing(in C3WorldSky before, ulong tick, int ticksPerSecond)
        {
            C3WorldSky sky = this;
            double seconds = ticksPerSecond > 0 ? (double)tick / ticksPerSecond : 0d;
            sky.ChangeFrom = C3Weather.At(before, seconds, ticksPerSecond);
            sky.DriftFrom = C3Weather.Drift(before, seconds, ticksPerSecond);
            sky.FogDriftFrom = C3Weather.FogDrift(before, seconds, ticksPerSecond);
            sky.WetFrom = C3Weather.Wetness(before, seconds, ticksPerSecond);
            sky.ChangeTick = tick;
            return sky;
        }

        private readonly C3WorldSky WithClock(in C3WorldEdit change, ulong tick, int ticksPerSecond, double initialHour)
        {
            C3WorldSky sky = this;
            sky.Wind = change.Wind ?? Wind;
            sky.Weather = change.Weather ?? Weather;
            sky.Precipitation = change.Precipitation ?? Precipitation;
            sky.Cycle = change.Cycle ?? Cycle;
            sky.ClockSpeed = change.ClockSpeed ?? ClockSpeed;
            if (change.Hours is { } hours)
            {
                float wrapped = WrapHour(hours);
                (sky.Hour, sky.AnchorHour, sky.HourTick) = (wrapped, wrapped, tick);
            }
            else if (change.HourSet == false)
            {
                (sky.Hour, sky.AnchorHour, sky.HourTick) = (null, null, tick);
            }
            else if (tick > HourTick && (sky.Cycle != Cycle || sky.ClockSpeed != ClockSpeed))
            {
                if (Cycle && ClockSpeed > 0f && ticksPerSecond > 0)
                {
                    double elapsedHours = ((double)(tick - HourTick) / ticksPerSecond) * ClockSpeed / 3600d;
                    sky.AnchorHour = WrapHour((sky.AnchorHour ?? initialHour) + elapsedHours);
                    sky.HourTick = tick;
                }
                else
                {
                    sky.HourTick = tick;
                }
            }
            return From(sky.Wind, sky.Weather, sky.Precipitation, sky.Cycle, sky.ClockSpeed, sky.Hour, sky.HourTick, sky.AnchorHour);
        }

        public readonly bool Equals(C3WorldSky other) => Wind.Equals(other.Wind) && Weather == other.Weather &&
            Precipitation == other.Precipitation && Cycle == other.Cycle && ClockSpeed.Equals(other.ClockSpeed) && Hour.Equals(other.Hour) &&
            AnchorHour.Equals(other.AnchorHour) && HourTick == other.HourTick && Seed == other.Seed && Drawn == other.Drawn &&
            ChangeTick == other.ChangeTick && ChangeFrom.Equals(other.ChangeFrom) && DriftFrom.Equals(other.DriftFrom) &&
            FogDriftFrom.Equals(other.FogDriftFrom) &&
            WetFrom.Equals(other.WetFrom);
        public override readonly bool Equals(object? obj) => obj is C3WorldSky other && Equals(other);
        public override readonly int GetHashCode() => System.HashCode.Combine(
            System.HashCode.Combine(Wind, Weather, Precipitation, Cycle, ClockSpeed, Hour, AnchorHour, HourTick),
            Seed, Drawn, ChangeTick, ChangeFrom, DriftFrom, FogDriftFrom, WetFrom);
    }

    // One packet each way: a mask of the fields set, then those fields in
    // mask order. WorldEdited adds the server's tick, the fog state and
    // every player's stock after them.
    internal static class C3WorldEditCodec
    {
        [System.Flags]
        private enum Fields : ushort
        {
            Hours = 1, Wind = 2, Cycle = 4, ClockSpeed = 8, Weather = 16, Rule = 32, Balloon = 64,
            Resource = 128, HourSet = 256, Precipitation = 512
        }

        public static byte[] Request(in C3WorldEdit change) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.WorldEdit, change,
            static (in C3WorldEdit c, ref C3WireWriter writer) => Write(ref writer, c));

        public static C3WorldEdit ReadRequest(ref C3WireReader reader) => reader.ReadComplete(Read);

        public static byte[] Set(in C3WorldSky sky, ulong tick, in C3FogState fog,
            IReadOnlyList<C3PlayerResourceLedger> stocks) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.WorldEdited, (sky, tick, fog, stocks), WriteSet, 128);

        private static void WriteSet(in (C3WorldSky Sky, ulong Tick, C3FogState Fog, IReadOnlyList<C3PlayerResourceLedger> Stocks) value,
            ref C3WireWriter writer)
        {
            WriteSky(ref writer, value.Sky);
            writer.WriteVarUInt64(value.Tick);
            writer.WriteString(value.Fog.Rules.ToText());
            writer.WriteFixedUInt32(value.Fog.Balloons.Mask);
            writer.WriteFixedUInt32(value.Fog.Revealed.Mask);
            writer.WriteVarUInt32((uint)value.Stocks.Count);
            foreach (C3PlayerResourceLedger stock in value.Stocks)
            {
                writer.WriteVarUInt32(stock.PlayerSlot);
                foreach (C3ResourceKind kind in Kinds) writer.WriteVarUInt32((uint)stock.Available(kind));
            }
        }

        public static (C3WorldSky Sky, ulong Tick, C3FogState Fog, C3PlayerResourceLedger[] Stocks) ReadSet(
            ref C3WireReader reader)
        {
            C3WorldSky sky = ReadSky(ref reader);
            ulong tick = reader.ReadVarUInt64();
            string rules = reader.ReadString(MaximumRulesBytes);
            uint balloons = reader.ReadFixedUInt32();
            uint revealed = reader.ReadFixedUInt32();
            uint count = reader.ReadVarUInt32();
            if (count > C3ControlSet.MaximumSlot) throw new C3WireFormatException("Invalid stock count.");
            var stocks = new C3PlayerResourceLedger[count];
            for (int index = 0; index < stocks.Length; index++)
            {
                var stock = new C3PlayerResourceLedger { PlayerSlot = ReadSlot(ref reader).Value };
                foreach (C3ResourceKind kind in Kinds)
                {
                    uint amount = reader.ReadVarUInt32();
                    if (amount > int.MaxValue) throw new C3WireFormatException("Invalid stock.");
                    stock.Credit(kind, (int)amount);
                }
                stocks[index] = stock;
            }
            reader.EnsureComplete();
            C3MatchRules matchRules;
            try { matchRules = C3MatchRules.FromText(rules); }
            catch (System.FormatException) { throw new C3WireFormatException("Invalid fog state."); }
            return (sky, tick, new C3FogState(matchRules, C3ControlSet.FromMask(balloons), C3ControlSet.FromMask(revealed)),
                stocks);
        }

        // What a client is shown of a world edit, as a replay records it
        // (C3ReplayRecordKind.WorldView): the sky with the server's tick, as
        // WorldEdited starts, then its fog state when one was sent.
        public static byte[] View(in C3WorldSky sky, ulong tick, C3FogState? fog)
        {
            C3WireWriter writer = new(64, Allocator.Temp);
            try
            {
                WriteSky(ref writer, sky);
                writer.WriteVarUInt64(tick);
                writer.WriteBoolean(fog.HasValue);
                if (fog is { } state)
                {
                    writer.WriteString(state.Rules.ToText());
                    writer.WriteFixedUInt32(state.Balloons.Mask);
                    writer.WriteFixedUInt32(state.Revealed.Mask);
                }
                return writer.AsSpan().ToArray();
            }
            finally { writer.Dispose(); }
        }

        // A WorldEdited packet's view, without its stocks; its rules stay text.
        public static byte[] View(ReadOnlySpan<byte> worldEdited)
        {
            C3WireReader reader = new(worldEdited);
            C3WorldSky sky = ReadSky(ref reader);
            ulong tick = reader.ReadVarUInt64();
            string rules = reader.ReadString(MaximumRulesBytes);
            uint balloons = reader.ReadFixedUInt32();
            uint revealed = reader.ReadFixedUInt32();
            C3WireWriter writer = new(64 + rules.Length, Allocator.Temp);
            try
            {
                WriteSky(ref writer, sky);
                writer.WriteVarUInt64(tick);
                writer.WriteBoolean(true);
                writer.WriteString(rules);
                writer.WriteFixedUInt32(balloons);
                writer.WriteFixedUInt32(revealed);
                return writer.AsSpan().ToArray();
            }
            finally { writer.Dispose(); }
        }

        public static (C3WorldSky Sky, ulong Tick, C3FogState? Fog) ReadView(ReadOnlySpan<byte> payload)
        {
            C3WireReader reader = new(payload);
            C3WorldSky sky = ReadSky(ref reader);
            ulong tick = reader.ReadVarUInt64();
            C3FogState? fog = null;
            if (reader.ReadBoolean())
            {
                string rules = reader.ReadString(MaximumRulesBytes);
                uint balloons = reader.ReadFixedUInt32();
                uint revealed = reader.ReadFixedUInt32();
                C3MatchRules matchRules;
                try { matchRules = C3MatchRules.FromText(rules); }
                catch (System.FormatException) { throw new C3WireFormatException("Invalid fog state."); }
                fog = new C3FogState(matchRules, C3ControlSet.FromMask(balloons), C3ControlSet.FromMask(revealed));
            }
            reader.EnsureComplete();
            return (sky, tick, fog);
        }

        private static void WriteSky(ref C3WireWriter writer, in C3WorldSky sky)
        {
            writer.WriteFloat2(sky.Wind);
            writer.WriteByte((byte)sky.Weather);
            writer.WriteByte((byte)sky.Precipitation);
            writer.WriteBoolean(sky.Cycle);
            writer.WriteFloat(sky.ClockSpeed);
            writer.WriteBoolean(sky.Hour.HasValue);
            if (sky.Hour is { } hour) writer.WriteFloat(hour);
            writer.WriteBoolean(sky.AnchorHour.HasValue);
            if (sky.AnchorHour is { } anchor) writer.WriteFloat(anchor);
            writer.WriteVarUInt64(sky.HourTick);
            writer.WriteFixedUInt32(sky.Seed);
            writer.WriteByte(sky.Drawn is { } drawn ? (byte)(1 + (byte)drawn) : (byte)0);
            writer.WriteBoolean(sky.ChangeTick.HasValue);
            if (sky.ChangeTick is { } change)
            {
                writer.WriteVarUInt64(change);
                writer.WriteFloat(sky.ChangeFrom.Clouds);
                writer.WriteFloat(sky.ChangeFrom.Precipitation);
                writer.WriteFloat2(sky.ChangeFrom.Wind);
                writer.WriteFloat(sky.ChangeFrom.Gust);
                WriteDouble(ref writer, sky.DriftFrom.x);
                WriteDouble(ref writer, sky.DriftFrom.y);
                WriteDouble(ref writer, sky.FogDriftFrom.x);
                WriteDouble(ref writer, sky.FogDriftFrom.y);
                writer.WriteFloat(sky.WetFrom);
            }
        }

        private static void WriteDouble(ref C3WireWriter writer, double value)
        {
            ulong bits = math.asulong(value);
            writer.WriteFixedUInt32((uint)bits);
            writer.WriteFixedUInt32((uint)(bits >> 32));
        }

        private static double ReadDouble(ref C3WireReader reader)
        {
            ulong low = reader.ReadFixedUInt32();
            return math.asdouble(low | (ulong)reader.ReadFixedUInt32() << 32);
        }

        private static C3WorldSky ReadSky(ref C3WireReader reader)
        {
            var sky = new C3WorldSky
            {
                Wind = reader.ReadFloat2(), Weather = reader.ReadByte(), Precipitation = reader.ReadByte(), Cycle = reader.ReadBoolean(),
                ClockSpeed = reader.ReadFloat(), Hour = reader.ReadBoolean() ? reader.ReadFloat() : null,
                AnchorHour = reader.ReadBoolean() ? reader.ReadFloat() : null,
                HourTick = reader.ReadVarUInt64(),
                Seed = reader.ReadFixedUInt32()
            };
            byte drawn = reader.ReadByte();
            if (drawn > 0) sky.Drawn = (C3WeatherStrengthRule)(drawn - 1);
            if (reader.ReadBoolean())
            {
                sky.ChangeTick = reader.ReadVarUInt64();
                sky.ChangeFrom = new C3WeatherState
                {
                    Clouds = reader.ReadFloat(), Precipitation = reader.ReadFloat(), Wind = reader.ReadFloat2(), Gust = reader.ReadFloat()
                };
                sky.DriftFrom = new double2(ReadDouble(ref reader), ReadDouble(ref reader));
                sky.FogDriftFrom = new double2(ReadDouble(ref reader), ReadDouble(ref reader));
                sky.WetFrom = reader.ReadFloat();
            }
            if (!sky.IsValid) throw new C3WireFormatException("Invalid sky.");
            return sky;
        }

        // The bans among them (C3MatchContentRules) run long.
        private const int MaximumRulesBytes = 32 * 1024;
        private const int MaximumRuleBytes = 64;

        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly C3ResourceKind[] Kinds =
        {
            C3ResourceKind.Food, C3ResourceKind.Wood, C3ResourceKind.Stone,
            C3ResourceKind.Gold, C3ResourceKind.Iron, C3ResourceKind.Coal
        };

        private static void Write(ref C3WireWriter writer, in C3WorldEdit change)
        {
            Fields fields = 0;
            if (change.Hours.HasValue) fields |= Fields.Hours;
            if (change.Wind.HasValue) fields |= Fields.Wind;
            if (change.Cycle.HasValue) fields |= Fields.Cycle;
            if (change.ClockSpeed.HasValue) fields |= Fields.ClockSpeed;
            if (change.Weather.HasValue) fields |= Fields.Weather;
            if (change.RuleKey != null) fields |= Fields.Rule;
            if (change.BalloonPlayer.HasValue) fields |= Fields.Balloon;
            if (change.ResourcePlayer.HasValue) fields |= Fields.Resource;
            if (change.HourSet.HasValue) fields |= Fields.HourSet;
            if (change.Precipitation.HasValue) fields |= Fields.Precipitation;
            writer.WriteVarUInt32((uint)fields);
            if (change.Hours is { } hours) writer.WriteFloat(hours);
            if (change.Wind is { } wind) writer.WriteFloat2(wind);
            if (change.Cycle is { } cycle) writer.WriteBoolean(cycle);
            if (change.ClockSpeed is { } speed) writer.WriteFloat(speed);
            if (change.Weather is { } weather) writer.WriteByte((byte)weather);
            if (change.RuleKey is { } key)
            {
                writer.WriteString(key);
                writer.WriteString(change.RuleValue);
            }
            if (change.BalloonPlayer is { } player)
            {
                writer.WriteVarUInt32(player.Value);
                writer.WriteBoolean(change.Balloon);
            }
            if (change.ResourcePlayer is { } owner)
            {
                writer.WriteVarUInt32(owner.Value);
                writer.WriteByte((byte)change.ResourceKind);
                writer.WriteVarUInt32((uint)change.ResourceAmount);
            }
            if (change.HourSet is { } set) writer.WriteBoolean(set);
            if (change.Precipitation is { } precipitation) writer.WriteByte((byte)precipitation);
        }

        private static C3WorldEdit Read(ref C3WireReader reader)
        {
            var fields = (Fields)reader.ReadVarUInt32();
            var change = new C3WorldEdit();
            if ((fields & Fields.Hours) != 0) change.Hours = reader.ReadFloat();
            if ((fields & Fields.Wind) != 0) change.Wind = reader.ReadFloat2();
            if ((fields & Fields.Cycle) != 0) change.Cycle = reader.ReadBoolean();
            if ((fields & Fields.ClockSpeed) != 0) change.ClockSpeed = reader.ReadFloat();
            if ((fields & Fields.Weather) != 0) change.Weather = reader.ReadByte();
            if ((fields & Fields.Rule) != 0)
            {
                change.RuleKey = reader.ReadString(MaximumRuleBytes);
                change.RuleValue = reader.ReadString(MaximumRuleBytes);
            }
            if ((fields & Fields.Balloon) != 0)
            {
                change.BalloonPlayer = ReadSlot(ref reader);
                change.Balloon = reader.ReadBoolean();
            }
            if ((fields & Fields.Resource) != 0)
            {
                change.ResourcePlayer = ReadSlot(ref reader);
                change.ResourceKind = (C3ResourceKind)reader.ReadByte();
                uint amount = reader.ReadVarUInt32();
                if (amount > int.MaxValue) throw new C3WireFormatException("Invalid resource amount.");
                change.ResourceAmount = (int)amount;
            }
            if ((fields & Fields.HourSet) != 0) change.HourSet = reader.ReadBoolean();
            if ((fields & Fields.Precipitation) != 0) change.Precipitation = reader.ReadByte();
            if (!change.IsValid) throw new C3WireFormatException("Invalid cheat change.");
            return change;
        }

        private static PlayerSlotId ReadSlot(ref C3WireReader reader)
        {
            uint slot = reader.ReadVarUInt32();
            if (slot is 0 or > C3ControlSet.MaximumSlot) throw new C3WireFormatException("Invalid player slot.");
            return new PlayerSlotId(slot);
        }
    }
}
