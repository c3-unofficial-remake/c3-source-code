// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Gameplay;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3World
{
    // The server end of the debug packets, one per server session. Silent
    // unless enabled (the headless host enables it with -c3-debug or in
    // development builds), and it answers joined connections only.
    public sealed class C3DebugServer : IDisposable
    {
        private readonly C3ServerSession session;
        private readonly C3NetworkTransportSystem transport;

        private C3DebugServer(C3ServerSession session, C3NetworkTransportSystem transport)
        {
            this.session = session;
            this.transport = transport;
        }

        // Answers debug pose queries from here.
        internal static C3DebugServer Start(C3ServerSession session, C3NetworkTransportSystem transport)
        {
            var started = new C3DebugServer(session, transport);
#if !C3_BUILD_PRODUCTION
            transport.Handle(C3Packets.DebugPoseQuery, started.OnPoseQuery);
#endif
            return started;
        }

        public bool Enabled { get; set; }

        // Release builds have no debug packets.
#if !C3_BUILD_PRODUCTION
        public void Dispose() => transport.Unhandle(C3Packets.DebugPoseQuery, OnPoseQuery);

        private void OnPoseQuery(int peerId, in C3DebugPoseQuery message)
        {
            if (Enabled) transport.SendOutOfBand(peerId, C3DebugPoseReplyCodec.Packet(Pose(message)));
        }
#else
        public void Dispose()
        {
        }
#endif

        private C3DebugPoseReply Pose(in C3DebugPoseQuery query)
        {
            EntityManager entities = session.World.EntityManager;
            using EntityQuery clock = entities.CreateEntityQuery(
                ComponentType.ReadOnly<C3SimulationClock>());
            ulong tick = clock.GetSingleton<C3SimulationClock>().Tick;
            var execution = session.World.GetExistingSystemManaged<C3AuthorityCommandExecutionSystem>();
            if (execution.TryGetIndexedEntity(query.EntityId, out Entity entity) &&
                entities.HasComponent<LocalTransform>(entity))
            {
                LocalTransform pose = entities.GetComponentData<LocalTransform>(entity);
                float3 forward = math.mul(pose.Rotation, new float3(0f, 0f, 1f));
                C3VisionSystem? vision = session.World.GetExistingSystemManaged<C3VisionSystem>();
                return new C3DebugPoseReply(query.Label, query.EntityId, tick, true,
                    pose.Position, math.degrees(math.atan2(forward.x, forward.z)),
                    vision?.InterestTeams(entity) ?? ulong.MaxValue);
            }

            return new C3DebugPoseReply(query.Label, query.EntityId, tick, false, float3.zero, 0f, 0);
        }
    }

    // The client end of the debug packets, one per client session.
    public sealed class C3DebugClient : IDisposable
    {
        private readonly C3NetworkTransportSystem transport;

        private C3DebugClient(C3NetworkTransportSystem transport)
        {
            this.transport = transport;
        }

        // Takes debug pose replies from here.
        internal static C3DebugClient Start(C3NetworkTransportSystem transport)
        {
            var started = new C3DebugClient(transport);
            try
            {
                started.Begin();
                return started;
            }
            catch
            {
                started.Dispose();
                throw;
            }
        }

        private void Begin()
        {
#if !C3_BUILD_PRODUCTION
            transport.Handle(C3Packets.DebugPoseReply, OnPoseReply);
#endif
        }

        public event Action<C3DebugPoseReply>? PoseReceived;

        // Release builds send none.
        public void QueryPose(ulong entityId, string label)
        {
#if !C3_BUILD_PRODUCTION
            transport.SendOutOfBandToServer(C3DebugPoseQueryCodec.Packet(new C3DebugPoseQuery(entityId, label)));
#endif
        }

#if !C3_BUILD_PRODUCTION
        public void Dispose() => transport.Unhandle(C3Packets.DebugPoseReply, OnPoseReply);
#else
        public void Dispose()
        {
        }
#endif

        private void OnPoseReply(int peerId, in C3DebugPoseReply message) => PoseReceived?.Invoke(message);
    }
}
