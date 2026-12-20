// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3World;
using Unity.Collections;
using Unity.Entities;

namespace C3Replication
{
    // What replication holds for one connection: made when replication first
    // sees the connection, disposed once when it goes. A transport peer ID a
    // new connection reuses gets a new one, so a fresh replica never resumes
    // the previous snapshot.
    internal sealed class C3ReplicationPeer : IDisposable
    {
        // The entities the replica holds; none until its snapshot ends.
        private NativeHashSet<ulong> known;
        // Its stale entities, all of which it holds.
        private NativeHashSet<ulong> stale = new(64, Allocator.Persistent);
        // Walkers whose replica may lack the path their next key walks: a
        // key that held one was not sent. Their keys without a path wait for
        // an exact key or a new path.
        private NativeHashSet<ulong> pathStale = new(64, Allocator.Persistent);
        // Fields whose crop changed while it did not see them: it keeps the
        // crop it last saw until it sees them again.
        private NativeHashSet<ulong> fogged = new(64, Allocator.Persistent);
        // What it was last sent of each slot's resources.
        private readonly Dictionary<uint, C3ServerReplicationSystem.SentResourceState> sentResources = new();
        private NativeReference<C3OwnAttackAlarm> ownAttackAlarm = new(Allocator.Persistent);
        // A pass's events it is shown, by place, and their encoded batches;
        // kept between passes to keep their capacity.
        private NativeList<int> shownEvents = new(64, Allocator.Persistent);
        private C3WireWriter eventBytes = new(256, Allocator.Persistent);
        private NativeList<int> eventBatchEnds = new(4, Allocator.Persistent);
        private bool disposed;

        internal C3ReplicationPeer(int peerId, Entity connection)
        {
            PeerId = peerId;
            Connection = connection;
        }

        public int PeerId { get; }
        public Entity Connection { get; }
        // The last pass of the system's peers that found its connection.
        public uint Pass { get; set; }

        public bool Live => known.IsCreated;

        public NativeHashSet<ulong> Known => known.IsCreated
            ? known
            : throw new InvalidOperationException($"Peer {PeerId} has no replication set.");

        public NativeHashSet<ulong> Stale => stale;
        public NativeHashSet<ulong> PathStale => pathStale;
        public NativeHashSet<ulong> Fogged => fogged;

        // Entities a connection may ask to resync in a tick; the rest of a
        // request is dropped, and the client asks again.
        public const int ResyncIdsPerTick = C3ReplicaResync.MaximumEntities;
        // Seconds between resyncs of every held entity a connection may ask
        // for; one sooner is dropped.
        public const int FullResyncSeconds = 5;

        // Its last resync of every held entity, and the tick and count of
        // the entities it asked to resync.
        private ulong fullResyncTick = ulong.MaxValue;
        private ulong resyncTick;
        private int resyncIds;

        // Whether it may resync one more entity at this tick.
        public bool TakeResyncId(ulong tick)
        {
            if (resyncTick != tick)
            {
                resyncTick = tick;
                resyncIds = 0;
            }

            if (resyncIds == ResyncIdsPerTick) return false;
            resyncIds++;
            return true;
        }

        // Whether it may resync every held entity at this tick.
        public bool TakeFullResync(ulong tick, ushort ticksPerSecond)
        {
            if (fullResyncTick != ulong.MaxValue && tick < fullResyncTick + (ulong)FullResyncSeconds * ticksPerSecond)
                return false;
            fullResyncTick = tick;
            return true;
        }

        // The snapshot under way.
        public C3ServerReplicationSystem.PendingEntitySnapshot? Snapshot { get; set; }

        // Reliable tracks changed after their snapshot baseline was captured.
        // One latest record per track also retains an obstacle's removal.
        public Dictionary<(ulong EntityId, C3ReplicaStateRecordKind Kind), C3ReplicaStateRecord>? SnapshotTracks { get; set; }

        // Its lifecycle records are resent in full on its next frame.
        public bool NeedsLifecycleCatchUp { get; set; }

        // The view and production slots of its last frame; none before one.
        public ulong? View { get; set; }
        public ulong? ProductionSlots { get; set; }

        // Told that its view is everything (FogRevealed).
        public bool Revealed { get; private set; }

        // The datagram window of a network connection; none before its first
        // datagram, so an ack before one acks nothing.
        public C3ServerReplicationSystem.DatagramPeer? Datagrams { get; private set; }

        public C3ServerReplicationSystem.DatagramPeer DatagramsToSend =>
            Datagrams ??= new C3ServerReplicationSystem.DatagramPeer();

        // Whether that changed what it was told.
        public bool SetRevealed(bool revealed)
        {
            if (Revealed == revealed) return false;
            Revealed = revealed;
            return true;
        }

        // The snapshot ended with these entities; the peer owns them now.
        public void BecomeLive(NativeHashSet<ulong> entities)
        {
            if (known.IsCreated) known.Dispose();
            known = entities;
            Snapshot = null;
            NeedsLifecycleCatchUp = true;
        }

        // The replica stopped holding the entity.
        public void ForgetStale(ulong entityId)
        {
            stale.Remove(entityId);
            pathStale.Remove(entityId);
            fogged.Remove(entityId);
        }

        public bool TryGetSentResources(uint slot, out C3ServerReplicationSystem.SentResourceState sent) =>
            sentResources.TryGetValue(slot, out sent);

        public void SetSentResources(uint slot, C3ServerReplicationSystem.SentResourceState sent) =>
            sentResources[slot] = sent;

        public void ForgetSentResources(uint slot) => sentResources.Remove(slot);

        public void ForgetSentResources() => sentResources.Clear();

        public NativeReference<C3OwnAttackAlarm> OwnAttackAlarm => ownAttackAlarm;
        public NativeList<int> ShownEvents => shownEvents;
        public C3WireWriter EventBytes => eventBytes;
        // Where each event batch ends in EventBytes.
        public NativeList<int> EventBatchEnds => eventBatchEnds;

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (known.IsCreated) known.Dispose();
            stale.Dispose();
            pathStale.Dispose();
            fogged.Dispose();
            ownAttackAlarm.Dispose();
            shownEvents.Dispose();
            eventBytes.Dispose();
            eventBatchEnds.Dispose();
        }
    }

    // A connection's last alarm for an attack on its own.
    internal struct C3OwnAttackAlarm
    {
        private bool sent;
        private ulong tick;

        // Whether an alarm goes at this tick: at most one per interval.
        public bool TryAlarm(ulong now, ulong interval)
        {
            if (sent && now < tick + interval) return false;
            sent = true;
            tick = now;
            return true;
        }
    }
}
