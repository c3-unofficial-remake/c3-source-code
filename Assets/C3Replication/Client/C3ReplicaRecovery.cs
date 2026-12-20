// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;

namespace C3Replication
{
    // What of a replica waits for a record that stands on its own.
    [Flags]
    internal enum C3ReplicaTracks : byte
    {
        None = 0,
        // Keys that build on its last path are dropped until a new path.
        Movement = 1,
        // Partial combat changes are dropped until a whole state or removal.
        Combat = 2
    }

    // How a relaxed client recovers from a record it cannot apply to one
    // replica: the record is dropped, the replica
    // waits at its last good state, and the server is asked for the entity
    // as it is now. An entity whose records keep failing, or many failing
    // at once, asks for every held entity; that failing too often ends the
    // session. A replica that waits on a slow or congested server is asked
    // for again, which counts as no failure. Without a server, a replay or
    // delayed stream, the replica waits for the next new path or exact
    // state in the recording.
    internal sealed class C3ReplicaRecovery
    {
        internal const double WindowSeconds = 60;
        // An entity asked for and not recovered by then is asked for again,
        // at most RetriesPerEntity times; then it stays at its last good
        // state until a record that stands on its own.
        internal const double RetrySeconds = 2;
        internal const int RetriesPerEntity = 5;
        // Requests go at most this often, each with at most
        // C3World.C3ReplicaResync.MaximumEntities ids.
        internal const double RequestIntervalSeconds = 0.25;
        // Failed records of one entity within the window that ask for everything.
        internal const int EntityFailuresPerWindow = 3;
        // Distinct failing entities within the window that ask for everything.
        internal const int EntitiesPerWindow = 64;
        // Requests for everything within the window that end the session.
        internal const int FullResyncsPerWindow = 3;
        // Warnings within the window; past them, failures are only counted.
        internal const int WarningsPerWindow = 16;

        private readonly Dictionary<ulong, (C3ReplicaTracks Tracks, double Asked, int Retries)> awaiting = new();
        private readonly List<ulong> queued = new();
        private readonly HashSet<ulong> queuedIds = new();
        private readonly Dictionary<ulong, (int Count, double Since)> failures = new();
        private readonly Queue<double> failedEntities = new();
        private readonly Queue<double> fullResyncs = new();
        private readonly Dictionary<ulong, double> logged = new();
        private readonly Queue<double> warnings = new();
        private readonly List<ulong> scratch = new();
        private bool fullQueued;
        private double lastRequest = double.NegativeInfinity;

        // False for a replay or delayed stream: nothing is asked or escalated.
        public bool CanAsk { get; set; } = true;
        public long Errors { get; private set; }
        public long Requests { get; private set; }
        public long FullResyncs { get; private set; }

        // Whether any replica waits.
        public bool Waiting => awaiting.Count != 0;

        public bool Awaits(ulong entityId, C3ReplicaTracks tracks) =>
            awaiting.TryGetValue(entityId, out var entry) && (entry.Tracks & tracks) != 0;

        // The replica took a record of these tracks that stands on its own.
        public void Recovered(ulong entityId, C3ReplicaTracks tracks)
        {
            if (!awaiting.TryGetValue(entityId, out var entry)) return;
            entry.Tracks &= ~tracks;
            if (entry.Tracks == C3ReplicaTracks.None) awaiting.Remove(entityId);
            else awaiting[entityId] = entry;
        }

        // A record of these tracks failed. False when the session should
        // end. warn is the line to log, if any is due.
        public bool Fail(ulong entityId, C3ReplicaTracks tracks, string reason, double now, out string? warn)
        {
            Errors++;
            warn = Warning(entityId, reason, now);
            awaiting[entityId] = awaiting.TryGetValue(entityId, out var entry)
                ? (entry.Tracks | tracks, now, 0)
                : (tracks, now, 0);
            if (!CanAsk) return true;
            if (!Count(entityId, now)) return false;
            Queue(entityId);
            return true;
        }

        // Entity ids to ask for now, empty for every held entity; false when
        // nothing is due. Entities asked for that did not recover are asked
        // for again.
        public bool TakeRequest(double now, List<ulong> entityIds)
        {
            entityIds.Clear();
            if (!CanAsk || now - lastRequest < RequestIntervalSeconds) return false;
            scratch.Clear();
            foreach (KeyValuePair<ulong, (C3ReplicaTracks Tracks, double Asked, int Retries)> entry in awaiting)
                if (entry.Value.Retries < RetriesPerEntity && now - entry.Value.Asked >= RetrySeconds)
                    scratch.Add(entry.Key);
            foreach (ulong id in scratch)
            {
                var entry = awaiting[id];
                awaiting[id] = (entry.Tracks, now, entry.Retries + 1);
                Queue(id);
            }

            if (!fullQueued && queued.Count == 0) return false;
            lastRequest = now;
            Requests++;
            if (fullQueued)
            {
                fullQueued = false;
                queued.Clear();
                queuedIds.Clear();
                return true;
            }

            int count = Math.Min(queued.Count, C3World.C3ReplicaResync.MaximumEntities);
            for (int index = 0; index < count; index++)
            {
                entityIds.Add(queued[index]);
                queuedIds.Remove(queued[index]);
            }

            queued.RemoveRange(0, count);
            return true;
        }

        // The entity left the replica: nothing to wait for.
        public void Forget(ulong entityId)
        {
            awaiting.Remove(entityId);
            failures.Remove(entityId);
            if (queuedIds.Remove(entityId)) queued.Remove(entityId);
        }

        // A replay seek or a new snapshot: every replica starts over.
        public void Reset()
        {
            awaiting.Clear();
            queued.Clear();
            queuedIds.Clear();
            failures.Clear();
            failedEntities.Clear();
            fullResyncs.Clear();
            logged.Clear();
            warnings.Clear();
            fullQueued = false;
            lastRequest = double.NegativeInfinity;
        }

        private string? Warning(ulong entityId, string reason, double now)
        {
            while (warnings.Count != 0 && now - warnings.Peek() >= WindowSeconds) warnings.Dequeue();
            if (logged.TryGetValue(entityId, out double last) && now - last < WindowSeconds) return null;
            if (warnings.Count >= WarningsPerWindow) return null;
            if (logged.Count >= WarningsPerWindow * 4)
            {
                scratch.Clear();
                foreach (KeyValuePair<ulong, double> entry in logged)
                    if (now - entry.Value >= WindowSeconds) scratch.Add(entry.Key);
                foreach (ulong id in scratch) logged.Remove(id);
            }

            logged[entityId] = now;
            warnings.Enqueue(now);
            return CanAsk
                ? $"C3 drops a replication record for entity {entityId} and resyncs it: {reason}"
                : $"C3 skips a recorded replication record for entity {entityId}: {reason}";
        }

        // False when the entity has failed too often and the request for
        // everything that follows fails too.
        private bool Count(ulong entityId, double now)
        {
            if (!failures.TryGetValue(entityId, out var entry) || now - entry.Since >= WindowSeconds)
            {
                entry = (0, now);
                failedEntities.Enqueue(now);
            }

            failures[entityId] = (entry.Count + 1, entry.Since);
            while (failedEntities.Count != 0 && now - failedEntities.Peek() >= WindowSeconds) failedEntities.Dequeue();
            if (entry.Count + 1 < EntityFailuresPerWindow && failedEntities.Count < EntitiesPerWindow) return true;
            failures.Clear();
            failedEntities.Clear();
            return ResyncEverything(now);
        }

        private void Queue(ulong entityId)
        {
            if (!fullQueued && queuedIds.Add(entityId)) queued.Add(entityId);
        }

        private bool ResyncEverything(double now)
        {
            while (fullResyncs.Count != 0 && now - fullResyncs.Peek() >= WindowSeconds) fullResyncs.Dequeue();
            if (fullResyncs.Count >= FullResyncsPerWindow) return false;
            fullResyncs.Enqueue(now);
            FullResyncs++;
            fullQueued = true;
            queued.Clear();
            queuedIds.Clear();
            // Every waiting replica gets the full request's time to recover.
            scratch.Clear();
            scratch.AddRange(awaiting.Keys);
            foreach (ulong id in scratch) awaiting[id] = (awaiting[id].Tracks, now, 0);
            return true;
        }
    }
}
