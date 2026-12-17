// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using C3Net;
using C3World;

namespace C3Replication
{
    // A network connection's latest-value tracks go as datagrams
    // (C3StateDatagram). Per connection the server keeps the datagrams it has
    // not heard of (C3DatagramWindow). A lost one's entities that the
    // connection still holds go stale, so the refresh brings their latest
    // state; a walker among them also gets an exact key. Nothing is resent
    // as it was. A connection never has more datagrams in flight than its
    // window: what does not fit this tick goes stale the same way.
    public partial class C3ServerReplicationSystem
    {
        private NativeList<ulong> datagramEntities;
        private NativeList<int4> datagramsSent;
        // The connection's datagram records this tick: a shared one's place
        // in datagramEncodings and its fact, or -1 and its place in
        // peerStateRecords.
        private NativeList<int2> datagramRecords;
        private NativeList<int2> datagramEncodings;
        private NativeList<ulong> movementIds;
        // The connection whose window is being read, for OnLost.
        private C3ReplicationPeer? lossPeer;
        private C3DatagramWindow.LostHandler? onLost;

        internal sealed class DatagramPeer
        {
            public readonly C3DatagramWindow Window = new();
            // Walkers of lost or unsent datagrams, which get an exact key
            // once the link is not congested.
            public readonly HashSet<ulong> LostWalkers = new();
        }

        private void CreateDatagrams()
        {
            datagramEntities = new NativeList<ulong>(256, Allocator.Persistent);
            datagramsSent = new NativeList<int4>(16, Allocator.Persistent);
            datagramRecords = new NativeList<int2>(256, Allocator.Persistent);
            datagramEncodings = new NativeList<int2>(256, Allocator.Persistent);
            movementIds = new NativeList<ulong>(256, Allocator.Persistent);
            onLost = OnLost;
        }

        private void DestroyDatagrams()
        {
            if (datagramEntities.IsCreated) datagramEntities.Dispose();
            if (datagramsSent.IsCreated) datagramsSent.Dispose();
            if (datagramRecords.IsCreated) datagramRecords.Dispose();
            if (datagramEncodings.IsCreated) datagramEncodings.Dispose();
            if (movementIds.IsCreated) movementIds.Dispose();
        }

        private DatagramPeer Reading(C3ReplicationPeer peer, DatagramPeer datagrams)
        {
            lossPeer = peer;
            return datagrams;
        }

        // A lost datagram. What the client dropped before its first ack says
        // nothing about the link, so only later losses reach the pacer.
        private void OnLost(List<ulong> entities, int bytes)
        {
            C3ReplicationPeer peer = lossPeer!;
            DatagramPeer datagrams = peer.Datagrams!;
            if (datagrams.Window.Acked) Pacing?.Lost(peer.PeerId, bytes);
            foreach (ulong id in entities) Stale(peer, datagrams, id);
        }

        // A lost datagram's items are not known, so both its records and its
        // key are; an unsent item is only what it carried.
        private static void Stale(C3ReplicationPeer peer, DatagramPeer datagrams, ulong id, bool records = true,
            bool key = true)
        {
            if (!peer.Live || !peer.Known.Contains(id)) return;
            if (records) peer.Stale.Add(id);
            if (!key) return;
            // A key it carried may have held a path the next one walks.
            peer.PathStale.Add(id);
            datagrams.LostWalkers.Add(id);
        }

        // The connection's walkers of lost or unsent keys get exact keys, as
        // many as its window has room for; the rest wait. All at once, a
        // burst of them would not fit and go unsent again.
        private void AppendLostWalkers(C3ReplicationPeer replicationPeer, NativeHashSet<ulong> knownEntities)
        {
            if (replicationPeer.Datagrams is not { } peer || peer.LostWalkers.Count == 0) return;
            int budget = peer.Window.Free * ExactKeysPerDatagram;
            lostWalkersTaken.Clear();
            foreach (ulong id in peer.LostWalkers)
            {
                if (lostWalkersTaken.Count == budget) break;
                lostWalkersTaken.Add(id);
                if (knownEntities.Contains(id) && currentEntities.TryGetValue(id, out Entity entity) &&
                    movementPublicationIndex.ContainsKey(entity))
                    movementCatchUp.Add(entity);
            }

            foreach (ulong id in lostWalkersTaken) peer.LostWalkers.Remove(id);
        }

        // Half the exact keys with a full path window a datagram holds, so
        // the catch-up leaves room for the tick's own items.
        private const int ExactKeysPerDatagram = 4;
        private readonly List<ulong> lostWalkersTaken = new();

        // Sends the frame's items to a datagram connection, as many as its
        // window has room for.
        private void SendDatagrams(C3ReplicationPeer replicationPeer, ulong tick, uint ticksPerSecond)
        {
            if (frames.ItemCount == 0) return;
            int peerId = replicationPeer.PeerId;
            DatagramPeer peer = Reading(replicationPeer, replicationPeer.DatagramsToSend);
            datagramEntities.Clear();
            datagramsSent.Clear();
            int unsent = frames.SendDatagrams(EntityManager, peerId, tick, ticksPerSecond, ref peer.Window.Next,
                peer.Window.Free, datagramEntities, datagramsSent);
            for (int item = unsent; item < frames.ItemCount; item++)
            {
                bool key = frames.ItemTag(item) == C3StateDatagram.Key;
                Stale(replicationPeer, peer, frames.ItemEntity(item), records: !key, key: key);
            }
            foreach (int4 sent in datagramsSent)
                peer.Window.Sent((ushort)sent.x, tick, sent.w, datagramEntities, sent.y, sent.z, onLost!);
        }

        private void ReceiveAck(int peerId, ushort newest, ulong history, ulong tick)
        {
            if (peers.TryGetValue(peerId, out C3ReplicationPeer peer) && peer.Datagrams is { } datagrams)
                Reading(peer, datagrams).Window.Ack(newest, history, tick, onLost!);
        }

        // Datagrams unacked past the connection's timeout are lost.
        private void ExpireDatagrams(ulong tick, int ticksPerSecond)
        {
            foreach (C3ReplicationPeer peer in peers.Values)
            {
                if (peer.Datagrams is not { } datagrams) continue;
                ulong timeout = datagrams.Window.TimeoutTicks(Pacing?.PingMilliseconds(peer.PeerId) ?? 0, ticksPerSecond);
                Reading(peer, datagrams).Window.Expire(tick, timeout, onLost!);
            }
        }
    }
}
