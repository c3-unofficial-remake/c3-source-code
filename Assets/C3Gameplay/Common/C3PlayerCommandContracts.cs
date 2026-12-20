// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Mathematics;

namespace C3World
{
    // Producers[i] takes Amounts[i], in order: one command for every
    // selected host. A producer may recur, so payment order holds.
    public readonly struct C3ProductionCommand
    {
        public C3ProductionCommand(
            WorldEntityId producer,
            C3Gameplay.C3ProductionCommandKind kind,
            C3Gameplay.C3NationUnitId product,
            int amount,
            float2 rallyPoint)
            : this(new[] { producer }, kind, product, new[] { amount }, rallyPoint)
        {
        }

        public C3ProductionCommand(
            WorldEntityId[] producers,
            C3Gameplay.C3ProductionCommandKind kind,
            C3Gameplay.C3NationUnitId product,
            int[] amounts,
            float2 rallyPoint)
        {
            Producers = producers;
            Kind = kind;
            Product = product;
            Amounts = amounts;
            RallyPoint = rallyPoint;
        }

        public WorldEntityId[] Producers { get; }
        public C3Gameplay.C3ProductionCommandKind Kind { get; }
        public C3Gameplay.C3NationUnitId Product { get; }
        public int[] Amounts { get; }
        public float2 RallyPoint { get; }
    }

    internal static class C3ProductionCommandCodec
    {
        private static bool HasAmount(C3Gameplay.C3ProductionCommandKind kind) =>
            kind is C3Gameplay.C3ProductionCommandKind.Enqueue or C3Gameplay.C3ProductionCommandKind.Cancel or
                C3Gameplay.C3ProductionCommandKind.Unload or C3Gameplay.C3ProductionCommandKind.ReleaseMineWorkers;

        public static void Marshal(
            C3ProductionCommand command,
            C3WorldCatalogs catalogs,
            ref C3WireWriter writer)
        {
            writer.WriteByte((byte)command.Kind);
            switch (command.Kind)
            {
                case C3Gameplay.C3ProductionCommandKind.Enqueue:
                case C3Gameplay.C3ProductionCommandKind.Cancel:
                case C3Gameplay.C3ProductionCommandKind.Unload:
                    C3CatalogWire.WriteObject(ref writer, catalogs, command.Product);
                    break;
                case C3Gameplay.C3ProductionCommandKind.SetRallyPoint:
                    writer.WriteFloat2(command.RallyPoint);
                    break;
                case C3Gameplay.C3ProductionCommandKind.ReleaseMineWorkers:
                    writer.WriteVarUInt32(catalogs.Match.IndexOrNone(command.Product).Value);
                    break;
                case C3Gameplay.C3ProductionCommandKind.OpenGate:
                case C3Gameplay.C3ProductionCommandKind.CloseGate:
                case C3Gameplay.C3ProductionCommandKind.UnloadAll:
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(command.Kind));
            }

            writer.WriteVarUInt32(checked((uint)command.Producers.Length));
            for (int index = 0; index < command.Producers.Length; index++)
            {
                writer.WriteVarUInt64(command.Producers[index].Value);
                if (HasAmount(command.Kind)) writer.WriteInt32(command.Amounts[index]);
            }
        }

        internal static C3ProductionCommand Unmarshal(ref C3WireReader reader, C3WorldCatalogs catalogs)
        {
            byte rawKind = reader.ReadByte();
            if (!Enum.IsDefined(typeof(C3Gameplay.C3ProductionCommandKind), rawKind))
            {
                throw new C3WireFormatException("The production command kind is invalid.");
            }

            C3Gameplay.C3ProductionCommandKind kind =
                (C3Gameplay.C3ProductionCommandKind)rawKind;
            C3Gameplay.C3NationUnitId product = default;
            float2 rallyPoint = default;
            switch (kind)
            {
                case C3Gameplay.C3ProductionCommandKind.Enqueue:
                case C3Gameplay.C3ProductionCommandKind.Cancel:
                case C3Gameplay.C3ProductionCommandKind.Unload:
                    product = C3CatalogWire.ReadObject(ref reader, catalogs);
                    break;
                case C3Gameplay.C3ProductionCommandKind.ReleaseMineWorkers:
                    product = catalogs.Match.IdOrNone(new C3Gameplay.C3NationUnitIndex { Value = reader.ReadVarUInt32() });
                    break;
                case C3Gameplay.C3ProductionCommandKind.SetRallyPoint:
                    rallyPoint = reader.ReadFloat2();
                    if (!math.all(math.isfinite(rallyPoint)))
                    {
                        throw new C3WireFormatException("The rally point is invalid.");
                    }
                    break;
            }

            uint count = reader.ReadVarUInt32();
            if (count == 0 || count > C3MatchRules.MaximumWorldObjects || count > reader.RemainingBytes)
                throw new C3WireFormatException("The producer count is invalid.");
            var producers = new WorldEntityId[count];
            var amounts = new int[count];
            for (int index = 0; index < producers.Length; index++)
            {
                producers[index] = new WorldEntityId(reader.ReadVarUInt64());
                if (!producers[index].IsValid)
                    throw new C3WireFormatException("The producer ID is invalid.");
                if (!HasAmount(kind)) continue;
                int amount = amounts[index] = reader.ReadInt32();
                if (amount > C3MatchRules.MaximumWorldObjects || (kind == C3Gameplay.C3ProductionCommandKind.ReleaseMineWorkers
                        ? amount <= 0 : amount == 0 || amount < -1))
                    throw new C3WireFormatException("The production amount is invalid.");
            }

            reader.EnsureComplete();
            return new C3ProductionCommand(producers, kind, product, amounts, rallyPoint);
        }
    }

    public enum C3ConstructionTargetKind : byte
    {
        Ground = 1,
        ResourceDeposit = 2,
        ExistingBuilding = 3,
        WallLine = 4,
        // Ground sites planned together, laid in order as one command.
        Sites = 5
    }

    public readonly struct C3ConstructionTarget
    {
        private C3ConstructionTarget(
            C3ConstructionTargetKind kind,
            float2 groundPosition,
            WorldEntityId depositEntityId,
            int2[]? wallCells = null,
            float2[]? sites = null)
        {
            Kind = kind;
            GroundPosition = groundPosition;
            DepositEntityId = depositEntityId;
            this.wallCells = wallCells;
            this.sites = sites;
        }

        private readonly int2[]? wallCells;
        private readonly float2[]? sites;

        public C3ConstructionTargetKind Kind { get; }
        public float2 GroundPosition { get; }
        public WorldEntityId DepositEntityId { get; }
        // Wire cells are floor(Unity X, Unity Z), in chain order. The wall
        // raster converts these with C3WallLayout.FromUnityCell after intake.
        public IReadOnlyList<int2> WallCells => wallCells ?? Array.Empty<int2>();
        // Ground positions in the order they are laid.
        public IReadOnlyList<float2> Sites => sites ?? Array.Empty<float2>();

        public static C3ConstructionTarget Ground(float2 position) =>
            new(C3ConstructionTargetKind.Ground, position, default);

        public static C3ConstructionTarget Deposit(WorldEntityId entityId) =>
            new(C3ConstructionTargetKind.ResourceDeposit, default, entityId);

        public static C3ConstructionTarget Existing(WorldEntityId entityId) =>
            new(C3ConstructionTargetKind.ExistingBuilding, default, entityId);

        public static C3ConstructionTarget Wall(int2[] cells) =>
            new(C3ConstructionTargetKind.WallLine, default, default, cells);

        public static C3ConstructionTarget Ground(float2[] sites) =>
            new(C3ConstructionTargetKind.Sites, default, default, sites: sites);
    }

    public readonly struct C3ConstructBuildingCommand
    {
        public C3ConstructBuildingCommand(
            WorldEntityId[] builders,
            C3Gameplay.C3NationUnitId definition,
            C3ConstructionTarget target,
            C3Gameplay.C3OrderQueueMode queueMode = C3Gameplay.C3OrderQueueMode.Replace)
        {
            Builders = builders;
            Definition = definition;
            Target = target;
            QueueMode = queueMode;
        }

        public WorldEntityId[] Builders { get; }
        public C3Gameplay.C3NationUnitId Definition { get; }
        public C3ConstructionTarget Target { get; }
        public C3Gameplay.C3OrderQueueMode QueueMode { get; }
    }

    // The members a squad command names: the officer's troops and leaders
    // the client recruited, or none for the server to recruit.
    internal static class C3SquadMembersCodec
    {
        internal const int MaximumMemberCount = C3MatchRules.MaximumWorldObjects;

        public static void Write(IReadOnlyList<WorldEntityId> ids, ref C3WireWriter writer)
        {
            writer.WriteVarUInt32(checked((uint)ids.Count));
            for (int index = 0; index < ids.Count; index++)
                writer.WriteVarUInt64(ids[index].Value);
        }

        public static WorldEntityId[] Read(ref C3WireReader reader)
        {
            uint count = reader.ReadVarUInt32();
            if (count == 0) return Array.Empty<WorldEntityId>();
            if (count > MaximumMemberCount || count > reader.RemainingBytes)
                throw new C3WireFormatException("Invalid squad member count.");
            WorldEntityId[] ids = new WorldEntityId[checked((int)count)];
            var unique = new HashSet<ulong>(ids.Length);
            for (int index = 0; index < ids.Length; index++)
            {
                ulong value = reader.ReadVarUInt64();
                if (value == 0 || !unique.Add(value)) throw new C3WireFormatException("Invalid squad member.");
                ids[index] = new WorldEntityId(value);
            }
            return ids;
        }
    }

    internal static class C3CommandMembers
    {
        public static void Write(WorldEntityId[] ids, ref C3WireWriter writer)
        {
            writer.WriteVarUInt32(checked((uint)ids.Length));
            for (int index = 0; index < ids.Length; index++)
                writer.WriteVarUInt64(ids[index].Value);
        }

        public static WorldEntityId[] ReadUnique(
            ref C3WireReader reader,
            int maximumCount,
            string countError,
            string memberError) =>
            ReadUnique(ref reader, maximumCount, countError, memberError, out _);

        public static WorldEntityId[] ReadUnique(
            ref C3WireReader reader,
            int maximumCount,
            string countError,
            string memberError,
            out HashSet<ulong> unique)
        {
            uint count = reader.ReadVarUInt32();
            if (count == 0 || count > maximumCount || count > reader.RemainingBytes)
                throw new C3WireFormatException(countError);

            WorldEntityId[] ids = new WorldEntityId[checked((int)count)];
            unique = new HashSet<ulong>(ids.Length);
            for (int index = 0; index < ids.Length; index++)
            {
                ulong value = reader.ReadVarUInt64();
                if (value == 0 || !unique.Add(value))
                    throw new C3WireFormatException(memberError);
                ids[index] = new WorldEntityId(value);
            }
            return ids;
        }

        public static void EnsureNoSelfTarget(HashSet<ulong> members, WorldEntityId target, string error)
        {
            if (members.Contains(target.Value))
                throw new C3WireFormatException(error);
        }
    }

    internal static class C3ConstructBuildingCommandCodec
    {
        internal const int MaximumCommandBuilderCount = C3MatchRules.MaximumWorldObjects;
        // The original lays a wall without a length limit; the packet's bytes bound
        // it (PlayerCommandGateway.Fits).
        internal const int MaximumWallCellCount = C3MatchRules.MaximumWorldObjects;
        // A planned group of sites: as many as cheat placement takes at once.
        internal const int MaximumSiteCount = 64;

        public static void Marshal(
            C3ConstructBuildingCommand command,
            C3WorldCatalogs catalogs,
            ref C3WireWriter writer)
        {
            C3CommandMembers.Write(command.Builders, ref writer);
            C3CatalogWire.WriteObject(ref writer, catalogs, command.Definition);
            writer.WriteByte((byte)command.QueueMode);
            writer.WriteByte((byte)command.Target.Kind);
            if (command.Target.Kind == C3ConstructionTargetKind.Ground)
            {
                writer.WriteFloat2(command.Target.GroundPosition);
            }
            else if (command.Target.Kind == C3ConstructionTargetKind.WallLine)
            {
                writer.WriteVarUInt32(checked((uint)command.Target.WallCells.Count));
                foreach (int2 cell in command.Target.WallCells)
                {
                    writer.WriteInt32(cell.x);
                    writer.WriteInt32(cell.y);
                }
            }
            else if (command.Target.Kind == C3ConstructionTargetKind.Sites)
            {
                writer.WriteVarUInt32(checked((uint)command.Target.Sites.Count));
                foreach (float2 site in command.Target.Sites) writer.WriteFloat2(site);
            }
            else
            {
                writer.WriteVarUInt64(command.Target.DepositEntityId.Value);
            }
        }

        internal static C3ConstructBuildingCommand Unmarshal(ref C3WireReader reader, C3WorldCatalogs catalogs)
        {
            WorldEntityId[] builders = C3CommandMembers.ReadUnique(ref reader, MaximumCommandBuilderCount,
                "The construction builder count is invalid.", "A construction builder ID is invalid.");

            C3Gameplay.C3NationUnitId definition = C3CatalogWire.ReadObject(ref reader, catalogs);
            byte queueMode = reader.ReadByte();
            if (queueMode != (byte)C3Gameplay.C3OrderQueueMode.Replace &&
                queueMode != (byte)C3Gameplay.C3OrderQueueMode.Append)
                throw new C3WireFormatException("The construction queue mode is invalid.");
            byte targetValue = reader.ReadByte();
            C3ConstructionTarget target;
            if (targetValue == (byte)C3ConstructionTargetKind.Ground)
            {
                float2 position = reader.ReadFloat2();
                if (!math.all(math.isfinite(position)))
                {
                    throw new C3WireFormatException(
                        "The construction position is invalid.");
                }

                target = C3ConstructionTarget.Ground(position);
            }
            else if (targetValue ==
                     (byte)C3ConstructionTargetKind.ResourceDeposit)
            {
                WorldEntityId deposit = new(reader.ReadVarUInt64());
                if (!deposit.IsValid)
                {
                    throw new C3WireFormatException(
                        "The construction deposit is invalid.");
                }

                target = C3ConstructionTarget.Deposit(deposit);
            }
            else if (targetValue ==
                     (byte)C3ConstructionTargetKind.ExistingBuilding)
            {
                WorldEntityId building = new(reader.ReadVarUInt64());
                if (!building.IsValid)
                {
                    throw new C3WireFormatException(
                        "The construction building is invalid.");
                }

                target = C3ConstructionTarget.Existing(building);
            }
            else if (targetValue == (byte)C3ConstructionTargetKind.WallLine)
            {
                uint cellCount = reader.ReadVarUInt32();
                if (cellCount == 0 || cellCount > MaximumWallCellCount || cellCount > reader.RemainingBytes / 8)
                {
                    throw new C3WireFormatException(
                        "The wall cell count is invalid.");
                }

                int2[] cells = new int2[cellCount];
                for (int index = 0; index < cells.Length; index++)
                    cells[index] = new int2(reader.ReadInt32(), reader.ReadInt32());
                target = C3ConstructionTarget.Wall(cells);
            }
            else if (targetValue == (byte)C3ConstructionTargetKind.Sites)
            {
                uint siteCount = reader.ReadVarUInt32();
                if (siteCount == 0 || siteCount > MaximumSiteCount)
                    throw new C3WireFormatException("The construction site count is invalid.");
                float2[] sites = new float2[siteCount];
                for (int index = 0; index < sites.Length; index++)
                {
                    sites[index] = reader.ReadFloat2();
                    if (!math.all(math.isfinite(sites[index])))
                        throw new C3WireFormatException("A construction site position is invalid.");
                }

                target = C3ConstructionTarget.Ground(sites);
            }
            else
            {
                throw new C3WireFormatException(
                    "The construction target kind is invalid.");
            }

            reader.EnsureComplete();
            return new C3ConstructBuildingCommand(builders, definition, target,
                (C3Gameplay.C3OrderQueueMode)queueMode);
        }
    }

    public readonly struct C3MoveFormationCommand
    {
        public C3MoveFormationCommand(
            WorldEntityId[] entityIds,
            float2 targetPosition,
            float2 targetDirection,
            C3Gameplay.C3OrderQueueMode queueMode = C3Gameplay.C3OrderQueueMode.Replace,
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
            LoosePosition = loosePosition;
            LooseFacing = looseFacing;
            CenterOnFirstRow = centerOnFirstRow;
            OnPoint = onPoint;
            KeepFacing = keepFacing;
            EntityIds = entityIds;
            TargetPosition = targetPosition;
            TargetDirection = targetDirection;
            QueueMode = queueMode;
            Patrol = patrol;
            AttackMove = attackMove;
            AttackPoint = attackPoint;
            FormationDefinitionId = formationDefinitionId;
        }

        public WorldEntityId[] EntityIds { get; }
        public float2 TargetPosition { get; }
        public float2 TargetDirection { get; }
        public C3Gameplay.C3OrderQueueMode QueueMode { get; }
        public bool Patrol { get; }
        public bool AttackMove { get; }
        public bool AttackPoint { get; }
        public int FormationDefinitionId { get; }
        public bool CenterOnFirstRow { get; }
        // Every group goes to the target itself, squads without their
        // offsets: the minimap order.
        public bool OnPoint { get; }
        // Where the player's selection group stands and faces after its last
        // move; zero facing before any.
        public float2 LoosePosition { get; }
        public float2 LooseFacing { get; }
        // Ctrl: each squad keeps its own heading; the target direction is
        // the loose units'.
        public bool KeepFacing { get; }
    }

    internal static class C3MoveFormationCommandCodec
    {
        internal const int MaximumMemberCount = C3MatchRules.MaximumWorldObjects;

        public static void Marshal(
            C3MoveFormationCommand command,
            ref C3WireWriter writer)
        {
            C3CommandMembers.Write(command.EntityIds, ref writer);
            writer.WriteFloat2(command.TargetPosition);
            writer.WriteFloat2(command.TargetDirection);
            writer.WriteByte((byte)command.QueueMode);
            writer.WriteByte(command.AttackMove ? (byte)1 : (byte)0);
            writer.WriteByte(command.AttackPoint ? (byte)1 : (byte)0);
            writer.WriteByte(command.Patrol ? (byte)1 : (byte)0);
            writer.WriteVarUInt32(checked((uint)command.FormationDefinitionId));
            writer.WriteByte(command.CenterOnFirstRow ? (byte)1 : (byte)0);
            writer.WriteByte(command.OnPoint ? (byte)1 : (byte)0);
            writer.WriteByte(command.KeepFacing ? (byte)1 : (byte)0);
            writer.WriteFloat2(command.LoosePosition);
            writer.WriteFloat2(command.LooseFacing);
        }

        internal static C3MoveFormationCommand Unmarshal(ref C3WireReader reader)
        {
            WorldEntityId[] entityIds = C3CommandMembers.ReadUnique(ref reader, MaximumMemberCount,
                "The formation member count is invalid.", "A formation member ID is invalid.");

            float2 targetPosition = reader.ReadFloat2();
            float2 targetDirection = reader.ReadFloat2();
            byte queueMode = reader.ReadByte();
            byte attackMove = reader.ReadByte();
            byte attackPoint = reader.ReadByte();
            byte patrol = reader.ReadByte();
            uint formationDefinitionId = reader.ReadVarUInt32();
            byte centerOnFirstRow = reader.ReadByte();
            byte onPoint = reader.ReadByte();
            byte keepFacing = reader.ReadByte();
            float2 loosePosition = reader.ReadFloat2();
            float2 looseFacing = reader.ReadFloat2();
            if (!math.all(math.isfinite(loosePosition)) || !math.all(math.isfinite(looseFacing)) ||
                attackMove > 1 || attackPoint > 1 || patrol > 1 || centerOnFirstRow > 1 || onPoint > 1 || keepFacing > 1 ||
                patrol != 0 && (attackMove != 0 || attackPoint != 0 || formationDefinitionId != 0))
            {
                throw new C3WireFormatException(
                    "The formation order mode is invalid.");
            }
            if (queueMode != (byte)C3Gameplay.C3OrderQueueMode.Replace &&
                queueMode != (byte)C3Gameplay.C3OrderQueueMode.Append)
                throw new C3WireFormatException("The formation queue mode is invalid.");
            if (formationDefinitionId > int.MaxValue)
            {
                throw new C3WireFormatException(
                    "The formation definition ID is invalid.");
            }
            reader.EnsureComplete();
            if (!math.all(math.isfinite(targetPosition)) ||
                !math.all(math.isfinite(targetDirection)) ||
                !math.isfinite(math.lengthsq(targetDirection)))
            {
                throw new C3WireFormatException(
                    "The formation destination is invalid.");
            }

            return new C3MoveFormationCommand(
                entityIds,
                targetPosition,
                targetDirection,
                (C3Gameplay.C3OrderQueueMode)queueMode,
                attackMove != 0,
                attackPoint != 0,
                (int)formationDefinitionId, patrol != 0, centerOnFirstRow != 0, onPoint != 0, keepFacing != 0,
                loosePosition, looseFacing);
        }
    }

    public readonly struct C3AttackEntitiesCommand
    {
        public C3AttackEntitiesCommand(
            WorldEntityId[] entityIds,
            WorldEntityId targetEntityId,
            C3Gameplay.C3OrderQueueMode queueMode,
            bool preferLongRange = false)
        {
            EntityIds = entityIds;
            TargetEntityId = targetEntityId;
            QueueMode = queueMode;
            PreferLongRange = preferLongRange;
        }

        public WorldEntityId[] EntityIds { get; }
        public WorldEntityId TargetEntityId { get; }
        public C3Gameplay.C3OrderQueueMode QueueMode { get; }
        public bool PreferLongRange { get; }
    }

    internal static class C3AttackEntitiesCommandCodec
    {
        internal const int MaximumMemberCount = C3MatchRules.MaximumWorldObjects;

        public static void Marshal(
            C3AttackEntitiesCommand command,
            ref C3WireWriter writer)
        {
            C3CommandMembers.Write(command.EntityIds, ref writer);
            writer.WriteVarUInt64(command.TargetEntityId.Value);
            writer.WriteByte((byte)command.QueueMode);
            writer.WriteBoolean(command.PreferLongRange);
        }

        internal static C3AttackEntitiesCommand Unmarshal(ref C3WireReader reader)
        {
            WorldEntityId[] entityIds = C3CommandMembers.ReadUnique(ref reader, MaximumMemberCount,
                "The attack member count is invalid.", "An attack member ID is invalid.",
                out HashSet<ulong> uniqueMembers);

            ulong targetValue = reader.ReadVarUInt64();
            byte mode = reader.ReadByte();
            bool preferLongRange = reader.ReadBoolean();
            reader.EnsureComplete();
            if (targetValue == 0 ||
                !Enum.IsDefined(typeof(C3Gameplay.C3OrderQueueMode), mode))
            {
                throw new C3WireFormatException("The attack command is invalid.");
            }

            WorldEntityId target = new(targetValue);
            C3CommandMembers.EnsureNoSelfTarget(uniqueMembers, target, "An attacker cannot target itself.");

            return new C3AttackEntitiesCommand(
                entityIds,
                target,
                (C3Gameplay.C3OrderQueueMode)mode,
                preferLongRange);
        }
    }

    public readonly struct C3CombatEntitiesCommand
    {
        public C3CombatEntitiesCommand(
            WorldEntityId[] entityIds,
            WorldEntityId targetEntityId,
            C3Gameplay.C3OrderQueueMode queueMode,
            C3Gameplay.C3CombatEntityCommandKind kind)
        {
            EntityIds = entityIds;
            TargetEntityId = targetEntityId;
            QueueMode = queueMode;
            Kind = kind;
        }

        public WorldEntityId[] EntityIds { get; }
        public WorldEntityId TargetEntityId { get; }
        public C3Gameplay.C3OrderQueueMode QueueMode { get; }
        public C3Gameplay.C3CombatEntityCommandKind Kind { get; }
    }

    internal static class C3CombatEntitiesCommandCodec
    {
        internal const int MaximumMemberCount = C3MatchRules.MaximumWorldObjects;

        public static void Marshal(
            C3CombatEntitiesCommand command,
            ref C3WireWriter writer)
        {
            C3CommandMembers.Write(command.EntityIds, ref writer);
            writer.WriteVarUInt64(command.TargetEntityId.Value);
            writer.WriteByte((byte)command.QueueMode);
            writer.WriteByte((byte)command.Kind);
        }

        internal static C3CombatEntitiesCommand Unmarshal(ref C3WireReader reader)
        {
            WorldEntityId[] ids = C3CommandMembers.ReadUnique(ref reader, MaximumMemberCount,
                "The combat member count is invalid.", "A combat member ID is invalid.",
                out HashSet<ulong> unique);

            ulong targetValue = reader.ReadVarUInt64();
            byte queueMode = reader.ReadByte();
            byte kind = reader.ReadByte();
            reader.EnsureComplete();
            if ((targetValue == 0 && kind is <= (byte)C3Gameplay.C3CombatEntityCommandKind.Capture or
                    (byte)C3Gameplay.C3CombatEntityCommandKind.Board) ||
                !Enum.IsDefined(typeof(C3Gameplay.C3OrderQueueMode), queueMode) ||
                !Enum.IsDefined(typeof(C3Gameplay.C3CombatEntityCommandKind), kind))
            {
                throw new C3WireFormatException("The combat command is invalid.");
            }

            WorldEntityId target = targetValue == 0 ? default : new WorldEntityId(targetValue);
            if ((C3Gameplay.C3CombatEntityCommandKind)kind != C3Gameplay.C3CombatEntityCommandKind.Guard)
                C3CommandMembers.EnsureNoSelfTarget(unique, target, "A combat member cannot target itself.");

            return new C3CombatEntitiesCommand(
                ids,
                target,
                (C3Gameplay.C3OrderQueueMode)queueMode,
                (C3Gameplay.C3CombatEntityCommandKind)kind);
        }
    }

    public readonly struct C3GatherEntitiesCommand
    {
        public C3GatherEntitiesCommand(
            WorldEntityId[] entityIds,
            WorldEntityId targetEntityId,
            C3Gameplay.C3OrderQueueMode queueMode)
        {
            EntityIds = entityIds;
            TargetEntityId = targetEntityId;
            QueueMode = queueMode;
        }

        public WorldEntityId[] EntityIds { get; }
        public WorldEntityId TargetEntityId { get; }
        public C3Gameplay.C3OrderQueueMode QueueMode { get; }
    }

    internal static class C3GatherEntitiesCommandCodec
    {
        internal const int MaximumMemberCount = C3MatchRules.MaximumWorldObjects;

        public static void Marshal(
            C3GatherEntitiesCommand command,
            ref C3WireWriter writer)
        {
            C3CommandMembers.Write(command.EntityIds, ref writer);
            writer.WriteVarUInt64(command.TargetEntityId.Value);
            writer.WriteByte((byte)command.QueueMode);
        }

        internal static C3GatherEntitiesCommand Unmarshal(ref C3WireReader reader)
        {
            WorldEntityId[] entityIds = C3CommandMembers.ReadUnique(ref reader, MaximumMemberCount,
                "The gather member count is invalid.", "A gather member ID is invalid.",
                out HashSet<ulong> uniqueMembers);

            WorldEntityId target = new(reader.ReadVarUInt64());
            byte mode = reader.ReadByte();
            reader.EnsureComplete();
            if (!target.IsValid || uniqueMembers.Contains(target.Value) ||
                !Enum.IsDefined(typeof(C3Gameplay.C3OrderQueueMode), mode))
            {
                throw new C3WireFormatException(
                    "The gather target ID is invalid.");
            }

            return new C3GatherEntitiesCommand(
                entityIds,
                target,
                (C3Gameplay.C3OrderQueueMode)mode);
        }
    }

    public readonly struct C3DeleteEntitiesCommand
    {
        public C3DeleteEntitiesCommand(WorldEntityId[] entityIds)
        {
            EntityIds = entityIds;
        }

        public WorldEntityId[] EntityIds { get; }
    }

    internal static class C3DeleteEntitiesCommandCodec
    {
        internal const int MaximumEntityCount = C3MatchRules.MaximumWorldObjects;

        public static void Marshal(
            C3DeleteEntitiesCommand command,
            ref C3WireWriter writer) =>
            C3CommandMembers.Write(command.EntityIds, ref writer);

        internal static C3DeleteEntitiesCommand Unmarshal(ref C3WireReader reader)
        {
            WorldEntityId[] entityIds = C3CommandMembers.ReadUnique(ref reader, MaximumEntityCount,
                "The delete entity count is invalid.", "A delete entity ID is invalid.");
            reader.EnsureComplete();
            return new C3DeleteEntitiesCommand(entityIds);
        }
    }
}
