// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Profiling;

namespace C3Gameplay
{
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(SimulationSystemGroup))]
    [UpdateAfter(typeof(C3UnitSimulationGroup))]
    [UpdateBefore(typeof(C3CombatDamageResolutionSystem))]
    public partial class C3SquadSystem : SystemBase, IC3SnapshotSection
    {
        private static readonly ProfilerMarker CollectMarker = new("C3.Squad.Collect");
        private static readonly ProfilerMarker RequestsMarker = new("C3.Squad.Requests");
        private static readonly ProfilerMarker ResolveMarker = new("C3.Squad.Resolve");
        private EntityQuery members;
        private NativeHashMap<ulong, SquadStatus> squads;
        private NativeHashMap<ulong, WorldSquadBonuses> bonuses;
        private NativeHashMap<ulong, ulong> holdProgress;
        private NativeHashMap<ulong, int> pendingTroops;
        // Every live member, leaders too, by squad; rebuilt each update.
        private NativeHashMap<ulong, int> memberCounts;
        // TSquad.fAgressive: set and cleared by combat decisions through
        // aggressionRequests.
        private NativeHashSet<ulong> aggressive;
        private NativeList<SquadAggression> aggressionRequests;
        private NativeParallelMultiHashMap<ulong, Entity> attackingMembers;
        private NativeList<ulong> expired;
        private NativeHashMap<int, int> formationUnitCounts;
        private NativeList<SquadMember> memberSlots;
        private NativeList<SquadMember> work;
        private NativeList<IndexedMember> indexed;
        private NativeList<Entity> squadMembers;
        private NativeList<int> squadMemberOrder;
        private NativeList<ulong> squadOrder;
        private NativeList<uint> squadOwners;
        private NativeHashMap<ulong, int2> squadMemberRanges;
        // Until the first update, and after a restore or an edit that brings
        // members back, the members index is built from the components.
        private bool membersIndexStale = true;
        private readonly Dictionary<uint, int> nextRosterIndex = new();
        private readonly Dictionary<ulong, int> rosterIndices = new();

        internal struct SquadStatus
        {
            public int Troops;
            public bool CanHold;
            public bool MaintainHold;
            // A member walks (TSquad.fMoveCount > 0).
            public bool Moving;
            public bool Aggressive;
            // A member has a combat target now.
            public bool Engaged;
            // A member may search for enemies.
            public bool CanAcquire;
        }

        [C3SnapshotRow("squad-aggression")]
        internal struct SquadAggression
        {
            public ulong SquadId;
            public bool Aggressive;
        }

        // Rebuilt every update; combat decisions read them between updates.
        internal NativeHashMap<ulong, SquadStatus> Squads => squads;
        internal NativeHashMap<ulong, int> MemberCounts => memberCounts;
        // Squad id to the members whose current order is an attack.
        internal NativeParallelMultiHashMap<ulong, Entity> AttackingMembers => attackingMembers;
        internal NativeList<SquadAggression> AggressionRequests => aggressionRequests;

        // Every squad's members as the last update left them. Only this
        // system changes membership, so since then a member may have died,
        // boarded or gone, but none has joined: readers filter.
        internal SquadMembersIndex Members
        {
            get
            {
                if (membersIndexStale) IndexMembersFromComponents();
                return new SquadMembersIndex(squadMembers.AsArray(), squadMemberOrder.AsArray(), squadOrder.AsArray(),
                    squadOwners.AsArray(), squadMemberRanges);
            }
        }

        internal void InvalidateMembersIndex() => membersIndexStale = true;

        internal readonly struct SquadMembersIndex
        {
            private readonly NativeArray<Entity> members;
            private readonly NativeArray<int> order;
            private readonly NativeHashMap<ulong, int2> ranges;

            public SquadMembersIndex(NativeArray<Entity> members, NativeArray<int> order, NativeArray<ulong> squads,
                NativeArray<uint> owners, NativeHashMap<ulong, int2> ranges)
            {
                this.members = members;
                this.order = order;
                this.ranges = ranges;
                Squads = squads;
                Owners = owners;
            }

            // The squads in the order their first member comes in the query.
            public NativeArray<ulong> Squads { get; }

            // Each squad's slot, by its place in Squads.
            public NativeArray<uint> Owners { get; }

            // A squad's members in query order, or none.
            public NativeArray<Entity> Of(ulong squad) =>
                ranges.TryGetValue(squad, out int2 range) ? members.GetSubArray(range.x, range.y) : default;

            // Each of a squad's members' position in the query order.
            public NativeArray<int> OrderOf(ulong squad) =>
                ranges.TryGetValue(squad, out int2 range) ? order.GetSubArray(range.x, range.y) : default;
        }

        // Pending troops, the expired list and the member work are rebuilt
        // each update before they are read; the members index on its first
        // read after a restore.
        public string SnapshotSection => "squads";

        public void WriteSnapshot(C3SnapshotWriter writer)
        {
            List<SavedSquad> statuses = new();
            foreach (var pair in squads) statuses.Add(new SavedSquad { Squad = pair.Key, Status = pair.Value });
            writer.SortedRows("squads", statuses.ToArray());
            List<SavedBonuses> granted = new();
            foreach (var pair in bonuses) granted.Add(new SavedBonuses { Squad = pair.Key, Bonuses = pair.Value });
            writer.SortedRows("bonuses", granted.ToArray());
            List<SavedNumber> held = new();
            foreach (var pair in holdProgress) held.Add(new SavedNumber { Squad = pair.Key, Value = pair.Value });
            writer.SortedRows("hold-progress", held.ToArray());
            List<SavedNumber> aggressiveRows = new();
            foreach (ulong squad in aggressive) aggressiveRows.Add(new SavedNumber { Squad = squad });
            writer.SortedRows("aggressive", aggressiveRows.ToArray());
            writer.Rows("aggression-requests", aggressionRequests);
            List<SavedMember> attacking = new();
            foreach (var pair in attackingMembers)
            {
                if (writer.Holds(pair.Value)) attacking.Add(new SavedMember { Squad = pair.Key, Member = pair.Value });
            }

            writer.SortedRows("attacking-members", attacking.ToArray());
            List<SavedRosterIndex> next = new();
            foreach (var pair in nextRosterIndex) next.Add(new SavedRosterIndex { Key = pair.Key, Index = pair.Value });
            writer.SortedRows("next-roster-index", next.ToArray());
            List<SavedRosterIndex> indices = new();
            foreach (var pair in rosterIndices) indices.Add(new SavedRosterIndex { Key = pair.Key, Index = pair.Value });
            writer.SortedRows("roster-indices", indices.ToArray());
        }

        public void ReadSnapshot(C3SnapshotReader reader)
        {
            static void Add<TValue>(NativeHashMap<ulong, TValue> map, ulong key, TValue value) where TValue : unmanaged
            {
                if (!map.TryAdd(key, value)) throw new System.IO.InvalidDataException("A squad is saved twice.");
            }

            squads.Clear();
            foreach (SavedSquad row in reader.Rows<SavedSquad>("squads")) Add(squads, row.Squad, row.Status);
            bonuses.Clear();
            foreach (SavedBonuses row in reader.Rows<SavedBonuses>("bonuses")) Add(bonuses, row.Squad, row.Bonuses);
            holdProgress.Clear();
            foreach (SavedNumber row in reader.Rows<SavedNumber>("hold-progress")) Add(holdProgress, row.Squad, row.Value);
            aggressive.Clear();
            foreach (SavedNumber row in reader.Rows<SavedNumber>("aggressive")) aggressive.Add(row.Squad);
            reader.Rows("aggression-requests", aggressionRequests);
            membersIndexStale = true;
            attackingMembers.Clear();
            foreach (SavedMember saved in reader.Rows<SavedMember>("attacking-members"))
                attackingMembers.Add(saved.Squad, saved.Member);
            nextRosterIndex.Clear();
            foreach (SavedRosterIndex row in reader.Rows<SavedRosterIndex>("next-roster-index"))
                nextRosterIndex[(uint)row.Key] = row.Index;
            rosterIndices.Clear();
            foreach (SavedRosterIndex row in reader.Rows<SavedRosterIndex>("roster-indices")) rosterIndices[row.Key] = row.Index;
        }

        [C3SnapshotRow("squad-status")]
        private struct SavedSquad
        {
            public ulong Squad;
            public SquadStatus Status;
        }

        [C3SnapshotRow("squad-bonuses")]
        private struct SavedBonuses
        {
            public ulong Squad;
            public WorldSquadBonuses Bonuses;
        }

        // A squad's hold progress, or 0 for one that is aggressive.
        [C3SnapshotRow("squad-number")]
        private struct SavedNumber
        {
            public ulong Squad;
            public ulong Value;
        }

        [C3SnapshotRow("squad-attacking-member")]
        private struct SavedMember
        {
            public ulong Squad;
            public Entity Member;
        }

        // A player's next roster index by slot, or a squad's by squad id.
        [C3SnapshotRow("squad-roster-index")]
        private struct SavedRosterIndex
        {
            public ulong Key;
            public int Index;
        }

        protected override void OnCreate()
        {
            members = GetEntityQuery(ComponentType.ReadWrite<C3SquadRuntime>(),
                ComponentType.ReadWrite<C3SquadRequest>(),
                ComponentType.ReadOnly<C3UnitOrder>(),
                ComponentType.ReadOnly<C3LifeState>(),
                ComponentType.ReadOnly<WorldEntityOwner>(),
                ComponentType.ReadOnly<C3CombatPolicy>(),
                ComponentType.ReadOnly<C3UnitActivity>());
            RequireForUpdate<C3SimulationClock>();
            squads = new NativeHashMap<ulong, SquadStatus>(64, Allocator.Persistent);
            bonuses = new NativeHashMap<ulong, WorldSquadBonuses>(64, Allocator.Persistent);
            holdProgress = new NativeHashMap<ulong, ulong>(64, Allocator.Persistent);
            pendingTroops = new NativeHashMap<ulong, int>(64, Allocator.Persistent);
            memberCounts = new NativeHashMap<ulong, int>(64, Allocator.Persistent);
            aggressive = new NativeHashSet<ulong>(64, Allocator.Persistent);
            aggressionRequests = new NativeList<SquadAggression>(64, Allocator.Persistent);
            attackingMembers = new NativeParallelMultiHashMap<ulong, Entity>(256, Allocator.Persistent);
            expired = new NativeList<ulong>(64, Allocator.Persistent);
            formationUnitCounts = new NativeHashMap<int, int>(64, Allocator.Persistent);
            memberSlots = new NativeList<SquadMember>(Allocator.Persistent);
            work = new NativeList<SquadMember>(Allocator.Persistent);
            indexed = new NativeList<IndexedMember>(Allocator.Persistent);
            squadMembers = new NativeList<Entity>(Allocator.Persistent);
            squadMemberOrder = new NativeList<int>(Allocator.Persistent);
            squadOrder = new NativeList<ulong>(64, Allocator.Persistent);
            squadOwners = new NativeList<uint>(64, Allocator.Persistent);
            squadMemberRanges = new NativeHashMap<ulong, int2>(64, Allocator.Persistent);
        }

        protected override void OnDestroy()
        {
            squads.Dispose();
            bonuses.Dispose();
            holdProgress.Dispose();
            pendingTroops.Dispose();
            memberCounts.Dispose();
            aggressive.Dispose();
            aggressionRequests.Dispose();
            attackingMembers.Dispose();
            expired.Dispose();
            formationUnitCounts.Dispose();
            memberSlots.Dispose();
            work.Dispose();
            indexed.Dispose();
            squadMembers.Dispose();
            squadMemberOrder.Dispose();
            squadOrder.Dispose();
            squadOwners.Dispose();
            squadMemberRanges.Dispose();
        }

        private struct IndexedMember
        {
            public Entity Entity;
            public ulong SquadId;
            public uint Owner;
        }

        private void IndexMembersFromComponents()
        {
            members.CompleteDependency();
            using NativeArray<Entity> entities = members.ToEntityArray(Allocator.Temp);
            using NativeArray<C3SquadRuntime> runtimes = members.ToComponentDataArray<C3SquadRuntime>(Allocator.Temp);
            indexed.ResizeUninitialized(entities.Length);
            for (int index = 0; index < entities.Length; index++)
                indexed[index] = new IndexedMember
                    { Entity = entities[index], SquadId = runtimes[index].SquadId, Owner = runtimes[index].OwnerSlot };
            IndexMembers();
        }

        private void IndexMembers()
        {
            new IndexMembersJob
            {
                Indexed = indexed.AsArray(),
                Members = squadMembers,
                Order = squadMemberOrder,
                Squads = squadOrder,
                Owners = squadOwners,
                Ranges = squadMemberRanges
            }.Run();
            membersIndexStale = false;
        }

        // Groups the members by squad, keeping their order within a squad.
        [BurstCompile]
        private struct IndexMembersJob : IJob
        {
            [ReadOnly] public NativeArray<IndexedMember> Indexed;
            public NativeList<Entity> Members;
            public NativeList<int> Order;
            public NativeList<ulong> Squads;
            public NativeList<uint> Owners;
            public NativeHashMap<ulong, int2> Ranges;

            public void Execute()
            {
                Squads.Clear();
                Owners.Clear();
                Ranges.Clear();
                foreach (IndexedMember member in Indexed)
                {
                    if (member.SquadId == 0) continue;
                    if (Ranges.TryGetValue(member.SquadId, out int2 range)) range.y++;
                    else
                    {
                        range = new int2(0, 1);
                        Squads.Add(member.SquadId);
                        Owners.Add(member.Owner);
                    }
                    Ranges[member.SquadId] = range;
                }
                int start = 0;
                foreach (ulong squad in Squads)
                {
                    int count = Ranges[squad].y;
                    Ranges[squad] = new int2(start, 0);
                    start += count;
                }
                Members.ResizeUninitialized(start);
                Order.ResizeUninitialized(start);
                for (int index = 0; index < Indexed.Length; index++)
                {
                    IndexedMember member = Indexed[index];
                    if (member.SquadId == 0) continue;
                    int2 range = Ranges[member.SquadId];
                    Members[range.x + range.y] = member.Entity;
                    Order[range.x + range.y] = index;
                    range.y++;
                    Ranges[member.SquadId] = range;
                }
            }
        }

        private struct SquadMember
        {
            public Entity Entity;
            public C3SquadRuntime Current;
            public C3SquadRuntime Next;
            public uint Owner;
            public bool Alive;
            public bool StandGround;
            public C3UnitActivityKind Activity;
            public bool HasRequests;
            public bool HasFormationOrder;
            public bool Attacking;
            public bool Engaged;
            public bool CanAcquire;
        }

        [BurstCompile]
        private struct CollectSquadWork : IJobChunk
        {
            [ReadOnly] public EntityTypeHandle Entities;
            [ReadOnly] public ComponentTypeHandle<C3SquadRuntime> Runtime;
            [ReadOnly] public BufferTypeHandle<C3SquadRequest> Requests;
            [ReadOnly] public BufferTypeHandle<C3UnitOrder> Orders;
            [ReadOnly] public ComponentTypeHandle<C3LifeState> Life;
            [ReadOnly] public ComponentTypeHandle<WorldEntityOwner> Owner;
            [ReadOnly] public ComponentTypeHandle<C3CombatPolicy> Policy;
            [ReadOnly] public ComponentTypeHandle<C3UnitActivity> Activity;
            [ReadOnly] public ComponentTypeHandle<C3CombatRuntime> Combat;
            [ReadOnly] public NativeArray<int> FirstSlots;
            [NativeDisableParallelForRestriction] public NativeArray<SquadMember> Slots;

            // Chunks fill their own slot ranges, so members keep query order.
            public void Execute(in ArchetypeChunk chunk, int unfilteredChunkIndex,
                bool useEnabledMask, in v128 chunkEnabledMask)
            {
                int first = FirstSlots[unfilteredChunkIndex];
                var runtime = chunk.GetNativeArray(ref Runtime);
                var requests = chunk.GetBufferAccessor(ref Requests);
                var orders = chunk.GetBufferAccessor(ref Orders);
                NativeArray<Entity> entities = default;
                NativeArray<C3LifeState> life = default;
                NativeArray<WorldEntityOwner> owners = default;
                NativeArray<C3CombatPolicy> policies = default;
                NativeArray<C3UnitActivity> activities = default;
                NativeArray<C3CombatRuntime> combat = default;
                bool loaded = false;
                for (int i = 0; i < chunk.Count; i++)
                {
                    DynamicBuffer<C3UnitOrder> unitOrders = orders[i];
                    bool hasFormationOrder = false;
                    for (int o = 0; o < unitOrders.Length; o++)
                    {
                        if (unitOrders[o].FormationDefinitionId != 0)
                        {
                            hasFormationOrder = true;
                            break;
                        }
                    }
                    bool hasRequests = requests[i].Length != 0;
                    bool pending = runtime[i].SquadId != 0 || hasRequests || hasFormationOrder;
                    if (!pending)
                    {
                        Slots[first + i] = default;
                        continue;
                    }
                    if (!loaded)
                    {
                        entities = chunk.GetNativeArray(Entities);
                        life = chunk.GetNativeArray(ref Life);
                        owners = chunk.GetNativeArray(ref Owner);
                        policies = chunk.GetNativeArray(ref Policy);
                        activities = chunk.GetNativeArray(ref Activity);
                        // Unarmed members (officers, drummers) have no combat runtime.
                        combat = chunk.GetNativeArray(ref Combat);
                        loaded = true;
                    }
                    Slots[first + i] = new SquadMember
                    {
                        Entity = entities[i], Current = runtime[i], Owner = owners[i].SlotId.Value,
                        Alive = life[i].IsAlive, StandGround = (policies[i].Flags & C3CombatPolicyFlags.HoldGround) != 0,
                        Activity = activities[i].Kind, HasRequests = hasRequests,
                        HasFormationOrder = hasFormationOrder,
                        Attacking = unitOrders.Length != 0 && unitOrders[0].Kind == C3UnitOrderKind.Attack,
                        Engaged = combat.IsCreated && combat[i].TargetEntityId != 0,
                        CanAcquire = combat.IsCreated && (policies[i].Flags & C3CombatPolicyFlags.AutoAcquire) != 0 &&
                            (policies[i].Flags & C3CombatPolicyFlags.Peace) == 0
                    };
                }
            }
        }

        // A command applied while paused forms or changes squads at once, as
        // the original does on the order's arrival; holding ground waits for
        // the match to run.
        internal void UpdateWhilePaused()
        {
            accrue = false;
            try
            {
                Update();
            }
            finally
            {
                accrue = true;
            }
        }

        private bool accrue = true;

        protected override void OnUpdate()
        {
            if (!C3WorldCatalogAccess.TryGet(EntityManager, out C3WorldCatalogs? catalogs)) return;
            C3FormationCatalog formations = catalogs.Formations;
            C3SimulationClock clock = SystemAPI.GetSingleton<C3SimulationClock>();
            ulong tick = clock.Tick;
            // How long a squad stands its ground before its formation's
            // standing bonuses hold.
            ulong holdDuration = (ulong)Unity.Mathematics.math.ceil(clock.TicksPerSecond * catalogs.Rules.SquadHoldSeconds);
            bool hasAnyRequests;
            using (CollectMarker.Auto())
            {
                int count = members.CalculateEntityCount();
                memberSlots.ResizeUninitialized(count);
                work.Clear();
                work.Capacity = math.max(work.Capacity, count);
                using NativeArray<int> firstSlots = members.CalculateBaseEntityIndexArray(Allocator.TempJob);
                new CollectSquadWork
                {
                    Entities = GetEntityTypeHandle(),
                    Runtime = GetComponentTypeHandle<C3SquadRuntime>(true),
                    Requests = GetBufferTypeHandle<C3SquadRequest>(true),
                    Orders = GetBufferTypeHandle<C3UnitOrder>(true),
                    Life = GetComponentTypeHandle<C3LifeState>(true),
                    Owner = GetComponentTypeHandle<WorldEntityOwner>(true),
                    Policy = GetComponentTypeHandle<C3CombatPolicy>(true),
                    Activity = GetComponentTypeHandle<C3UnitActivity>(true),
                    Combat = GetComponentTypeHandle<C3CombatRuntime>(true),
                    FirstSlots = firstSlots,
                    Slots = memberSlots.AsArray()
                }.ScheduleParallel(members, Dependency).Complete();
                using var anyRequests = new NativeReference<int>(0, Allocator.TempJob);
                new CompactSquadWork { Slots = memberSlots.AsArray(), Work = work, HasRequests = anyRequests }.Run();
                hasAnyRequests = anyRequests.Value != 0;
            }
            // The formation catalog is immutable for a world; cache what the
            // membership pass needs so the per-member work runs in Burst.
            if (formationUnitCounts.Count != formations.Count)
            {
                formationUnitCounts.Clear();
                for (int index = 0; index < formations.Count; index++)
                {
                    C3Formation definition = formations.DefinitionAt(index);
                    formationUnitCounts[definition.Id] = definition.UnitCount;
                }
            }

            var workItems = work.AsArray();
            if (hasAnyRequests)
            {
                using (RequestsMarker.Auto())
                for (int index = 0; index < workItems.Length; index++)
                {
                    SquadMember member = workItems[index];
                    if (!member.HasRequests) continue;
                    member.Next = ApplyRequests(member, formations);
                    workItems[index] = member;
                }
            }

            indexed.ResizeUninitialized(workItems.Length);
            using (ResolveMarker.Auto())
            {
                new ResolveSquadsJob
                {
                    Work = workItems,
                    FormationUnitCounts = formationUnitCounts,
                    Squads = squads,
                    Bonuses = bonuses,
                    HoldProgress = holdProgress,
                    PendingTroops = pendingTroops,
                    MemberCounts = memberCounts,
                    Aggressive = aggressive,
                    AggressionRequests = aggressionRequests,
                    AttackingMembers = attackingMembers,
                    Expired = expired,
                    Orders = GetBufferLookup<C3UnitOrder>(true),
                    HoldDuration = holdDuration,
                    Accrue = accrue
                }.Run();
                new WriteSquadsJob
                {
                    Work = workItems,
                    FormationUnitCounts = formationUnitCounts,
                    Squads = squads,
                    Bonuses = bonuses,
                    HoldProgress = holdProgress,
                    PendingTroops = pendingTroops,
                    Indexed = indexed.AsArray(),
                    Runtimes = GetComponentLookup<C3SquadRuntime>(),
                    HealthRequests = GetBufferLookup<C3HealthRequest>(),
                    CombatReplication = GetComponentLookup<C3CombatReplication>(),
                    HoldDuration = holdDuration,
                    DismissShare = catalogs.Rules.SquadDismissShare,
                    Tick = tick
                }.Schedule(workItems.Length, 64, Dependency).Complete();
                IndexMembers();
            }
        }

        [BurstCompile]
        private struct CompactSquadWork : IJob
        {
            [ReadOnly] public NativeArray<SquadMember> Slots;
            public NativeList<SquadMember> Work;
            public NativeReference<int> HasRequests;

            public void Execute()
            {
                int requests = 0;
                foreach (SquadMember member in Slots)
                {
                    if (member.Entity == Entity.Null) continue;
                    Work.AddNoResize(member);
                    if (member.HasRequests) requests = 1;
                }
                HasRequests.Value = requests;
            }
        }

        private C3SquadRuntime ApplyRequests(SquadMember member, C3FormationCatalog formations)
        {
            C3SquadRuntime next = member.Current;
            DynamicBuffer<C3SquadRequest> requests = EntityManager.GetBuffer<C3SquadRequest>(member.Entity);
            foreach (C3SquadRequest request in requests)
            {
                C3UnitOrder order = request.Order;
                if (request.Disband != 0)
                    next = default;
                else if (request.Placed != 0)
                {
                    next.GroupCenter = request.GroupCenter;
                    next.GroupFacing = request.GroupFacing;
                    next.GroupFrontRow = request.GroupFrontRow;
                }
                else if (order.FormationDefinitionId != 0)
                {
                    uint owner = member.Owner;
                    if (!rosterIndices.TryGetValue(order.FormationId, out int rosterIndex))
                    {
                        nextRosterIndex.TryGetValue(owner, out rosterIndex);
                        if (request.Restore != 0) rosterIndex = request.RosterIndex;
                        nextRosterIndex[owner] = System.Math.Max(nextRosterIndex.GetValueOrDefault(owner), rosterIndex + 1);
                        rosterIndices.Add(order.FormationId, rosterIndex);
                    }
                    // A restore preserves saved values; they are replaced only when
                    // setting a formation, including refill.
                    if (request.Restore != 0)
                        bonuses[order.FormationId] = request.Bonuses;
                    else if ((order.ResetSquadBonuses != 0 || !bonuses.ContainsKey(order.FormationId)) &&
                        formations.TryGet(order.FormationDefinitionId, out var mask))
                        bonuses[order.FormationId] = new WorldSquadBonuses(
                            mask.DamageBonus, mask.ShieldBonus, mask.HoldDamageBonus, mask.HoldShieldBonus);
                    next = new C3SquadRuntime
                    {
                        SquadId = order.FormationId,
                        FormationDefinitionId = order.FormationDefinitionId,
                        SlotIndex = order.FormationSlotIndex,
                        SlotPosition = order.Destination,
                        Facing = order.TargetDirection,
                        RosterIndex = rosterIndex,
                        GridWidth = request.Restore != 0 ? request.GridWidth : order.FormationWidth,
                        GridHeight = request.Restore != 0 ? request.GridHeight : order.FormationHeight,
                        OwnerSlot = member.Owner,
                        GroupCenter = next.GroupCenter,
                        GroupFacing = next.GroupFacing,
                        GroupFrontRow = next.GroupFrontRow
                    };
                }
            }
            requests.Clear();
            return next;
        }

        [BurstCompile]
        private struct ResolveSquadsJob : IJob
        {
            public NativeArray<SquadMember> Work;
            [ReadOnly] public NativeHashMap<int, int> FormationUnitCounts;
            public NativeHashMap<ulong, SquadStatus> Squads;
            public NativeHashMap<ulong, WorldSquadBonuses> Bonuses;
            public NativeHashMap<ulong, ulong> HoldProgress;
            public NativeHashMap<ulong, int> PendingTroops;
            public NativeHashMap<ulong, int> MemberCounts;
            public NativeHashSet<ulong> Aggressive;
            public NativeList<SquadAggression> AggressionRequests;
            public NativeParallelMultiHashMap<ulong, Entity> AttackingMembers;
            public NativeList<ulong> Expired;
            [ReadOnly] public BufferLookup<C3UnitOrder> Orders;
            public ulong HoldDuration;
            public bool Accrue;

            public void Execute()
            {
                Squads.Clear();
                PendingTroops.Clear();
                MemberCounts.Clear();
                AttackingMembers.Clear();
                // A member that ran out of targets asks to end the aggression
                // from a view of its squad that can lag a decision wave: a
                // mate in the same wave may have found a victim. The request
                // holds only if nobody in the wave raised the squad and no
                // member is engaged once the squad is gathered below.
                var raised = new NativeHashSet<ulong>(AggressionRequests.Length, Allocator.Temp);
                var calmed = new NativeHashSet<ulong>(AggressionRequests.Length, Allocator.Temp);
                foreach (SquadAggression request in AggressionRequests)
                {
                    if (!request.Aggressive) continue;
                    Aggressive.Add(request.SquadId);
                    raised.Add(request.SquadId);
                }
                foreach (SquadAggression request in AggressionRequests)
                    if (!request.Aggressive && !raised.Contains(request.SquadId)) calmed.Add(request.SquadId);
                AggressionRequests.Clear();
                // Members of a squad are mostly adjacent in query order, so the
                // current squad's status, bonus and size stay local until the
                // squad changes; the tables end up the same.
                ulong statusId = 0, bonusId = 0, memberCountId = 0;
                bool hasStatus = false, hasBonus = false, hasMemberCount = false;
                int memberCountValue = 0;
                SquadStatus status = default;
                WorldSquadBonuses bonus = default;
                int definitionId = 0, unitCount = 0;
                bool hasDefinition = false, definitionFound = false;
                for (int index = 0; index < Work.Length; index++)
                {
                    SquadMember member = Work[index];
                    C3SquadRuntime current = member.Current;
                    C3SquadRuntime next = member.HasRequests ? member.Next : current;
                    if (!member.Alive || next.OwnerSlot != member.Owner)
                        next = default;

                    if (next.SquadId != 0 && (!hasDefinition || definitionId != next.FormationDefinitionId))
                    {
                        definitionId = next.FormationDefinitionId;
                        hasDefinition = true;
                        definitionFound = FormationUnitCounts.TryGetValue(definitionId, out unitCount);
                    }
                    if (next.SquadId != 0 && definitionFound)
                    {
                        if (!hasStatus || statusId != next.SquadId)
                        {
                            if (hasStatus) Squads[statusId] = status;
                            statusId = next.SquadId;
                            hasStatus = true;
                            if (!Squads.TryGetValue(statusId, out status))
                            {
                                status = default;
                                // Hold accrues only while the squad is not
                                // aggressive.
                                status.Aggressive = Aggressive.Contains(statusId);
                                status.CanHold = true;
                                status.MaintainHold = true;
                            }
                        }
                        if (!hasBonus || bonusId != next.SquadId)
                        {
                            bonusId = next.SquadId;
                            hasBonus = true;
                            bonus = Bonuses[bonusId];
                        }
                        // A hold needs a hold bonus of its own.
                        status.CanHold &= member.StandGround && member.Activity != C3UnitActivityKind.Navigating &&
                            (bonus.HoldShield > 0 || bonus.HoldDamage > 0) &&
                            (bonus.HoldShield != bonus.Shield || bonus.HoldDamage != bonus.Damage);
                        status.MaintainHold &= member.StandGround && member.Activity != C3UnitActivityKind.Navigating;
                        status.Moving |= member.Alive && member.Activity == C3UnitActivityKind.Navigating;
                        status.Engaged |= member.Alive && member.Engaged;
                        status.CanAcquire |= member.Alive && member.CanAcquire;
                        if (member.Alive && member.Attacking)
                            AttackingMembers.Add(next.SquadId, member.Entity);
                        if (next.SlotIndex < unitCount)
                            status.Troops++;
                        next.ShieldBonus = current.ShieldBonus;
                        next.DamageBonus = current.DamageBonus;
                        next.HoldAnchorTick = current.HoldAnchorTick;
                        next.HoldAccrued = current.HoldAccrued;
                        next.HoldTicks = current.HoldTicks;
                    }
                    else if (next.FormationDefinitionId == -1)
                    {
                        if (!hasStatus || statusId != next.SquadId)
                        {
                            if (hasStatus) Squads[statusId] = status;
                            statusId = next.SquadId;
                            hasStatus = true;
                            Squads.TryGetValue(statusId, out status);
                        }
                        status.Troops++;
                    }
                    else next = default;
                    if (member.Alive && member.HasFormationOrder)
                    {
                        foreach (C3UnitOrder queued in Orders[member.Entity])
                        {
                            if (queued.FormationId == next.SquadId || queued.FormationDefinitionId == 0 ||
                                !FormationUnitCounts.TryGetValue(queued.FormationDefinitionId, out int pending) ||
                                queued.FormationSlotIndex >= pending)
                                continue;
                            PendingTroops.TryGetValue(queued.FormationId, out int count);
                            PendingTroops[queued.FormationId] = count + 1;
                        }
                    }
                    if (next.SquadId != 0)
                    {
                        if (!hasMemberCount || memberCountId != next.SquadId)
                        {
                            if (hasMemberCount) MemberCounts[memberCountId] = memberCountValue;
                            memberCountId = next.SquadId;
                            hasMemberCount = true;
                            MemberCounts.TryGetValue(memberCountId, out memberCountValue);
                        }
                        memberCountValue++;
                    }
                    member.Next = next;
                    Work[index] = member;
                }
                if (hasStatus) Squads[statusId] = status;
                if (hasMemberCount) MemberCounts[memberCountId] = memberCountValue;

                Expired.Clear();
                foreach (var pair in Bonuses)
                    if (!Squads.ContainsKey(pair.Key)) Expired.Add(pair.Key);
                foreach (ulong id in Expired) Bonuses.Remove(id);
                Expired.Clear();
                // A squad none of whose members may search any more (attack
                // disabled) can never end its aggression from a search.
                foreach (ulong id in Aggressive)
                    if (!Squads.TryGetValue(id, out SquadStatus squad) || !squad.CanAcquire ||
                        calmed.Contains(id) && !squad.Engaged)
                        Expired.Add(id);
                foreach (ulong id in Expired)
                {
                    Aggressive.Remove(id);
                    if (!Squads.TryGetValue(id, out SquadStatus squad)) continue;
                    squad.Aggressive = false;
                    Squads[id] = squad;
                }
                Expired.Clear();
                foreach (var pair in HoldProgress)
                    if (!Squads.TryGetValue(pair.Key, out SquadStatus held) || !held.MaintainHold)
                        Expired.Add(pair.Key);
                foreach (ulong id in Expired) HoldProgress.Remove(id);
                if (!Accrue) return;
                foreach (var pair in Squads)
                {
                    // Hold accrues only while the squad is not aggressive.
                    if (!pair.Value.CanHold || pair.Value.Aggressive) continue;
                    HoldProgress.TryGetValue(pair.Key, out ulong progress);
                    HoldProgress[pair.Key] = math.min(HoldDuration, progress + 1);
                }

            }
        }

        // Each member writes only its own runtime, health requests and mark;
        // the squad tables are complete and read-only here.
        [BurstCompile]
        private struct WriteSquadsJob : IJobParallelFor
        {
            [ReadOnly] public NativeArray<SquadMember> Work;
            [ReadOnly] public NativeHashMap<int, int> FormationUnitCounts;
            [ReadOnly] public NativeHashMap<ulong, SquadStatus> Squads;
            [ReadOnly] public NativeHashMap<ulong, WorldSquadBonuses> Bonuses;
            [ReadOnly] public NativeHashMap<ulong, ulong> HoldProgress;
            [ReadOnly] public NativeHashMap<ulong, int> PendingTroops;
            public NativeArray<IndexedMember> Indexed;
            [NativeDisableParallelForRestriction] public ComponentLookup<C3SquadRuntime> Runtimes;
            [NativeDisableParallelForRestriction] public BufferLookup<C3HealthRequest> HealthRequests;
            [NativeDisableParallelForRestriction] public ComponentLookup<C3CombatReplication> CombatReplication;
            public ulong HoldDuration;
            public float DismissShare;
            public ulong Tick;

            public void Execute(int index)
            {
                {
                    SquadMember member = Work[index];
                    C3SquadRuntime current = member.Next;
                    if (current.SquadId == 0 || current.FormationDefinitionId == -1)
                    {
                        Indexed[index] = new IndexedMember
                            { Entity = member.Entity, SquadId = current.SquadId, Owner = current.OwnerSlot };
                        Write(member.Entity, member.Current, current);
                        return;
                    }
                    C3SquadRuntime next = current;
                    int unitCount = FormationUnitCounts[current.FormationDefinitionId];
                    WorldSquadBonuses bonus = Bonuses[current.SquadId];
                    next.ShieldBonus = bonus.Shield;
                    next.DamageBonus = bonus.Damage;
                    HoldProgress.TryGetValue(current.SquadId, out ulong holdTicks);
                    SquadStatus status = Squads[current.SquadId];
                    // The curve is rewritten only when it no longer gives the
                    // hold this tick: a start, pause, resume, break or completion.
                    bool accruing = status.CanHold && !status.Aggressive && holdTicks < HoldDuration;
                    if (holdTicks == 0)
                    {
                        next.HoldAnchorTick = 0;
                        next.HoldAccrued = 0;
                        next.HoldTicks = 0;
                    }
                    else if (current.HoldTicks != HoldDuration || (current.HoldAnchorTick != 0) != accruing ||
                        current.HeldTicks(Tick) != holdTicks)
                    {
                        next.HoldAnchorTick = accruing ? Tick : 0;
                        next.HoldAccrued = (uint)holdTicks;
                        next.HoldTicks = (uint)HoldDuration;
                    }
                    // A squad below its dismiss share disbands, as in the original.
                    PendingTroops.TryGetValue(current.SquadId, out int pendingCount);
                    if (Squads[current.SquadId].Troops + pendingCount < unitCount * DismissShare)
                        next = default;
                    // Once earned, hold survives combat in place.
                    else if (holdTicks >= HoldDuration)
                    {
                        next.ShieldBonus = bonus.HoldShield;
                        next.DamageBonus = bonus.HoldDamage;
                    }
                    Indexed[index] = new IndexedMember
                        { Entity = member.Entity, SquadId = next.SquadId, Owner = next.OwnerSlot };
                    Write(member.Entity, member.Current, next);
                }
            }

            private void Write(Entity entity, C3SquadRuntime current, C3SquadRuntime next)
            {
                if (current.SquadId == next.SquadId &&
                    current.FormationDefinitionId == next.FormationDefinitionId &&
                    current.SlotIndex == next.SlotIndex &&
                    math.all(current.SlotPosition == next.SlotPosition) &&
                    math.all(current.Facing == next.Facing) &&
                    math.all(current.GroupCenter == next.GroupCenter) && math.all(current.GroupFacing == next.GroupFacing) &&
                    current.GroupFrontRow == next.GroupFrontRow &&
                    current.ShieldBonus == next.ShieldBonus && current.DamageBonus == next.DamageBonus &&
                    current.HoldAnchorTick == next.HoldAnchorTick && current.HoldAccrued == next.HoldAccrued &&
                    current.HoldTicks == next.HoldTicks && current.GridWidth == next.GridWidth && current.GridHeight == next.GridHeight)
                    return;
                if (current.ShieldBonus != next.ShieldBonus)
                    HealthRequests[entity].Add(new C3HealthRequest
                    {
                        DeltaShield = next.ShieldBonus - current.ShieldBonus
                    });
                Runtimes[entity] = next;
                if (CombatReplication.HasComponent(entity))
                {
                    CombatReplication.SetComponentEnabled(entity, true);
                }
            }
        }
    }
}
