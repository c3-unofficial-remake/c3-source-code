// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Navigation;
using C3World;
using Unity.Entities;
using Unity.Transforms;
using Unity.Mathematics;

namespace C3Gameplay
{
    internal struct C3ScheduledSquadCreation : IComponentData
    {
        public ulong OfficerId;
        public int FormationId;
        public C3NationUnitIndex Troop;
        public uint PlayerSlot;
    }

    public partial class C3AuthorityCommandExecutionSystem
    {
        // How far an officer recruits: the gameplay data's rules.
        private float OfficerSearchRadius => C3WorldCatalogAccess.Get(EntityManager).Rules.OfficerSearchRadius;
        private readonly HashSet<Entity> recruitedThisTick = new();
        private readonly HashSet<Entity> squadCandidates = new();
        private readonly HashSet<ulong> fillingSquads = new();
        private readonly List<C3SquadRecruitment.Candidate> recruitCandidates = new();
        private readonly List<Entity> recruitedSquadUnits = new();
        private readonly List<C3FormationMoveMember> squadRecipients = new();

        private C3AuthorityCommandOutcome ExecuteSquadCreation(Entity commandEntity, ulong sequence)
        {
            var command = EntityManager.GetComponentData<C3ScheduledSquadCreation>(commandEntity);
            // The members the client recruited; a squad saved before they
            // were named, a bot's or a mission's names none.
            sentSquadMembers.Clear();
            membersNamed = EntityManager.HasBuffer<C3FormationMoveMember>(commandEntity) &&
                EntityManager.GetBuffer<C3FormationMoveMember>(commandEntity).Length != 0;
            if (membersNamed)
                foreach (C3FormationMoveMember member in EntityManager.GetBuffer<C3FormationMoveMember>(commandEntity))
                    if (entitiesById.TryGetValue(member.EntityId, out Entity entity))
                        sentSquadMembers.Add(entity);
            C3SquadCreationResult result = RecruitSquad(command, sequence);
            if (result is not (C3SquadCreationResult.Created or C3SquadCreationResult.CreatedFilled))
                return C3AuthorityCommandOutcome.Squad(command.OfficerId, result);
            // The squad takes this command's sequence as its id.
            var members = new ulong[recruitedSquadUnits.Count];
            for (int index = 0; index < members.Length; index++)
                members[index] = EntityManager.GetComponentData<WorldEntityIdentity>(recruitedSquadUnits[index]).Id.Value;
            return C3AuthorityCommandOutcome.Squad(command.OfficerId, result, sequence, members);
        }

        private readonly HashSet<Entity> sentSquadMembers = new();
        // The command named members, whether or not they still exist.
        private bool membersNamed;

        // The squad forms from the members the client sent, each checked by
        // the shared rule; the nearest free troops fill for any that can no
        // longer join. The original recruits on the server instead: here the
        // client's choice stands, so what it shows is what forms.
        private C3SquadCreationResult RecruitSquad(C3ScheduledSquadCreation command, ulong sequence)
        {
            if (formations == null || !formations.TryGet(command.FormationId, out var formation) ||
                !entitiesById.TryGetValue(command.OfficerId, out Entity officer) ||
                !EntityManager.HasComponent<C3SquadRuntime>(officer) ||
                !EntityManager.GetComponentData<C3LifeState>(officer).IsAlive ||
                !InNoSquad(officer) || recruitedThisTick.Contains(officer)) return C3SquadCreationResult.InvalidOfficer;
            uint owner = EntityManager.GetComponentData<WorldEntityOwner>(officer).SlotId.Value;
            var definition = C3WorldCatalogAccess.IdOf(EntityManager, officer);
            if (owner != command.PlayerSlot ||
                !formations.TryGetRecruitment(definition.NationSid.ToString(), definition.ObjectSid.ToString(), out var profile) ||
                !profile.FormationIds.Contains(command.FormationId)) return C3SquadCreationResult.InvalidOfficer;
            LocalTransform pose = EntityManager.GetComponentData<LocalTransform>(officer);
            // A client's members were counted on replicas that trail; a bot or
            // a mission recruits by the plain rule.
            float radius = OfficerSearchRadius * (membersNamed ? C3SquadRecruitment.AuthorityReach : 1f);
            var unitIndex = World.GetExistingSystemManaged<C3UnitSpatialIndexSystem>();
            unitIndex.Refresh();
            squadCandidates.Clear();
            unitIndex.Index.CollectCircle(pose.Position.xz, radius, squadCandidates);
            recruitCandidates.Clear();
            foreach (Entity entity in squadCandidates)
                if (EntityManager.HasComponent<C3SquadRuntime>(entity))
                    recruitCandidates.Add(RecruitCandidate(entity));
            List<Entity> troops = recruitedSquadUnits;
            C3SquadCreationResult result = C3SquadRecruitment.Recruit(RecruitCandidate(officer), recruitCandidates,
                profile, formation, C3WorldCatalogAccess.Get(EntityManager).Match.IdOrNone(command.Troop), radius, troops,
                membersNamed ? sentSquadMembers : null);
            if (result != C3SquadCreationResult.Created) return result;
            bool filled = false;
            if (membersNamed)
                foreach (Entity member in troops)
                    filled |= !sentSquadMembers.Contains(member);
            squadRecipients.Clear();
            foreach (Entity entity in troops)
                squadRecipients.Add(new C3FormationMoveMember
                    { EntityId = EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id.Value });
            var move = new C3ScheduledFormationMoveCommand
            {
                PlayerSlot = owner, FormationDefinitionId = formation.Id, TargetPosition = pose.Position.xz,
                TargetDirection = math.normalizesafe(math.mul(pose.Rotation, new float3(0, 0, 1)).xz, new float2(0, 1)),
                QueueMode = C3OrderQueueMode.Replace
            };
            if (!TryBuildAuthoritativePlan(move, squadRecipients, out var plan, creatingSquad: true))
                return C3SquadCreationResult.InvalidOfficer;
            ApplyFormationPlan(plan, owner, sequence, C3OrderQueueMode.Replace, false, false, formation.Id, resetSquadBonuses: true);
            recruitedThisTick.UnionWith(troops);
            return filled ? C3SquadCreationResult.CreatedFilled : C3SquadCreationResult.Created;
        }

        private C3SquadRecruitment.Candidate RecruitCandidate(Entity entity) => new()
        {
            Entity = entity,
            Unit = C3WorldCatalogAccess.IdOf(EntityManager, entity),
            Owner = EntityManager.GetComponentData<WorldEntityOwner>(entity).SlotId.Value,
            Position = EntityManager.GetComponentData<LocalTransform>(entity).Position.xz,
            Id = EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id.Value,
            Free = EntityManager.GetComponentData<C3LifeState>(entity).IsAlive && InNoSquad(entity) &&
                !recruitedThisTick.Contains(entity),
            Guarding = IsGuarding(entity)
        };

        // A squad disbanded earlier this tick frees its members for a create
        // after it, as a player disbands and regroups at once.
        private bool InNoSquad(Entity entity) =>
            EntityManager.GetComponentData<C3SquadRuntime>(entity).SquadId is var squad &&
            (squad == 0 || disbandedSquads.Contains(squad));

        private readonly List<int> squadSlotIndices = new();
        // The squads this tick's commands looked up, null for none ashore.
        private readonly Dictionary<ulong, List<Entity>?> squadMembersById = new();
        private readonly Stack<List<Entity>> squadMemberLists = new();
        private C3SquadSystem? squadSystem;
        private readonly HashSet<ulong> disbandedSquads = new();
        // Squads with members aboard a ferry or on its ladder.
        private readonly HashSet<ulong> boardedSquads = new();
        // Squads a player's move or combat command named a member of this tick.
        private readonly HashSet<ulong> commandedSquads = new();

        private void NoteCommanded(ulong entityId)
        {
            if (boardedSquads.Count != 0 && entitiesById.TryGetValue(entityId, out Entity entity) &&
                EntityManager.HasComponent<C3SquadRuntime>(entity))
                commandedSquads.Add(EntityManager.GetComponentData<C3SquadRuntime>(entity).SquadId);
        }

        private void SnapshotSquads()
        {
            recruitedThisTick.Clear();
            foreach (List<Entity>? members in squadMembersById.Values)
            {
                if (members == null) continue;
                members.Clear();
                squadMemberLists.Push(members);
            }
            squadMembersById.Clear();
            disbandedSquads.Clear();
            boardedSquads.Clear();
            commandedSquads.Clear();
            using var units = boardedSquadUnits.ToEntityArray(Unity.Collections.Allocator.Temp);
            foreach (Entity entity in units)
            {
                ulong id = EntityManager.GetComponentData<C3SquadRuntime>(entity).SquadId;
                if (id != 0 && EntityManager.GetComponentData<C3LifeState>(entity).IsAlive) boardedSquads.Add(id);
            }
        }

        // A squad's living members ashore, in query order: members aboard a
        // ferry or on its ladder take no orders, so a squad partly aboard is
        // ordered as the members ashore.
        private bool TryGetSquadMembers(ulong squad, out List<Entity> members)
        {
            if (!squadMembersById.TryGetValue(squad, out List<Entity>? found))
            {
                squadSystem ??= World.GetOrCreateSystemManaged<C3SquadSystem>();
                foreach (Entity entity in squadSystem.Members.Of(squad))
                {
                    if (!EntityManager.Exists(entity) || EntityManager.HasComponent<Disabled>(entity) ||
                        !EntityManager.GetComponentData<C3LifeState>(entity).IsAlive ||
                        EntityManager.GetComponentData<C3SquadRuntime>(entity).SquadId != squad ||
                        EntityManager.HasComponent<C3Interior>(entity) ||
                        EntityManager.HasComponent<C3TransportCorridor>(entity))
                        continue;
                    found ??= squadMemberLists.Count != 0 ? squadMemberLists.Pop() : new List<Entity>();
                    found.Add(entity);
                }
                squadMembersById.Add(squad, found);
            }
            members = found!;
            return found != null;
        }

        // A squad a player orders while it is partly aboard calls its members
        // aboard out to follow the order. Only this tick's player commands
        // count, and only those that gave its members ashore an order: other
        // systems (combat, idle dispersal) also queue order requests.
        private void FollowBoardedSquads(C3TransportSystem transports)
        {
            foreach (ulong squad in boardedSquads)
            {
                if (!commandedSquads.Contains(squad) || disbandedSquads.Contains(squad) ||
                    !TryGetSquadMembers(squad, out var members)) continue;
                foreach (Entity member in members)
                {
                    bool ordered = false;
                    foreach (C3OrderRequest request in EntityManager.GetBuffer<C3OrderRequest>(member))
                        ordered |= request.Kind == C3OrderRequestKind.Clear ||
                            request.Kind == C3OrderRequestKind.Apply && request.Order.Kind != C3UnitOrderKind.Board;
                    if (!ordered) continue;
                    transports.FollowingSquads.Add(squad);
                    break;
                }
            }
            commandedSquads.Clear();
        }

        // Once its last member is ashore, a following squad takes its order
        // whole: a formation move again to where it sent the squad, any
        // other order as a member ashore holds it.
        private void RegroupLandedSquads(C3TransportSystem transports)
        {
            foreach (ulong squad in transports.LandedSquads)
            {
                if (disbandedSquads.Contains(squad) || !TryGetSquadMembers(squad, out var members)) continue;
                Entity leader = Entity.Null;
                foreach (Entity member in members)
                    if (EntityManager.GetBuffer<C3UnitOrder>(member).Length != 0)
                    {
                        leader = member;
                        break;
                    }
                if (leader == Entity.Null) continue;
                C3SquadRuntime runtime = EntityManager.GetComponentData<C3SquadRuntime>(leader);
                uint owner = EntityManager.GetComponentData<WorldEntityOwner>(leader).SlotId.Value;
                C3UnitOrder head = EntityManager.GetBuffer<C3UnitOrder>(leader)[0];
                if (head.FormationId == squad && math.lengthsq(runtime.GroupFacing) != 0)
                {
                    var move = new C3ScheduledFormationMoveCommand
                    {
                        PlayerSlot = owner, TargetPosition = runtime.GroupCenter, TargetDirection = runtime.GroupFacing,
                        QueueMode = C3OrderQueueMode.Replace, FormationDefinitionId = runtime.FormationDefinitionId
                    };
                    var recipients = members.Select(member => new C3FormationMoveMember
                        { EntityId = EntityManager.GetComponentData<WorldEntityIdentity>(member).Id.Value }).ToList();
                    // The order to the members ashore packed them into the
                    // slots of those aboard, so the squad takes fresh slots.
                    if (TryBuildAuthoritativePlan(move, recipients, out var plan, fillingSquad: true))
                        ApplyFormationPlan(plan, owner, squad, C3OrderQueueMode.Replace, false, false,
                            move.FormationDefinitionId, releaseHold: false);
                    continue;
                }
                using var orders = EntityManager.GetBuffer<C3UnitOrder>(leader).ToNativeArray(Unity.Collections.Allocator.Temp);
                foreach (Entity member in members)
                {
                    if (EntityManager.GetBuffer<C3UnitOrder>(member).Length != 0) continue;
                    for (int index = 0; index < orders.Length; index++)
                        EntityManager.GetBuffer<C3OrderRequest>(member).Add(new C3OrderRequest
                        {
                            Kind = C3OrderRequestKind.Apply, Order = orders[index],
                            QueueMode = index == 0 ? C3OrderQueueMode.Replace : C3OrderQueueMode.Append
                        });
                }
            }
            transports.LandedSquads.Clear();
        }

        private List<C3AttackCommandMember> ExpandSquadAttackMembers(DynamicBuffer<C3AttackCommandMember> source)
        {
            var result = new List<C3AttackCommandMember>();
            var ids = new HashSet<ulong>();
            var expandedSquads = new HashSet<ulong>();
            foreach (var member in source)
            {
                if (ids.Add(member.EntityId)) result.Add(member);
                if (!entitiesById.TryGetValue(member.EntityId, out Entity entity) ||
                    !EntityManager.HasComponent<C3SquadRuntime>(entity)) continue;
                ulong squad = EntityManager.GetComponentData<C3SquadRuntime>(entity).SquadId;
                if (disbandedSquads.Contains(squad) || !expandedSquads.Add(squad) ||
                    !TryGetSquadMembers(squad, out var members)) continue;
                foreach (Entity squadMember in members)
                {
                    ulong id = EntityManager.GetComponentData<WorldEntityIdentity>(squadMember).Id.Value;
                    if (ids.Add(id)) result.Add(new C3AttackCommandMember { EntityId = id });
                }
            }
            return result;
        }

        // Fill troop vacancies near the live centre, then rebuild.
        private void FillSquads(C3ScheduledAttackCommand command,
            DynamicBuffer<C3AttackCommandMember> source)
        {
            fillingSquads.Clear();
            foreach (var selected in source)
            {
                if (!entitiesById.TryGetValue(selected.EntityId, out Entity entity) ||
                    !EntityManager.HasComponent<C3SquadRuntime>(entity)) continue;
                var squad = EntityManager.GetComponentData<C3SquadRuntime>(entity);
                if (squad.SquadId == 0 || disbandedSquads.Contains(squad.SquadId) || !fillingSquads.Add(squad.SquadId) ||
                    !TryGetSquadMembers(squad.SquadId, out var members) ||
                    !formations.TryGet(squad.FormationDefinitionId, out var formation)) continue;
                uint owner = EntityManager.GetComponentData<WorldEntityOwner>(entity).SlotId.Value;
                if (owner != command.PlayerSlot) continue;
                Entity troop = Entity.Null;
                int needed = formation.UnitCount;
                foreach (Entity member in members)
                    if (EntityManager.GetComponentData<C3SquadRuntime>(member).SlotIndex < formation.UnitCount)
                    {
                        if (troop == Entity.Null) troop = member;
                        needed--;
                    }
                if (troop == Entity.Null) continue;
                var troopType = C3WorldCatalogAccess.IdOf(EntityManager, troop);
                if (needed <= 0) continue;
                SquadPose(members, out float2 center, out float2 direction);
                var unitIndex = World.GetExistingSystemManaged<C3UnitSpatialIndexSystem>();
                unitIndex.Refresh();
                squadCandidates.Clear();
                unitIndex.Index.CollectCircle(center, OfficerSearchRadius, squadCandidates);
                List<Entity> additions = recruitedSquadUnits;
                additions.Clear();
                // Guarding troops are left at their posts when refilling a squad.
                foreach (Entity candidate in squadCandidates)
                    if (!recruitedThisTick.Contains(candidate) && EntityManager.HasComponent<C3SquadRuntime>(candidate) &&
                        EntityManager.GetComponentData<C3SquadRuntime>(candidate).SquadId == 0 &&
                        EntityManager.GetComponentData<C3LifeState>(candidate).IsAlive &&
                        !IsGuarding(candidate) &&
                        EntityManager.GetComponentData<WorldEntityOwner>(candidate).SlotId.Value == owner &&
                        C3WorldCatalogAccess.IdOf(EntityManager, candidate).Equals(troopType) &&
                        math.distancesq(EntityManager.GetComponentData<LocalTransform>(candidate).Position.xz, center) <=
                            OfficerSearchRadius * OfficerSearchRadius)
                        additions.Add(candidate);
                additions.Sort((left, right) =>
                {
                    int distance = math.distancesq(EntityManager.GetComponentData<LocalTransform>(left).Position.xz, center)
                        .CompareTo(math.distancesq(EntityManager.GetComponentData<LocalTransform>(right).Position.xz, center));
                    return distance != 0 ? distance : EntityManager.GetComponentData<WorldEntityIdentity>(left).Id.Value
                        .CompareTo(EntityManager.GetComponentData<WorldEntityIdentity>(right).Id.Value);
                });
                if (additions.Count == 0) continue;
                if (additions.Count > needed) additions.RemoveRange(needed, additions.Count - needed);
                squadRecipients.Clear();
                foreach (Entity member in members)
                    squadRecipients.Add(new C3FormationMoveMember
                        { EntityId = EntityManager.GetComponentData<WorldEntityIdentity>(member).Id.Value });
                foreach (Entity member in additions)
                    squadRecipients.Add(new C3FormationMoveMember
                        { EntityId = EntityManager.GetComponentData<WorldEntityIdentity>(member).Id.Value });
                var move = new C3ScheduledFormationMoveCommand
                {
                    PlayerSlot = owner, FormationDefinitionId = formation.Id, TargetPosition = center,
                    TargetDirection = direction, QueueMode = C3OrderQueueMode.Replace
                };
                if (!TryBuildAuthoritativePlan(move, squadRecipients, out var plan, fillingSquad: true)) continue;
                ApplyFormationPlan(plan, owner, squad.SquadId, C3OrderQueueMode.Replace, false, false, formation.Id, resetSquadBonuses: true);
                // A squad that had lost over half its men counts toward its
                // owner's achievements.
                if (additions.Count > formation.UnitCount / 2)
                    C3AchievementFactSystem.Report(World, owner, new C3AchievementFact(C3AchievementFactKind.SquadRefilled));
                recruitedThisTick.UnionWith(additions);
                members.AddRange(additions);
            }
        }

        private bool IsGuarding(Entity entity)
        {
            if (!EntityManager.HasBuffer<C3UnitOrder>(entity)) return false;
            DynamicBuffer<C3UnitOrder> orders = EntityManager.GetBuffer<C3UnitOrder>(entity, true);
            for (int index = 0; index < orders.Length; index++)
                if (orders[index].Kind == C3UnitOrderKind.Guard) return true;
            return false;
        }

        // The mean position and the mean facing of the live members.
        private void SquadPose(List<Entity> members, out float2 center, out float2 direction)
        {
            center = default;
            direction = default;
            foreach (Entity member in members)
            {
                var pose = EntityManager.GetComponentData<LocalTransform>(member);
                center += pose.Position.xz;
                direction += math.mul(pose.Rotation, new float3(0, 0, 1)).xz;
            }
            center /= members.Count;
            direction = math.normalizesafe(direction, new float2(0, 1));
        }

        // The squad as the original's rotating group formation reads it: the
        // position and facing its last move order left, queued or not, and
        // its middle unless the move centres on the first row. A squad no
        // order has placed yet stands where it is.
        private C3MoveGroup SquadGroup(List<Entity> members, bool centerOnFirstRow)
        {
            C3SquadRuntime squad = EntityManager.GetComponentData<C3SquadRuntime>(members[0]);
            SquadPose(members, out float2 position, out float2 facing);
            if (math.lengthsq(squad.GroupFacing) == 0)
                return new C3MoveGroup { Squad = true, Position = position, Facing = math.normalizesafe(squad.Facing, facing) };
            return new C3MoveGroup
            {
                Squad = true, Facing = squad.GroupFacing,
                Position = squad.GroupCenter + (centerOnFirstRow ? squad.GroupFacing * squad.GroupFrontRow : float2.zero)
            };
        }

        // Loose units drop their orders where they stand; a squad re-forms at
        // its live centre and facing. Stopping keeps stand-ground.
        private void StopUnits(C3ScheduledAttackCommand command,
            DynamicBuffer<C3AttackCommandMember> source)
        {
            var members = ExpandSquadAttackMembers(source);
            foreach (var member in members)
                if (!entitiesById.TryGetValue(member.EntityId, out Entity entity) ||
                    !EntityManager.HasComponent<WorldEntityOwner>(entity) ||
                    EntityManager.GetComponentData<WorldEntityOwner>(entity).SlotId.Value != command.PlayerSlot)
                    return;
            var stopped = new HashSet<ulong>();
            foreach (var member in members)
            {
                Entity entity = entitiesById[member.EntityId];
                World.GetExistingSystemManaged<C3TransportSystem>()?.CastOff(entity);
                ulong squadId = EntityManager.HasComponent<C3SquadRuntime>(entity)
                    ? EntityManager.GetComponentData<C3SquadRuntime>(entity).SquadId : 0;
                if (squadId == 0 || disbandedSquads.Contains(squadId) ||
                    !TryGetSquadMembers(squadId, out var squad))
                {
                    // A building other than a tower ignores stop.
                    C3OrderCommands.Stop(EntityManager, entity);
                    continue;
                }
                if (!stopped.Add(squadId)) continue;
                SquadPose(squad, out float2 center, out float2 direction);
                var move = new C3ScheduledFormationMoveCommand
                {
                    PlayerSlot = command.PlayerSlot, TargetPosition = center, TargetDirection = direction,
                    QueueMode = C3OrderQueueMode.Replace,
                    FormationDefinitionId = EntityManager.GetComponentData<C3SquadRuntime>(entity).FormationDefinitionId
                };
                var recipients = squad.Select(squadMember => new C3FormationMoveMember
                    { EntityId = EntityManager.GetComponentData<WorldEntityIdentity>(squadMember).Id.Value }).ToList();
                if (TryBuildAuthoritativePlan(move, recipients, out var plan))
                    ApplyFormationPlan(plan, command.PlayerSlot, squadId, C3OrderQueueMode.Replace, false, false,
                        move.FormationDefinitionId, releaseHold: false);
                else
                    foreach (Entity squadMember in squad)
                        C3OrderCommands.Stop(EntityManager, squadMember);
            }
        }

        // Answers with the members it set loose.
        private C3AuthorityCommandOutcome DisbandSquads(C3ScheduledAttackCommand command,
            DynamicBuffer<C3AttackCommandMember> source)
        {
            var members = ExpandSquadAttackMembers(source);
            foreach (var member in members)
                if (!entitiesById.TryGetValue(member.EntityId, out Entity entity) ||
                    !EntityManager.HasBuffer<C3SquadRequest>(entity) ||
                    EntityManager.GetComponentData<WorldEntityOwner>(entity).SlotId.Value != command.PlayerSlot)
                    return C3AuthorityCommandOutcome.Squad(0, C3SquadCreationResult.NotDisbanded);
            foreach (var member in members)
            {
                Entity entity = entitiesById[member.EntityId];
                // Preserve A4 command order when movement and disband arrive in the same tick.
                disbandedSquads.Add(EntityManager.GetComponentData<C3SquadRuntime>(entity).SquadId);
                // A squad formed earlier this tick lets its members go for a
                // create after this disband.
                recruitedThisTick.Remove(entity);
                EntityManager.GetBuffer<C3OrderRequest>(entity).Add(
                    new C3OrderRequest { Kind = C3OrderRequestKind.DisbandSquad });
            }
            var loose = new ulong[members.Count];
            for (int index = 0; index < loose.Length; index++) loose[index] = members[index].EntityId;
            return C3AuthorityCommandOutcome.Squad(0, C3SquadCreationResult.Disbanded, 0, loose);
        }

        // A group patrol assigns each eligible loose unit its own offset slot
        // around the target (a single line when every member is artillery, a
        // rotated loose grid otherwise) so the group shuttles between its
        // spread origin and spread destination instead of clumping on one point.
        private void ExecutePatrol(C3ScheduledFormationMoveCommand command,
            DynamicBuffer<C3FormationMoveMember> source)
        {
            if (!SystemAPI.TryGetSingleton(out C3MatchRuleSet rules) || !rules.Rules.Patrol) return;
            if (source.Length == 0 || !math.all(math.isfinite(command.TargetPosition)))
                return;

            bool hasCatalog = definitionCatalogs.CalculateEntityCount() == 1 &&
                definitionCatalogs.GetSingleton<C3NationUnitCatalogReference>().Blob.IsCreated;
            C3NationUnitCatalogReference catalog = hasCatalog
                ? definitionCatalogs.GetSingleton<C3NationUnitCatalogReference>()
                : default;

            var byTraversal = new Dictionary<C3NavigationTraversalKind, List<Entity>>();
            foreach (var member in source)
            {
                if (!entitiesById.TryGetValue(member.EntityId, out Entity entity) ||
                    !EntityManager.HasComponent<WorldEntityOwner>(entity) ||
                    EntityManager.GetComponentData<WorldEntityOwner>(entity).SlotId.Value != command.PlayerSlot ||
                    !IsPatrolEligible(entity, hasCatalog, catalog))
                    continue;
                C3NavigationTraversalKind kind = EntityManager.HasComponent<C3UnitNavigationTraversal>(entity)
                    ? EntityManager.GetComponentData<C3UnitNavigationTraversal>(entity).Kind
                    : C3NavigationTraversalKind.Land;
                if (!byTraversal.TryGetValue(kind, out List<Entity>? group))
                    byTraversal.Add(kind, group = new List<Entity>());
                group.Add(entity);
            }

            if (byTraversal.Count == 0)
                return;

            bool hasNavMap = navigationMaps.CalculateEntityCount() == 1 &&
                navigationMaps.GetSingleton<C3NavigationMap>().Blob.IsCreated;
            C3NavigationMap navMap = hasNavMap ? navigationMaps.GetSingleton<C3NavigationMap>() : default;
            C3NavigationObstacleSystem? obstacles = hasNavMap
                ? World.GetExistingSystemManaged<C3NavigationObstacleSystem>()
                : null;
            C3NavigationTopologySnapshot topology = default;
            bool hasTopology = hasNavMap && obstacles != null &&
                C3NavigationTopologyQueries.TryGetSnapshot(EntityManager, out topology);

            foreach (var pair in byTraversal)
            {
                List<Entity> group = pair.Value;
                float2 sum = float2.zero;
                float2 keptFacing = new(0, 1);
                bool allArtillery = hasCatalog;
                memberSnapshots.Clear();
                for (int i = 0; i < group.Count; i++)
                {
                    Entity entity = group[i];
                    LocalTransform transform = EntityManager.GetComponentData<LocalTransform>(entity);
                    if (i == 0) keptFacing = C3UnitKinematics.Facing(transform.Rotation, keptFacing);
                    sum += transform.Position.xz;

                    float radius = 0.25f;
                    if (hasCatalog && EntityManager.HasComponent<C3NationUnitIndex>(entity))
                    {
                        C3NationUnitIndex defIndex = EntityManager.GetComponentData<C3NationUnitIndex>(entity);
                        if (defIndex.IsResolved && defIndex.BlobArrayIndex < catalog.Blob.Value.NationUnits.Length)
                        {
                            ref C3GameplayDefinitionBlob definition =
                                ref catalog.Blob.Value.DefinitionAt(defIndex.BlobArrayIndex);
                            radius = definition.FormationRadiusTiles;
                            if ((definition.Capabilities & C3GameplayCapabilityFlags.Artillery) == 0)
                                allArtillery = false;
                        }
                        else allArtillery = false;
                    }
                    else allArtillery = false;

                    ulong id = EntityManager.GetComponentData<WorldEntityIdentity>(entity).Id.Value;
                    memberSnapshots.Add(new C3FormationMemberSnapshot(id, transform.Position.xz, radius));
                }

                float2 centroid = sum / group.Count;
                float2 away = command.TargetPosition - centroid;
                float2 direction = math.lengthsq(away) > 0.25f ? math.normalize(away) : keptFacing;

                float2 center = command.TargetPosition;
                C3NavigationTraversalProfile profile = C3NavigationTraversalProfileResolver.Resolve(pair.Key);
                if (hasTopology && C3NavigationTargetResolution.TryResolveFormationCenter(
                        navMap.Blob, topology, obstacles!.DynamicTags, command.TargetPosition, profile,
                        out float2 resolved))
                {
                    center = resolved;
                }

                if (!C3FormationPlanner.TryBuild(memberSnapshots, center, direction, out C3FormationPlan plan,
                        centerOnFirstRow: false, linear: allArtillery))
                    continue;

                float2[] destinations = plan.Destinations;
                if (hasNavMap && obstacles != null && destinations.Length > 1)
                {
                    ref C3NavigationMapBlob map = ref navMap.Blob.Value;
                    bool[] valid = new bool[destinations.Length];
                    for (int index = 0; index < destinations.Length; index++)
                        valid[index] = C3NavigationTargetResolution.TryResolve(
                            ref map, obstacles.DynamicTags, destinations[index], profile, out _);
                    int donor = -1;
                    for (int index = 0; index < destinations.Length; index++)
                    {
                        if (valid[index]) continue;
                        for (int step = 1; step <= destinations.Length; step++)
                        {
                            int candidate = (donor + step) % destinations.Length;
                            if (!valid[candidate]) continue;
                            destinations[index] = destinations[candidate];
                            donor = candidate;
                            break;
                        }
                    }
                }

                for (int index = 0; index < plan.EntityIds.Length; index++)
                {
                    int cell = plan.OccupiedCells[index];
                    Entity entity = group[plan.CellMembers[cell]];
                    if (C3OrderCommands.Patrol(EntityManager, entity,
                            EntityManager.GetComponentData<LocalTransform>(entity).Position.xz,
                            destinations[index], command.PlayerSlot, command.QueueMode) != C3UnitCommandResult.Applied)
                        continue;
                    if (!EntityManager.HasBuffer<C3CombatStateRequest>(entity)) continue;
                    EntityManager.GetBuffer<C3CombatStateRequest>(entity).Add(new C3CombatStateRequest
                        { Kind = C3CombatStateRequestKind.ReleaseHold });
                    EntityManager.GetBuffer<C3CombatStateRequest>(entity).Add(new C3CombatStateRequest
                        { Kind = C3CombatStateRequestKind.EnableAttack });
                }
            }
        }

        private bool IsPatrolEligible(Entity entity, bool hasCatalog, C3NationUnitCatalogReference catalog)
        {
            if (!C3OrderCommands.CanReceiveOrders(EntityManager, entity) ||
                EntityManager.HasComponent<C3StaticAttacker>(entity) ||
                EntityManager.HasComponent<C3Transport>(entity))
                return false;
            if (EntityManager.HasComponent<C3LifeState>(entity) &&
                !EntityManager.GetComponentData<C3LifeState>(entity).IsAlive)
                return false;
            if (EntityManager.HasComponent<C3SquadRuntime>(entity))
            {
                C3SquadRuntime squad = EntityManager.GetComponentData<C3SquadRuntime>(entity);
                if (squad.SquadId != 0 && squad.FormationDefinitionId > 0) return false;
            }
            if (hasCatalog && EntityManager.HasComponent<C3NationUnitIndex>(entity))
            {
                C3NationUnitIndex index = EntityManager.GetComponentData<C3NationUnitIndex>(entity);
                if (index.IsResolved && index.BlobArrayIndex < catalog.Blob.Value.NationUnits.Length &&
                    !C3Patrol.Allowed(ref catalog.Blob.Value.DefinitionAt(index.BlobArrayIndex)))
                    return false;
            }
            return true;
        }

        private void ExecuteFormationMove(C3ScheduledFormationMoveCommand command,
            DynamicBuffer<C3FormationMoveMember> source, ulong sequence)
        {
            if (command.Patrol)
            {
                ExecutePatrol(command, source);
                return;
            }
            // An order without a facing faces from the units to the point, as
            // a click does. Closer than the click's block radius, where a click
            // gives no order, the units keep the first one's facing.
            if (math.lengthsq(command.TargetDirection) <= 0.000001f)
            {
                float2 sum = float2.zero;
                int count = 0;
                float2 kept = new(0, 1);
                foreach (var member in source)
                {
                    if (!entitiesById.TryGetValue(member.EntityId, out Entity entity)) continue;
                    LocalTransform transform = EntityManager.GetComponentData<LocalTransform>(entity);
                    if (count++ == 0) kept = C3UnitKinematics.Facing(transform.Rotation, kept);
                    sum += transform.Position.xz;
                }
                if (count == 0) return;
                float2 away = command.TargetPosition - sum / count;
                command.TargetDirection = math.lengthsq(away) > 0.25f ? math.normalize(away) : kept;
            }
            // Every ship moves as its own group, as the original's one-ship
            // squads do.
            var groups = new Dictionary<(ulong Squad, ulong Ship), List<C3FormationMoveMember>>();
            // Lookups, not EntityManager calls: a selection runs to thousands.
            ComponentLookup<C3SquadRuntime> squadRuntimes = GetComponentLookup<C3SquadRuntime>(true);
            ComponentLookup<C3Ship> ships = GetComponentLookup<C3Ship>(true);
            foreach (var member in source)
            {
                bool found = entitiesById.TryGetValue(member.EntityId, out Entity entity);
                ulong squad = found && squadRuntimes.TryGetComponent(entity, out C3SquadRuntime runtime)
                    ? runtime.SquadId : 0;
                if (disbandedSquads.Contains(squad) || !TryGetSquadMembers(squad, out _)) squad = 0;
                var key = (squad, squad == 0 && found && ships.HasComponent(entity) ? member.EntityId : 0UL);
                if (squad != 0 && groups.ContainsKey(key)) continue;
                if (!groups.TryGetValue(key, out var group))
                    groups.Add(key, group = new List<C3FormationMoveMember>());
                if (squad != 0 && TryGetSquadMembers(squad, out var members))
                    foreach (Entity squadMember in members)
                        group.Add(new C3FormationMoveMember { EntityId = EntityManager.GetComponentData<WorldEntityIdentity>(squadMember).Id.Value });
                else
                    group.Add(member);
            }
            // The original sets the water brush for a selection on water.
            bool water = groups.Values.All(group => entitiesById.TryGetValue(group[0].EntityId, out Entity first) &&
                EntityManager.HasComponent<C3Ship>(first));
            var moves = new List<C3ScheduledFormationMoveCommand>(groups.Count);
            var layout = new C3MoveGroup[groups.Count];
            foreach (var pair in groups)
            {
                var move = command;
                ref C3MoveGroup group = ref layout[moves.Count];
                if (pair.Key.Squad != 0)
                {
                    TryGetSquadMembers(pair.Key.Squad, out var members);
                    C3SquadRuntime squad = EntityManager.GetComponentData<C3SquadRuntime>(members[0]);
                    if (move.FormationDefinitionId == 0)
                        move.FormationDefinitionId = squad.FormationDefinitionId;
                    group = SquadGroup(members, command.CenterOnFirstRow);
                }
                else if (pair.Key.Ship != 0)
                {
                    SquadPose(new List<Entity> { entitiesById[pair.Key.Ship] }, out group.Position, out group.Facing);
                    group.Squad = true;
                }
                else
                {
                    // The player's selection group stands for the loose units:
                    // at the origin facing +X before any move.
                    group.Position = command.LoosePosition;
                    group.Facing = math.normalizesafe(command.LooseFacing, new float2(1, 0));
                }
                // The lines layout needs each group's grid before it places any.
                if (groups.Count > 1 && !command.OnPoint &&
                    TryBuildAuthoritativePlan(move, pair.Value, out var extent))
                {
                    // A one-ship group spaces its cell at 0.8 of the planner's.
                    float spacing = pair.Key.Ship != 0 ? extent.Spacing * 0.8f : extent.Spacing;
                    group.Width = extent.Columns * spacing;
                    group.Depth = extent.Rows * spacing;
                    group.Front = command.CenterOnFirstRow ? spacing * 0.5f : group.Depth * 0.5f;
                }
                moves.Add(move);
            }
            C3RuleCatalog moveRules = C3WorldCatalogAccess.Get(EntityManager).Rules;
            C3FormationPlanner.LayoutGroups(layout, command.TargetPosition, command.TargetDirection,
                water ? moveRules.WaterMoveBrush : moveRules.LandMoveBrush, command.KeepFacing);
            int groupIndex = 0;
            foreach (var pair in groups)
            {
                var move = moves[groupIndex];
                C3MoveGroup placed = layout[groupIndex++];
                // A minimap order gives a squad the facing of its last map
                // order, angle 0 before any.
                if (command.OnPoint && pair.Key.Squad != 0)
                {
                    float2 last = EntityManager.GetComponentData<C3SquadRuntime>(squadMembersById[pair.Key.Squad]![0]).GroupFacing;
                    move.TargetDirection = math.lengthsq(last) > 0 ? last : new float2(0, 1);
                }
                // A minimap order sends each group to the point itself.
                else if (!command.OnPoint)
                {
                    move.TargetPosition = placed.Target;
                    move.TargetDirection = placed.Direction;
                }
                if (TryBuildAuthoritativePlan(move, pair.Value, out var plan))
                {
                    ApplyFormationPlan(plan, move.PlayerSlot, sequence, move.QueueMode,
                        move.AttackMove, move.AttackPoint, move.FormationDefinitionId, resetSquadBonuses: command.FormationDefinitionId > 0,
                        requestedTarget: move.TargetPosition);
                    ExecutedMoveCommandCount.Value++;
                    AppliedMoveCommandCount.Value += memberEntities.Count;
                }
                else InvalidMoveRecipientCount.Value++;
            }
        }

        private bool TryBuildSquadPlan(int definitionId, float2 center, float2 direction,
            out C3FormationPlan plan, bool creatingSquad, bool fillingSquad, bool centerOnFirstRow)
        {
            plan = default;
            squadSlotIndices.Clear();
            if (definitionId == -1)
            {
                C3SquadRuntime first = EntityManager.GetComponentData<C3SquadRuntime>(validatedFormationMembers[0]);
                if (first.SquadId == 0 || validatedFormationMembers.Any(member =>
                    EntityManager.GetComponentData<C3SquadRuntime>(member).SquadId != first.SquadId)) return false;
                int customCount = validatedFormationMembers.Count;
                int width = (int)math.ceil(math.sqrt(customCount));
                int height = (int)math.ceil((float)customCount / width);
                bool rebuild = width < first.GridWidth || first.GridWidth == 0;
                if (!rebuild) { width = first.GridWidth; height = first.GridHeight; }
                float2 facing = first.Facing;
                float customRadius = 0;
                foreach (var snapshot in memberSnapshots) customRadius = math.max(customRadius, snapshot.RadiusTiles);
                bool reflect = math.dot(facing, direction) < 0;
                var ordered = rebuild ? validatedFormationMembers.OrderByDescending(member =>
                    math.dot(EntityManager.GetComponentData<LocalTransform>(member).Position.xz, direction)).ToArray()
                    : validatedFormationMembers.ToArray();
                if (rebuild)
                    for (int row = 0; row < height; row++)
                        Array.Sort(ordered, row * width, Math.Min(width, customCount - row * width),
                            Comparer<Entity>.Create((left, right) =>
                                math.dot(EntityManager.GetComponentData<LocalTransform>(left).Position.xz, new float2(direction.y, -direction.x))
                                    .CompareTo(math.dot(EntityManager.GetComponentData<LocalTransform>(right).Position.xz, new float2(direction.y, -direction.x)))));
                memberEntities.Clear();
                memberEntities.AddRange(ordered);
                ulong[] customIds = new ulong[customCount];
                float2[] customDestinations = new float2[customCount];
                int[] customCells = new int[customCount];
                int[] customCellMembers = new int[width * height];
                Array.Fill(customCellMembers, -1);
                float customSpacing = customRadius * 4f * 0.8f;
                float2 customSide = new(direction.y, -direction.x);
                for (int i = 0; i < customCount; i++)
                {
                    int slot = rebuild ? i : EntityManager.GetComponentData<C3SquadRuntime>(ordered[i]).SlotIndex;
                    if (!rebuild && reflect) slot = width * height - 1 - slot;
                    squadSlotIndices.Add(slot);
                    customIds[i] = EntityManager.GetComponentData<WorldEntityIdentity>(ordered[i]).Id.Value;
                    customCells[i] = slot;
                    customCellMembers[slot] = i;
                    customDestinations[i] = center + customSide * ((slot % width - (width - 1) * 0.5f) * customSpacing)
                        + direction * ((centerOnFirstRow ? -slot / width : (height - 1) * 0.5f - slot / width) * customSpacing);
                }
                plan = new C3FormationPlan(center, direction, customSpacing, customIds, customDestinations, customCells, customCellMembers, width, height, centerOnFirstRow);
                return true;
            }
            if (formations == null || !formations.TryGet(definitionId, out var definition))
                return false;
            if (validatedFormationMembers.Any(member => !EntityManager.GetComponentData<C3LifeState>(member).IsAlive))
                return false;

            C3SquadRuntime existing = EntityManager.GetComponentData<C3SquadRuntime>(validatedFormationMembers[0]);
            bool continuing = existing.SquadId != 0 && !disbandedSquads.Contains(existing.SquadId) &&
                validatedFormationMembers.All(member => EntityManager.GetComponentData<C3SquadRuntime>(member)
                    .SquadId == existing.SquadId || fillingSquad && EntityManager.GetComponentData<C3SquadRuntime>(member).SquadId == 0);
            if (continuing)
            {
                continuing = TryGetSquadMembers(existing.SquadId, out var members) &&
                    (members.Count == validatedFormationMembers.Count || fillingSquad && members.All(validatedFormationMembers.Contains));
            }
            if (continuing && existing.FormationDefinitionId != definitionId &&
                (!formations.TryGet(existing.FormationDefinitionId, out var previousDefinition) ||
                 previousDefinition.UnitCount != definition.UnitCount ||
                 previousDefinition.OfficerCount != definition.OfficerCount)) return false;
            if (!continuing && !creatingSquad) return false;

            // Country profiles name the eligible troops and both leaders. A
            // mixed selection cannot acquire a formation bonus by its size alone.
            C3FormationRecruitment recruitment = null;
            foreach (C3FormationRecruitment candidate in formations.Recruitments)
            {
                if (!candidate.FormationIds.Contains(definitionId))
                    continue;
                int officers = 0;
                int drummers = 0;
                int troops = 0;
                bool hasLeaders = candidate.HasSeparateLeaders && definition.OfficerCount != 0;
                string troopSid = null;
                uint owner = 0;
                bool valid = true;
                foreach (Entity member in validatedFormationMembers)
                {
                    var id = C3WorldCatalogAccess.IdOf(EntityManager, member);
                    uint memberOwner = EntityManager.GetComponentData<WorldEntityOwner>(member).SlotId.Value;
                    if (owner == 0) owner = memberOwner;
                    if (memberOwner != owner || id.NationSid.ToString() != candidate.NationSid)
                    {
                        valid = false;
                        break;
                    }
                    string sid = id.ObjectSid.ToString();
                    if (hasLeaders && sid == candidate.OfficerSid)
                        officers++;
                    else if (hasLeaders && sid == candidate.DrummerSid)
                        drummers++;
                    else if (candidate.UnitSids.Contains(sid) && (troopSid == null || troopSid == sid))
                    {
                        troopSid = sid;
                        troops++;
                    }
                    else
                    {
                        valid = false;
                        break;
                    }
                }
                if (valid && (continuing
                    ? troops <= definition.UnitCount && officers <= 1 && drummers <= 1
                    : troops == definition.UnitCount &&
                      (hasLeaders ? officers == 1 && drummers == 1 : officers + drummers == 0)))
                {
                    recruitment = candidate;
                    break;
                }
            }
            bool reshaping = continuing && (fillingSquad || existing.FormationDefinitionId != definitionId);
            if ((!continuing || reshaping) && recruitment == null)
                return false;

            List<Entity> troopsInOrder = new();
            Entity officer = Entity.Null;
            Entity drummer = Entity.Null;
            float radius = 0f;
            for (int index = 0; index < validatedFormationMembers.Count; index++)
            {
                Entity member = validatedFormationMembers[index];
                string sid = C3WorldCatalogAccess.IdOf(EntityManager, member).ObjectSid.ToString();
                if ((!continuing || reshaping) && recruitment.HasSeparateLeaders && definition.OfficerCount != 0 && sid == recruitment.OfficerSid) officer = member;
                else if ((!continuing || reshaping) && recruitment.HasSeparateLeaders && definition.OfficerCount != 0 && sid == recruitment.DrummerSid) drummer = member;
                else troopsInOrder.Add(member);
                radius = math.max(radius, memberSnapshots[index].RadiusTiles);
            }
            troopsInOrder.Sort((left, right) => EntityManager.GetComponentData<WorldEntityIdentity>(left)
                .Id.Value.CompareTo(EntityManager.GetComponentData<WorldEntityIdentity>(right).Id.Value));
            memberEntities.Clear();
            memberEntities.AddRange(troopsInOrder);
            if (officer != Entity.Null) memberEntities.Add(officer);
            if (drummer != Entity.Null) memberEntities.Add(drummer);
            for (int index = 0; index < memberEntities.Count; index++)
                squadSlotIndices.Add(fillingSquad
                    ? index < troopsInOrder.Count ? index : definition.UnitCount + index - troopsInOrder.Count
                    : continuing
                    ? EntityManager.GetComponentData<C3SquadRuntime>(memberEntities[index]).SlotIndex
                    : index);
            if (continuing)
            {
                // The original compares the previous grid direction, not members'
                // transient walking rotations.
                bool reflect = math.dot(existing.Facing, direction) < 0;
                var troopSlots = definition.Slots.Where(slot => !slot.IsOfficer).ToArray();
                // A member takes its slot from its order as the order starts,
                // so members of a squad on different queued moves can share
                // one: the squad rebuilds its grid then.
                var heldSlots = squadSlotIndices.Where(slot => slot < definition.UnitCount).ToArray();
                bool rebuild = reshaping || definition.Symmetry == 0 || heldSlots.Distinct().Count() != heldSlots.Length;
                if (rebuild)
                {
                    // Full rebuild: sort depth, then each row along its lateral axis.
                    var troops = Enumerable.Range(0, memberEntities.Count)
                        .Where(index => squadSlotIndices[index] < definition.UnitCount)
                        .OrderByDescending(index => math.dot(EntityManager.GetComponentData<LocalTransform>(memberEntities[index]).Position.xz, direction))
                        .ToList();
                    int cursor = 0;
                    foreach (var row in troopSlots.Select((slot, index) => (slot, index)).GroupBy(item => item.slot.Row))
                    {
                        var indices = troops.Skip(cursor).Take(row.Count())
                            .OrderBy(index => math.dot(EntityManager.GetComponentData<LocalTransform>(memberEntities[index]).Position.xz,
                                new float2(direction.y, -direction.x))).ToArray();
                        int offset = 0;
                        foreach (var cell in row)
                        {
                            if (offset >= indices.Length) break;
                            squadSlotIndices[indices[offset++]] = cell.index;
                        }
                        cursor += indices.Length;
                    }
                }
                else
                {
                    // Take donors from the last occupied row, as the original does.
                    var occupied = new Dictionary<int, int>();
                    for (int i = 0; i < squadSlotIndices.Count; i++)
                        if (squadSlotIndices[i] < definition.UnitCount) occupied.Add(squadSlotIndices[i], i);
                    int donorRow = occupied.Count == 0 ? -1 : occupied.Keys.Max(index => troopSlots[index].Row);
                    var last = occupied.Keys.Where(index => troopSlots[index].Row == donorRow).ToArray();
                    bool fromLeft = last.Length != 0 && last.Min(index => troopSlots[index].Column) >
                        definition.Width - 1 - last.Max(index => troopSlots[index].Column);
                    foreach (var cell in troopSlots.Select((slot, index) => (slot, index)))
                    {
                        if (occupied.ContainsKey(cell.index) || occupied.Count == 0) continue;
                        int lastRow = occupied.Keys.Max(index => troopSlots[index].Row);
                        var back = occupied.Keys.Where(index => troopSlots[index].Row == lastRow).ToArray();
                        if (lastRow != donorRow)
                        {
                            donorRow = lastRow;
                            fromLeft = false;
                        }
                        int donor = fromLeft
                            ? back.OrderBy(index => troopSlots[index].Column).First()
                            : back.OrderByDescending(index => troopSlots[index].Column).First();
                        if (cell.slot.Row > lastRow || cell.slot.Row == lastRow &&
                            (cell.slot.Column - troopSlots[donor].Column) * (fromLeft ? 1 : -1) <= 0) break;
                        int member = occupied[donor];
                        occupied.Remove(donor);
                        occupied.Add(cell.index, member);
                        squadSlotIndices[member] = cell.index;
                    }
                }
                if (!rebuild && reflect)
                {
                    // Symmetric masks reverse occupied row order into the opposite column.
                    for (int i = 0; i < squadSlotIndices.Count; i++)
                    {
                        int slotIndex = squadSlotIndices[i];
                        if (slotIndex >= definition.UnitCount) continue;
                        var slot = troopSlots[slotIndex];
                        var column = Enumerable.Range(0, troopSlots.Length)
                            .Where(index => troopSlots[index].Column == slot.Column).ToArray();
                        var opposite = Enumerable.Range(0, troopSlots.Length)
                            .Where(index => troopSlots[index].Column == definition.Width - 1 - slot.Column).ToArray();
                        squadSlotIndices[i] = opposite[column.Length - 1 - Array.IndexOf(column, slotIndex)];
                    }
                }
                // This is a turn-time slot swap, not a leader-death/disband rule.
                if (reflect && squadSlotIndices.Contains(definition.UnitCount) &&
                    squadSlotIndices.Contains(definition.UnitCount + 1))
                    for (int i = 0; i < squadSlotIndices.Count; i++)
                        if (squadSlotIndices[i] >= definition.UnitCount)
                            squadSlotIndices[i] = definition.UnitCount * 2 + 1 - squadSlotIndices[i];
            }
            int count = memberEntities.Count;
            ulong[] ids = new ulong[count];
            float2[] destinations = new float2[count];
            int[] cells = new int[count];
            int[] cellMembers = new int[definition.Width * definition.Height];
            Array.Fill(cellMembers, -1);
            // The original compresses squad spacing to 0.8 of ordinary spacing.
            // Cell coordinates are formation-local, with columns along Unity's
            // right vector and rows against its forward. Every move rebuilds
            // clean cells by slot, discarding where members settled.
            float spacing = radius * 4f * 0.8f;
            float2 side = new(direction.y, -direction.x);
            int troopIndex = 0;
            int leaderIndex = definition.UnitCount;
            foreach (C3FormationSlot slot in definition.Slots)
            {
                int slotIndex = slot.IsOfficer ? leaderIndex++ : troopIndex++;
                int index = squadSlotIndices.IndexOf(slotIndex);
                if (index < 0) continue;
                ids[index] = EntityManager.GetComponentData<WorldEntityIdentity>(memberEntities[index]).Id.Value;
                destinations[index] = center + side * ((slot.Column - (definition.Width - 1) * 0.5f) * spacing)
                    + direction * ((centerOnFirstRow ? -slot.Row : (definition.Height - 1) * 0.5f - slot.Row) * spacing);
                cells[index] = slot.Row * definition.Width + slot.Column;
                cellMembers[cells[index]] = index;
            }
            plan = new C3FormationPlan(center, direction, spacing, ids, destinations, cells,
                cellMembers, definition.Width, definition.Height, centerOnFirstRow);
            return true;
        }
    }
}
