// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Catalogs;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Gameplay
{

    public enum C3NavigationGoalKind : byte
    {
        Move = 1,
        AttackApproach = 2,
        AttackRetreat = 3,
        BuildApproach = 4,
        GatherApproach = 5,
        InteriorExit = 6,
        SurfaceDelivery = 7,
        ProductionExit = 8,
        GuardFollow = 9,
        Fishing = 10,
        Board = 11
    }

    public enum C3NavigationWaypointPolicy : byte
    {
        ShortcutVisible,
        PreserveAll
    }

    [C3ScriptComponent]
    public struct C3NavigationGoal : IComponentData, IEnableableComponent
    {
        public C3NavigationGoalKind Kind;
        public C3NavigationWaypointPolicy WaypointPolicy;
        public float2 Destination;
        public float2 TargetDirection;
        public uint Revision;
    }

    public struct C3NavigationGoalPathState : IComponentData
    {
        public uint Revision;
    }

    public enum C3NavigationOutcome : byte
    {
        None,
        Reached,
        Unreachable,
        Cancelled
    }

    // Completion belongs to one goal revision, not to the unit's visual activity.
    [C3ScriptComponent]
    public struct C3NavigationCompletion : IComponentData
    {
        public uint Revision;
        public C3NavigationOutcome Outcome;
    }

    // The original DoAfterProcess collide counter, for terrain: passes in
    // which blocked cells hold a walking unit that barely moves and keeps
    // its direction. C3UnitAvoidanceState counts the same against objects.
    public struct C3NavigationTerrainStall : IComponentData
    {
        public float2 PreviousPosition;
        public float2 PreviousDirection;
        public int CollideCounter;
        // Alternates the side each sidestep tries first.
        public int Sidesteps;
        // The last cells that hid a later waypoint from the unit, plus one;
        // zero is none. They only spare traces: a waypoint behind one that
        // still blocks stays hidden without a trace.
        public int4 HiddenBy;
        // The corner cut of the waypoint at CornerCursor of the path at
        // CornerRevision (C3UnitSystem); another place starts it over.
        public int CornerHalvings;
        public int CornerCursor;
        public uint CornerRevision;
    }

    public enum C3NavigationRequestKind : byte
    {
        SetGoal,
        ClearGoal,
        CompleteGoal,
        Repath
    }

    public struct C3NavigationRequest : IBufferElementData
    {
        public C3NavigationRequestKind Kind;
        public C3NavigationGoal Goal;
        public byte HasDirectWaypoint;
        public float2 DirectWaypoint;
        public C3NavigationOutcome Outcome;
    }

    public static class C3NavigationCommands
    {
        public static void SetGoal(
            EntityManager entityManager,
            Entity entity,
            C3NavigationGoal goal)
        {
            if (!entityManager.HasBuffer<C3NavigationRequest>(entity))
            {
                return;
            }

            entityManager.GetBuffer<C3NavigationRequest>(entity).Add(
                new C3NavigationRequest
                {
                    Kind = C3NavigationRequestKind.SetGoal,
                    Goal = goal
                });
        }

        public static void SetDirectGoal(
            EntityManager entityManager,
            Entity entity,
            C3NavigationGoal goal,
            float2 waypoint)
        {
            if (!entityManager.HasBuffer<C3NavigationRequest>(entity))
            {
                return;
            }

            entityManager.GetBuffer<C3NavigationRequest>(entity).Add(
                new C3NavigationRequest
                {
                    Kind = C3NavigationRequestKind.SetGoal,
                    Goal = goal,
                    HasDirectWaypoint = 1,
                    DirectWaypoint = waypoint
                });
        }

        public static void SetGoal(
            BufferLookup<C3NavigationRequest> requests,
            Entity entity,
            C3NavigationGoal goal)
        {
            if (!requests.HasBuffer(entity)) return;
            requests[entity].Add(new C3NavigationRequest
            {
                Kind = C3NavigationRequestKind.SetGoal,
                Goal = goal
            });
        }

        public static void ClearGoal(
            BufferLookup<C3NavigationRequest> requests,
            Entity entity)
        {
            if (!requests.HasBuffer(entity)) return;
            requests[entity].Add(new C3NavigationRequest
            {
                Kind = C3NavigationRequestKind.ClearGoal
            });
        }

        public static void ClearGoal(
            EntityManager entityManager,
            Entity entity)
        {
            if (!entityManager.HasBuffer<C3NavigationRequest>(entity))
            {
                return;
            }

            entityManager.GetBuffer<C3NavigationRequest>(entity).Add(
                new C3NavigationRequest
                {
                    Kind = C3NavigationRequestKind.ClearGoal
                });
        }
    }
}
