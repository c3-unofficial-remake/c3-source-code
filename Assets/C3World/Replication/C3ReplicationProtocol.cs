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
    internal static class C3ReplicationProtocol
    {
        public const int MaximumRecordsPerBatch = 256;
        public const int MaximumMovementKeysPerBatch = 2048;
        public const int MaximumSnapshotEntities = 1_000_000;
        // Bytes a state, movement or snapshot batch holds after its first
        // item, half a network message (C3NetworkBatch). The largest item is
        // a movement key or spawn whose path has MaximumPathLength points of
        // two varints, at most 5 bytes each: about 41 KiB, so a batch closed
        // before it passes this always fits one message.
        public const int MaximumBatchBytes = 128 * 1024;

        // The end of the batch that starts at first: at most perBatch items,
        // and after the first, at most MaximumBatchBytes of them.
        public static int BatchEnd(ReadOnlySpan<int> sizes, int first, int perBatch,
            int maximumBytes = MaximumBatchBytes)
        {
            int end = first;
            int bytes = 0;
            while (end < sizes.Length && end - first < perBatch &&
                   (end == first || bytes + sizes[end] <= maximumBytes))
            {
                bytes += sizes[end++];
            }

            return end;
        }
    }

    // Client world singleton tag: the server shows this client the whole
    // map (a spectator, or a group with a balloon), so it draws no fog.
    // Created and destroyed by the replication receiver on FogRevealed.
    public struct C3ClientFogRevealed : IComponentData
    {
    }

    // Client world singleton tag: the match is decided, so even a watched
    // country's fog is lifted. Written by C3MatchPlayersClient on results.
    public struct C3ClientMatchDecided : IComponentData
    {
    }

    // The headers of the replication packets, generated codecs
    // (C3WireTypes); the records or movement keys a header counts follow it.
    internal partial struct C3SnapshotBeginHeader
    {
        public ulong SnapshotId;
        public ulong Tick;
        public uint TicksPerSecond;
        public uint Entities;
        public uint Batches;
    }

    internal partial struct C3SnapshotBatchHeader
    {
        public ulong SnapshotId;
        public uint BatchIndex;
        public uint Records;
    }

    internal partial struct C3SnapshotEndHeader
    {
        public ulong SnapshotId;
    }

    // A replication or movement frame's: each of a tick's frames is one of
    // BatchCount batches.
    internal partial struct C3FrameHeader
    {
        public ulong Tick;
        public uint TicksPerSecond;
        public uint BatchIndex;
        public uint BatchCount;
        public uint Records;
    }

    internal enum C3ReplicaStateRecordKind : byte
    {
        Spawn = 1,
        // The entity ceased to exist.
        Despawn = 2,
        UnitActivity = 3,
        NavigationObstacle = 4,
        CombatState = 5,
        ProjectileSpawn = 6,
        ProjectileState = 7,
        CombatStateRemoved = 8,
        ConstructionState = 9,
        SurfaceResourceState = 10,
        FieldGrowthState = 11,
        UnitCargo = 12,
        Ownership = 13,
        // The entity left the connection's interest; it still exists.
        LeaveInterest = 14
    }

    internal readonly struct C3ReplicaStateRecord
    {
        private C3ReplicaStateRecord(
            C3ReplicaStateRecordKind kind,
            ulong entityId,
            C3ReplicatedEntityBaseline baseline = default,
            C3ReplicatedUnitActivityStep activity = default,
            bool hasActivity = false,
            C3ReplicatedCombatState combat = default,
            bool hasCombat = false,
            C3ReplicatedProjectileState projectile = default,
            C3ReplicatedNavigationObstacleState navigationObstacle = default,
            C3ReplicatedConstructionState construction = default,
            bool hasConstruction = false,
            C3ReplicatedSurfaceResourceState surfaceResource = default,
            C3ReplicatedFieldGrowthState fieldGrowth = default,
            C3ReplicatedUnitCargoStep cargo = default,
            bool hasCargo = false,
            C3ReplicatedOwnershipState ownership = default,
            C3ReplicatedUnitMovement? movement = null,
            C3CombatFields combatFields = C3CombatFields.All)
        {
            Kind = kind;
            EntityId = entityId;
            Baseline = baseline;
            Activity = activity;
            NavigationObstacle = navigationObstacle;
            HasActivity = hasActivity;
            Combat = combat;
            HasCombat = hasCombat;
            Projectile = projectile;
            Construction = construction;
            HasConstruction = hasConstruction;
            SurfaceResource = surfaceResource;
            FieldGrowth = fieldGrowth;
            Cargo = cargo;
            HasCargoTrack = hasCargo;
            Ownership = ownership;
            Movement = movement;
            CombatFields = combatFields;
        }

        public C3ReplicaStateRecordKind Kind { get; }
        public ulong EntityId { get; }
        public C3ReplicatedEntityBaseline Baseline { get; }
        public C3ReplicatedUnitActivityStep Activity { get; }
        public C3ReplicatedNavigationObstacleState NavigationObstacle { get; }
        public bool HasActivity { get; }
        public C3ReplicatedCombatState Combat { get; }
        // The groups of Combat a CombatState record carries; the others
        // come from the receiver's previous state.
        public C3CombatFields CombatFields { get; }
        public bool HasCombat { get; }
        public C3ReplicatedProjectileState Projectile { get; }
        public C3ReplicatedConstructionState Construction { get; }
        public bool HasConstruction { get; }
        public C3ReplicatedSurfaceResourceState SurfaceResource { get; }
        public C3ReplicatedFieldGrowthState FieldGrowth { get; }
        public C3ReplicatedUnitCargoStep Cargo { get; }
        public bool HasCargoTrack { get; }
        public C3ReplicatedOwnershipState Ownership { get; }
        // A walking unit's spawn: its locomotion and exact movement key.
        public C3ReplicatedUnitMovement? Movement { get; }

        // The ferry a unit is on its way to board, zero for none.
        public ulong BoardingEntityId =>
            Kind == C3ReplicaStateRecordKind.UnitActivity || HasActivity ? Activity.BoardingEntityId : 0;

        // Whether the activity carries a patrol route.
        public bool HasPatrol =>
            (Kind == C3ReplicaStateRecordKind.UnitActivity || HasActivity) && Activity.Patrolling != 0;

        // The same record with its combat state, combat groups and activity
        // redacted for a connection (C3ServerReplicationSystem.Redact).
        public C3ReplicaStateRecord WithTracks(C3ReplicatedCombatState combat, C3CombatFields fields,
            C3ReplicatedUnitActivityStep activity) =>
            new(Kind, EntityId, Baseline, activity, HasActivity, combat, HasCombat, Projectile, NavigationObstacle,
                Construction, HasConstruction, SurfaceResource, FieldGrowth, Cargo, HasCargoTrack, Ownership,
                Movement, fields);

        // The same record without its production, for a connection that is
        // neither the owner's team nor a spectator: the original shows a queue to
        // its owner only. The ship a port is building stays: it stands on the
        // water for everyone who sees the port.
        public C3ReplicaStateRecord WithoutProduction()
        {
            C3ReplicatedConstructionState construction = Construction;
            construction.ProductionMode = C3ReplicatedProductionMode.None;
            construction.MineOccupantTypes = null;
            construction.ProductionQueue = null;
            construction.ProductionProgressRatio = 0f;
            construction.ProductionRate = 0f;
            construction.HasRallyPoint = 0;
            construction.RallyPoint = default;
            return new C3ReplicaStateRecord(Kind, EntityId, Baseline, Activity, HasActivity, Combat,
                HasCombat, Projectile, NavigationObstacle, construction, HasConstruction, SurfaceResource,
                FieldGrowth, Cargo, HasCargoTrack, Ownership, Movement, CombatFields);
        }

        public C3ReplicaStateRecord WithoutRallyPoint()
        {
            C3ReplicatedConstructionState construction = Construction;
            construction.HasRallyPoint = 0;
            construction.RallyPoint = default;
            return new C3ReplicaStateRecord(Kind, EntityId, Baseline, Activity, HasActivity, Combat,
                HasCombat, Projectile, NavigationObstacle, construction, HasConstruction, SurfaceResource,
                FieldGrowth, Cargo, HasCargoTrack, Ownership, Movement, CombatFields);
        }

        // The baseline holds the entity's pose; a walker's movement key
        // moves it from there. Its Fields name the parts that follow it.
        public static C3ReplicaStateRecord Spawn(
            C3ReplicatedEntityBaseline baseline,
            C3ReplicatedUnitActivityStep activity,
            bool hasActivity,
            C3ReplicatedCombatState combat,
            bool hasCombat,
            C3ReplicatedConstructionState construction,
            bool hasConstruction,
            C3ReplicatedUnitCargoStep cargo = default,
            bool hasCargo = false,
            C3ReplicatedUnitMovement? movement = null) => new(
                C3ReplicaStateRecordKind.Spawn,
                baseline.EntityId,
                WithParts(baseline, hasActivity, hasCombat, hasConstruction, hasCargo, movement != null),
                activity,
                hasActivity,
                combat,
                hasCombat,
                construction: construction,
                hasConstruction: hasConstruction,
                cargo: cargo,
                hasCargo: hasCargo,
                movement: movement);

        private const C3EntityBaselineFields Parts = C3EntityBaselineFields.Activity | C3EntityBaselineFields.Combat |
            C3EntityBaselineFields.Construction | C3EntityBaselineFields.Cargo | C3EntityBaselineFields.Movement;

        private static C3ReplicatedEntityBaseline WithParts(C3ReplicatedEntityBaseline baseline, bool activity,
            bool combat, bool construction, bool cargo, bool movement)
        {
            baseline.Fields = baseline.Fields & ~Parts |
                (activity ? C3EntityBaselineFields.Activity : 0) |
                (combat ? C3EntityBaselineFields.Combat : 0) |
                (construction ? C3EntityBaselineFields.Construction : 0) |
                (cargo ? C3EntityBaselineFields.Cargo : 0) |
                (movement ? C3EntityBaselineFields.Movement : 0);
            return baseline;
        }

        public static C3ReplicaStateRecord Despawn(ulong entityId) =>
            new(C3ReplicaStateRecordKind.Despawn, RequireEntityId(entityId));

        public static C3ReplicaStateRecord LeaveInterest(ulong entityId) =>
            new(C3ReplicaStateRecordKind.LeaveInterest, RequireEntityId(entityId));

        public static C3ReplicaStateRecord UnitActivityTrack(
            ulong entityId,
            C3ReplicatedUnitActivityStep activity) =>
            new(C3ReplicaStateRecordKind.UnitActivity, RequireEntityId(entityId), activity: activity);

        public static C3ReplicaStateRecord UnitCargoTrack(
            ulong entityId,
            C3ReplicatedUnitCargoStep cargo) =>
            new(C3ReplicaStateRecordKind.UnitCargo, RequireEntityId(entityId), cargo: cargo, hasCargo: true);

        public static C3ReplicaStateRecord CombatStateTrack(
            ulong entityId,
            C3ReplicatedCombatState combat,
            C3CombatFields fields = C3CombatFields.All) =>
            new(C3ReplicaStateRecordKind.CombatState, RequireEntityId(entityId), combat: combat,
                combatFields: fields);

        public static C3ReplicaStateRecord CombatStateRemoved(ulong entityId) =>
            new(C3ReplicaStateRecordKind.CombatStateRemoved, RequireEntityId(entityId));

        public static C3ReplicaStateRecord ProjectileSpawn(
            ulong entityId,
            C3ReplicatedProjectileState projectile) =>
            new(C3ReplicaStateRecordKind.ProjectileSpawn, RequireEntityId(entityId), projectile: projectile);

        public static C3ReplicaStateRecord ProjectileStateTrack(
            ulong entityId,
            C3ReplicatedProjectileState projectile) =>
            new(C3ReplicaStateRecordKind.ProjectileState, RequireEntityId(entityId), projectile: projectile);

        public static C3ReplicaStateRecord NavigationObstacleState(
            ulong entityId,
            C3ReplicatedNavigationObstacleState navigationObstacle) =>
            new(C3ReplicaStateRecordKind.NavigationObstacle, RequireEntityId(entityId),
                navigationObstacle: navigationObstacle);

        public static C3ReplicaStateRecord ConstructionState(
            ulong entityId,
            C3ReplicatedConstructionState construction) =>
            new(C3ReplicaStateRecordKind.ConstructionState, RequireEntityId(entityId),
                construction: construction, hasConstruction: true);

        public static C3ReplicaStateRecord SurfaceResourceState(
            ulong entityId,
            C3ReplicatedSurfaceResourceState surfaceResource) =>
            new(C3ReplicaStateRecordKind.SurfaceResourceState, RequireEntityId(entityId),
                surfaceResource: surfaceResource);

        public static C3ReplicaStateRecord FieldGrowthState(
            ulong entityId,
            C3ReplicatedFieldGrowthState fieldGrowth) =>
            new(C3ReplicaStateRecordKind.FieldGrowthState, RequireEntityId(entityId), fieldGrowth: fieldGrowth);

        public static C3ReplicaStateRecord OwnershipState(
            ulong entityId,
            C3ReplicatedOwnershipState ownership) =>
            new(C3ReplicaStateRecordKind.Ownership, RequireEntityId(entityId), ownership: ownership);

        public void Marshal(ref C3WireWriter writer)
        {
            if (Kind == C3ReplicaStateRecordKind.UnitActivity)
            {
                MarshalUnitActivity(ref writer, EntityId, Activity);
                return;
            }

            if (Kind == C3ReplicaStateRecordKind.CombatState)
            {
                MarshalCombatState(ref writer, EntityId, Combat, CombatFields);
                return;
            }

            writer.WriteByte((byte)Kind);
            switch (Kind)
            {
                case C3ReplicaStateRecordKind.Spawn:
                    // The baseline's Fields name the parts after it (Spawn).
                    Baseline.Marshal(ref writer);
                    if (HasActivity) Activity.Marshal(ref writer);
                    if (HasCombat) Combat.Marshal(ref writer, C3CombatFields.All);
                    if (HasConstruction) Construction.Marshal(ref writer);
                    if (HasCargoTrack) Cargo.Marshal(ref writer);
                    Movement?.Marshal(ref writer);
                    break;
                case C3ReplicaStateRecordKind.Despawn:
                case C3ReplicaStateRecordKind.LeaveInterest:
                case C3ReplicaStateRecordKind.CombatStateRemoved:
                    writer.WriteVarUInt64(EntityId);
                    break;
                case C3ReplicaStateRecordKind.UnitCargo:
                    writer.WriteVarUInt64(EntityId);
                    Cargo.Marshal(ref writer);
                    break;
                case C3ReplicaStateRecordKind.NavigationObstacle:
                    writer.WriteVarUInt64(EntityId);
                    NavigationObstacle.Marshal(ref writer);
                    break;
                case C3ReplicaStateRecordKind.ProjectileSpawn:
                case C3ReplicaStateRecordKind.ProjectileState:
                    writer.WriteVarUInt64(EntityId);
                    Projectile.Marshal(ref writer);
                    break;
                case C3ReplicaStateRecordKind.ConstructionState:
                    writer.WriteVarUInt64(EntityId);
                    Construction.Marshal(ref writer);
                    break;
                case C3ReplicaStateRecordKind.SurfaceResourceState:
                    writer.WriteVarUInt64(EntityId);
                    SurfaceResource.Marshal(ref writer);
                    break;
                case C3ReplicaStateRecordKind.FieldGrowthState:
                    writer.WriteVarUInt64(EntityId);
                    FieldGrowth.Marshal(ref writer);
                    break;
                case C3ReplicaStateRecordKind.Ownership:
                    writer.WriteVarUInt64(EntityId);
                    Ownership.Marshal(ref writer);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(Kind));
            }
        }

        // A UnitActivity record, written without one.
        internal static void MarshalUnitActivity(ref C3WireWriter writer, ulong entityId,
            C3ReplicatedUnitActivityStep activity)
        {
            writer.WriteByte((byte)C3ReplicaStateRecordKind.UnitActivity);
            writer.WriteVarUInt64(entityId);
            activity.Marshal(ref writer);
        }

        // A CombatState record, written without one.
        internal static void MarshalCombatState(ref C3WireWriter writer, ulong entityId,
            C3ReplicatedCombatState combat, C3CombatFields fields)
        {
            writer.WriteByte((byte)C3ReplicaStateRecordKind.CombatState);
            writer.WriteVarUInt64(entityId);
            combat.Marshal(ref writer, fields);
        }

        public static C3ReplicaStateRecord Unmarshal(ref C3WireReader reader)
        {
            C3ReplicaStateRecordKind kind =
                (C3ReplicaStateRecordKind)reader.ReadByte();
            return kind switch
            {
                C3ReplicaStateRecordKind.Spawn => UnmarshalSpawn(ref reader),
                C3ReplicaStateRecordKind.Despawn => Despawn(
                    ReadEntityId(ref reader)),
                C3ReplicaStateRecordKind.LeaveInterest => LeaveInterest(
                    ReadEntityId(ref reader)),
                C3ReplicaStateRecordKind.CombatStateRemoved =>
                    CombatStateRemoved(ReadEntityId(ref reader)),
                C3ReplicaStateRecordKind.UnitActivity => UnitActivityTrack(
                    ReadEntityId(ref reader),
                    C3ReplicatedUnitActivityStep.Unmarshal(ref reader)),
                C3ReplicaStateRecordKind.UnitCargo => UnitCargoTrack(
                    ReadEntityId(ref reader),
                    C3ReplicatedUnitCargoStep.Unmarshal(ref reader)),
                C3ReplicaStateRecordKind.NavigationObstacle =>
                    NavigationObstacleState(
                        ReadEntityId(ref reader),
                        C3ReplicatedNavigationObstacleState.Unmarshal(
                            ref reader)),
                C3ReplicaStateRecordKind.CombatState => UnmarshalCombatState(ref reader),
                C3ReplicaStateRecordKind.ProjectileSpawn => ProjectileSpawn(
                    ReadEntityId(ref reader),
                    C3ReplicatedProjectileState.Unmarshal(ref reader)),
                C3ReplicaStateRecordKind.ProjectileState => ProjectileStateTrack(
                    ReadEntityId(ref reader),
                    C3ReplicatedProjectileState.Unmarshal(ref reader)),
                C3ReplicaStateRecordKind.ConstructionState => ConstructionState(
                    ReadEntityId(ref reader),
                    C3ReplicatedConstructionState.Unmarshal(ref reader)),
                C3ReplicaStateRecordKind.SurfaceResourceState =>
                    SurfaceResourceState(
                        ReadEntityId(ref reader),
                        C3ReplicatedSurfaceResourceState.Unmarshal(ref reader)),
                C3ReplicaStateRecordKind.FieldGrowthState => FieldGrowthState(
                    ReadEntityId(ref reader),
                    C3ReplicatedFieldGrowthState.Unmarshal(ref reader)),
                C3ReplicaStateRecordKind.Ownership => OwnershipState(
                    ReadEntityId(ref reader),
                    C3ReplicatedOwnershipState.Unmarshal(ref reader)),
                _ => throw new C3WireFormatException(
                    "The replica state record kind is unknown.")
            };
        }

        private static C3ReplicaStateRecord UnmarshalCombatState(ref C3WireReader reader)
        {
            ulong entityId = ReadEntityId(ref reader);
            C3ReplicatedCombatState combat = C3ReplicatedCombatState.Unmarshal(ref reader, out C3CombatFields fields);
            return CombatStateTrack(entityId, combat, fields);
        }

        private static C3ReplicaStateRecord UnmarshalSpawn(
            ref C3WireReader reader)
        {
            C3ReplicatedEntityBaseline baseline =
                C3ReplicatedEntityBaseline.Unmarshal(ref reader);
            bool hasActivity = (baseline.Fields & C3EntityBaselineFields.Activity) != 0;
            C3ReplicatedUnitActivityStep activity = hasActivity
                ? C3ReplicatedUnitActivityStep.Unmarshal(ref reader)
                : default;
            bool hasCombat = (baseline.Fields & C3EntityBaselineFields.Combat) != 0;
            C3ReplicatedCombatState combat = default;
            if (hasCombat)
            {
                combat = C3ReplicatedCombatState.Unmarshal(ref reader, out C3CombatFields fields);
                if (fields != C3CombatFields.All)
                {
                    throw new C3WireFormatException("A spawn's combat state must be whole.");
                }
            }
            bool hasConstruction = (baseline.Fields & C3EntityBaselineFields.Construction) != 0;
            C3ReplicatedConstructionState construction = hasConstruction
                ? C3ReplicatedConstructionState.Unmarshal(ref reader)
                : default;
            bool hasCargo = (baseline.Fields & C3EntityBaselineFields.Cargo) != 0;
            C3ReplicatedUnitCargoStep cargo = hasCargo
                ? C3ReplicatedUnitCargoStep.Unmarshal(ref reader)
                : default;
            C3ReplicatedUnitMovement? movement = (baseline.Fields & C3EntityBaselineFields.Movement) != 0
                ? C3ReplicatedUnitMovement.Unmarshal(ref reader)
                : null;
            return Spawn(
                baseline,
                activity,
                hasActivity,
                combat,
                hasCombat,
                construction,
                hasConstruction,
                cargo,
                hasCargo,
                movement);
        }

        private static ulong ReadEntityId(ref C3WireReader reader) =>
            RequireEntityId(reader.ReadVarUInt64());

        private static ulong RequireEntityId(ulong entityId)
        {
            if (entityId == 0)
            {
                throw new C3WireFormatException(
                    "The replica state record entity ID is invalid.");
            }

            return entityId;
        }
    }

    // The ground a client shows, as an axis-aligned rectangle in 1/16 m.
    // What a connection is sent never depends on it.
    public readonly struct C3CameraView
    {
        private const float Scale = 16f;
        public const float MaximumHalfExtent = 64f;

        public C3CameraView(float2 center, float2 halfExtents)
        {
            Center = center;
            HalfExtents = math.clamp(halfExtents, 0f, MaximumHalfExtent);
        }

        public float2 Center { get; }
        public float2 HalfExtents { get; }

        // Distance from the rectangle; 0 inside.
        public float Distance(float2 position) =>
            math.length(math.max(math.abs(position - Center) - HalfExtents, 0f));

        public void Marshal(ref C3WireWriter writer)
        {
            writer.WriteVarInt32((int)math.round(Center.x * Scale));
            writer.WriteVarInt32((int)math.round(Center.y * Scale));
            writer.WriteVarUInt32((uint)math.round(HalfExtents.x * Scale));
            writer.WriteVarUInt32((uint)math.round(HalfExtents.y * Scale));
        }

        public static C3CameraView Unmarshal(ref C3WireReader reader)
        {
            float2 center = new(reader.ReadVarInt32() / Scale, reader.ReadVarInt32() / Scale);
            uint x = reader.ReadVarUInt32();
            uint y = reader.ReadVarUInt32();
            if (x > MaximumHalfExtent * Scale * 4 || y > MaximumHalfExtent * Scale * 4)
            {
                throw new C3WireFormatException("The camera view is invalid.");
            }

            return new C3CameraView(center, new float2(x, y) / Scale);
        }
    }

    // A walking unit's locomotion as its spawn carries it; generated codec
    // (C3WireTypes).
    internal partial struct C3ReplicatedLocomotion
    {
        public float MoveSpeed;
        public float TurnSpeedRadians;
        public float ArrivalDistance;
        public float DirectionSnapCosineThreshold;
        public byte TurnInPlace;

        partial void Unmarshalled()
        {
            if (!math.isfinite(MoveSpeed) || MoveSpeed <= 0f ||
                !math.isfinite(TurnSpeedRadians) || TurnSpeedRadians <= 0f ||
                !math.isfinite(ArrivalDistance) ||
                !math.isfinite(DirectionSnapCosineThreshold) ||
                TurnInPlace > 1)
            {
                throw new C3WireFormatException("The replicated locomotion is invalid.");
            }
        }
    }

    // A walking unit's spawn: its locomotion and an exact movement key with
    // the path it carries.
    internal sealed class C3ReplicatedUnitMovement
    {
        public C3ReplicatedUnitMovement(C3UnitLocomotion locomotion, C3MovementKey key, float2[] path)
        {
            Locomotion = locomotion;
            Key = key;
            Path = path;
        }

        public C3UnitLocomotion Locomotion { get; }
        public C3MovementKey Key { get; }
        public float2[] Path { get; }

        public void Marshal(ref C3WireWriter writer)
        {
            new C3ReplicatedLocomotion
            {
                MoveSpeed = Locomotion.MoveSpeed,
                TurnSpeedRadians = Locomotion.TurnSpeedRadians,
                ArrivalDistance = Locomotion.ArrivalDistance,
                DirectionSnapCosineThreshold = Locomotion.DirectionSnapCosineThreshold,
                TurnInPlace = Locomotion.TurnInPlace
            }.Marshal(ref writer);
            Key.Marshal(ref writer, Path);
        }

        public static C3ReplicatedUnitMovement Unmarshal(ref C3WireReader reader)
        {
            C3ReplicatedLocomotion read = C3ReplicatedLocomotion.Unmarshal(ref reader);
            C3UnitLocomotion locomotion = new()
            {
                MoveSpeed = read.MoveSpeed,
                TurnSpeedRadians = read.TurnSpeedRadians,
                ArrivalDistance = read.ArrivalDistance,
                DirectionSnapCosineThreshold = read.DirectionSnapCosineThreshold,
                TurnInPlace = read.TurnInPlace
            };
            List<float2> path = new();
            C3MovementKey key = C3MovementKey.Unmarshal(ref reader, 0, path);
            if ((key.Flags & (C3MovementKeyFlags.Exact | C3MovementKeyFlags.NewPath)) !=
                (C3MovementKeyFlags.Exact | C3MovementKeyFlags.NewPath))
            {
                throw new C3WireFormatException("A spawn's movement key must be exact and carry its path.");
            }

            return new C3ReplicatedUnitMovement(locomotion, key, path.ToArray());
        }
    }

    internal enum C3ClientReplicationPhase : byte
    {
        AwaitingEntitySnapshot,
        ReceivingEntitySnapshot,
        MaterializingEntitySnapshot,
        Active
    }

    internal struct C3ClientReplicationState : IComponentData
    {
        public C3ClientReplicationPhase Phase;
        public ulong SnapshotId;
        public ulong SnapshotTick;
        public ushort SnapshotTicksPerSecond;
        public uint ExpectedSnapshotEntities;
        public uint ReceivedSnapshotEntities;
        public uint ExpectedSnapshotBatches;
        public uint NextSnapshotBatch;
        public ulong ActiveFrameTick;
        public uint ActiveFrameBatchCount;
        public uint NextFrameBatch;
        public ulong LastCompletedFrameTick;
    }
}
