// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Catalogs;
using C3World;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Gameplay
{
    public enum C3FieldVisualStage : byte
    {
        Resting = 0,
        Sprouting = 1,
        Growing = 2,
        Ripening = 3,
        Ripe = 4,
        Mature = 5,
        Harvested = 6,
        NearlyDepleted = 7
    }

    public struct C3FieldGrowth : IComponentData
    {
        public C3FieldVisualStage VisualStage;
        public ulong NextStageTick;
        public ulong LastReplenishmentTick;
        public byte RegrowthsUsed;
    }

    public static class C3FieldGrowthTiming
    {
        // A growth stage's seconds (the rules' sowing) in ticks, rounded up.
        public static ulong StageDurationTicks(float stageSeconds, uint ticksPerSecond) =>
            checked((ulong)math.ceil((double)stageSeconds * ticksPerSecond));
    }

    public struct C3SurfaceResource : IComponentData
    {
        public C3ResourceKind Kind;
        public int HitPoints;
        public byte Available;
        public byte StumpVariant;

        public readonly bool IsAvailable => Available != 0 &&
            (Kind is C3ResourceKind.Wood or C3ResourceKind.Stone ||
             HitPoints >= 0);
    }

    public struct C3SurfaceResourceReplication : IComponentData,
        IEnableableComponent
    {
    }

    public static class C3SurfaceGathering
    {
        public const float InitialSearchRadius = 6f;
        public const float FallbackSearchRadius = 13.5f;
        public const float NearbySearchRadius = 1.5f;
        public const float MaximumExpandedSearchRadius = 12f;
        public const float UnloadDistanceSquared = 0.5f;
        // Seconds a worker has stood idle.
        public const float SearchWaitStandTime = .1f;
        public const float ExpandedSearchStandTime = 9;
        public const float AbandonSearchStandTime = 59;
        public const float NearbySearchWaitProbability = 0.65f;
        // Beyond the original: a worker that keeps ending its approach
        // outside the work radius gives the resource up.
        public const int MaximumFailedApproaches = 3;
        // Beyond the original: seconds before a player hears again that
        // their gatherers have nowhere to carry a resource.
        public const int NowhereToCarryNoticeSeconds = 8;

        // What a resource starts with, rolled from its id by its bands
        // (C3RuleCatalog.InitialAmounts); none without bands.
        public static int InitialHitPoints(System.Collections.Generic.IReadOnlyList<C3AmountBand> bands, ulong entityId)
        {
            if (bands.Count == 0) return 0;
            uint seed = math.hash(new uint2(
                (uint)entityId,
                (uint)(entityId >> 32)));
            Random random = new(seed == 0 ? 1u : seed);
            float roll = random.NextFloat();
            float spread = random.NextFloat();
            foreach (C3AmountBand band in bands)
            {
                if (band.Above is float above && !(roll > above)) continue;
                return (int)math.floor(band.Base * (1f + spread * band.Spread) +
                    roll * (band.PerRoll + spread * band.PerRollSpread));
            }

            return 0;
        }
    }

    public struct C3SurfaceGatherer : IComponentData
    {
        public int DecisionIntervalMilliseconds;
    }

    [C3ScriptComponent]
    public struct C3SurfaceWorkerCargo : IComponentData,
        IEnableableComponent
    {
        public C3ResourceKind Kind;
        public int Hits;

        // The component remains installed on surface gatherers so commands
        // can target the capability without an archetype change. Enablement
        // is the factual presence of a non-empty load.
        public readonly bool IsEmpty => Hits <= 0;
    }

    public enum C3SurfaceGatherPhase : byte
    {
        Seeking,
        ApproachingResource,
        WaitingForResource,
        Working,
        Returning
    }

    [C3ScriptComponent(Writable = true)]
    public struct C3SurfaceGatherRuntime : IComponentData
    {
        public double NextDecisionTick;
        public uint LastNavigationCompletionRevision;
        public byte DecisionPending;
        public C3SurfaceGatherPhase Phase;
        public ulong CurrentResourceEntityId;
        public ulong DeliveryEntityId;
        // The resource whose attacker list holds this worker: it joins when
        // it starts extracting and leaves only when its target changes, so an
        // interrupted worker keeps its place.
        public ulong ExtractorResourceEntityId;
        // Approaches to the current resource that ended out of its range,
        // and the resource given up after too many of them.
        public byte FailedApproaches;
        public ulong AvoidedResourceEntityId;
        public uint OrderRevision;
        public uint RandomState;
        public float StandTime;
        public ulong LastDecisionTick;
        public byte PostDeliveryMiss;
    }

    internal struct C3MineRuntime : IComponentData
    {
        public C3ResourceDepositKind ResourceKind;
        public int BaseCapacity;

        // Mine upgrades can apply the original's cumulative delta here without
        // changing admission or eviction.
        public int AdditionalCapacity;
        public int Produce;
        public float ExitMaximumDelaySeconds;
        public ulong NextExitTick;
        public byte DestructionHandled;

        public readonly int Capacity => math.max(
            0,
            BaseCapacity + AdditionalCapacity);
    }

    [InternalBufferCapacity(2)]
    internal struct C3MineExitPoint : IBufferElementData
    {
        public float3 WorldOffset;
    }

    [InternalBufferCapacity(C3MineDefinition.OccupantBufferCapacity)]
    [C3ScriptComponent]
    internal struct C3MineOccupant : IBufferElementData
    {
        public ulong WorkerEntityId;
        public C3NationUnitIndex Definition;
    }

    [InternalBufferCapacity(C3MineDefinition.OccupantBufferCapacity)]
    internal struct C3MineReservedWorker : IBufferElementData
    {
        public ulong WorkerEntityId;
    }

    [InternalBufferCapacity(C3MineDefinition.OccupantBufferCapacity)]
    public struct C3MineExitRequest : IBufferElementData
    {
        public ulong WorkerEntityId;
    }

    [InternalBufferCapacity(C3MineDefinition.OccupantBufferCapacity)]
    internal struct C3MineAdmissionRequest : IBufferElementData
    {
        public ulong WorkerEntityId;
        public uint PlayerSlot;
    }

    internal struct C3MineReservation : IComponentData
    {
        public ulong MineEntityId;
    }

    internal enum C3MineCorridorPhase : byte
    {
        Entering = 1,
        Leaving = 2
    }

    // Resource metadata survives host destruction until the shared exit finishes.
    internal struct C3MineExit : IComponentData
    {
        public C3ResourceDepositKind ResourceKind;
    }

    [C3ScriptComponent]
    internal struct C3MineCorridor : IComponentData
    {
        public ulong MineEntityId;
        public C3MineCorridorPhase Phase;
        public uint GoalRevision;
    }

    internal struct C3MineIncomeAccumulator : IComponentData
    {
        public long GoldIncome;
        public ulong LastTick;
        public int GoldRemainder;
        public int IronRemainder;
        public int CoalRemainder;
    }

    // A unit inside a mine or aboard a transport: hidden, out of collision,
    // targeting and the spatial index, and seen only by its own team.
    [C3ScriptComponent(Client = true)]
    public struct C3Interior : IComponentData
    {
        public ulong HostEntityId;
    }

    [C3ScriptComponent(Client = true)]
    public struct C3MineAvailability : IComponentData
    {
        public byte OccupantCount;
        public byte ReservedCount;
        public byte Capacity;

        public readonly bool HasSpace => OccupantCount < Capacity;
    }

    [InternalBufferCapacity(C3MineDefinition.OccupantBufferCapacity)]
    public struct C3MineOccupantType : IBufferElementData
    {
        public C3NationUnitIndex Definition;
        public byte Count;
    }

}
