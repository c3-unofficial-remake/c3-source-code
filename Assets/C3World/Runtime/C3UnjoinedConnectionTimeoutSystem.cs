// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using Unity.Collections;
using Unity.Entities;

namespace C3World
{
    // Drops a server connection that has not joined within the timeout of
    // connecting, with JoinRejected(Timeout); a pre-join connection keeps
    // its own idle timeout (C3PreJoinServerSystem). It runs in the
    // initialization group, so it also runs while the match is paused.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(InitializationSystemGroup))]
    [UpdateAfter(typeof(C3NetworkTransportSystem))]
    public partial class C3UnjoinedConnectionTimeoutSystem : SystemBase
    {
        // Covers a loaded machine preparing the presentation before it joins.
        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

        // When each unjoined connection was first seen, in Stopwatch ticks.
        private readonly Dictionary<Entity, long> firstSeen = new();
        private readonly List<Entity> gone = new();
        private EntityQuery unjoined;

        internal TimeSpan Timeout { get; set; } = DefaultTimeout;

        protected override void OnCreate()
        {
            unjoined = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3NetworkConnection>()
                .WithNone<C3ConnectionPlayer, C3PreJoinConnection, C3SpectatorConnection>()
                .Build(this);
        }

        protected override void OnUpdate()
        {
            if (unjoined.IsEmpty)
            {
                firstSeen.Clear();
                return;
            }

            long now = Stopwatch.GetTimestamp();
            long limit = (long)(Timeout.TotalSeconds * Stopwatch.Frequency);
            C3NetworkTransportSystem transport = World.GetExistingSystemManaged<C3NetworkTransportSystem>();
            byte[]? rejection = null;
            using NativeArray<Entity> connections = unjoined.ToEntityArray(Allocator.Temp);
            gone.Clear();
            foreach (Entity seen in firstSeen.Keys)
            {
                if (!connections.Contains(seen))
                {
                    gone.Add(seen);
                }
            }

            foreach (Entity entity in gone)
            {
                firstSeen.Remove(entity);
            }

            foreach (Entity connection in connections)
            {
                if (!firstSeen.TryGetValue(connection, out long seen))
                {
                    firstSeen.Add(connection, now);
                    seen = now;
                }

                if (now - seen >= limit)
                {
                    firstSeen.Remove(connection);
                    rejection ??= C3JoinRejectedCodec.Packet(new C3JoinRejected(C3JoinRejectReason.Timeout));
                    transport.Disconnect(EntityManager.GetComponentData<C3NetworkConnection>(connection).PeerId,
                        rejection);
                }
            }
        }
    }
}
