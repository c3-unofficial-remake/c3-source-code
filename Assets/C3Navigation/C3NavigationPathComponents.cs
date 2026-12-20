// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Catalogs;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Navigation
{
    public struct C3NavigationPathRequest :
        IComponentData,
        IEnableableComponent
    {
        public float2 Destination;
        // Moves on each time the request is made: a route solved for an
        // earlier one never applies, though a repath keeps the goal's
        // revision.
        public uint Sequence;
    }

    public struct C3NavigationPathQueryResult :
        IComponentData,
        IEnableableComponent
    {
        public C3NavigationStaticPathStatus Status;
        public float2 Minimum;
        public float2 Maximum;
        // The route's own, which outlives the goal that laid it while a
        // walker keeps it for a newer request.
        public C3Gameplay.C3NavigationWaypointPolicy WaypointPolicy;
        // Solved by a path batch, not authored: only such a route is kept
        // while the next one is solved.
        public bool Solved;
    }

    [C3ScriptComponent]
    public struct C3NavigationWaypointCursor : IComponentData
    {
        public int Index;
        // Every write to the waypoints bumps it, but a corner cut of the
        // waypoint the unit walks to, which replicas get as a detour:
        // replication tells a new path by it, and a repath keeps the
        // goal's revision.
        public uint PathRevision;
        // The rate is fixed by the angle when the hull reaches the endpoint.
        public float DestinationTurnSpeedRadians;
    }

    [InternalBufferCapacity(8)]
    [C3ScriptComponent]
    public struct C3NavigationWaypoint : IBufferElementData
    {
        public float2 Position;
    }
}
