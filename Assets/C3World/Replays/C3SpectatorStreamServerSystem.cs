// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Net;
using C3Runtime;
using Unity.Entities;
using UnityEngine;
using ZstdSharp;

namespace C3World
{
    // A server connection accepted as an external delayed spectator
    // (C3SpectatorStreamServerSystem). Excluded from unjoined peer caps,
    // unjoined timeouts, match player counts, start holds and player chat.
    internal struct C3SpectatorConnection : IComponentData
    {
    }

    // Serves external spectators the growing match recording with a server-enforced
    // wall-clock delay and an isolated spectator-only chat channel. Runs in the
    // initialization group so it stays responsive while the match is paused.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(InitializationSystemGroup))]
    [UpdateAfter(typeof(C3NetworkTransportSystem))]
    public partial class C3SpectatorStreamServerSystem : SystemBase
    {
        public const int MaximumConnections = 32;
        public const int MaximumConcurrentReads = 2;
        private const int MaximumReadFailures = 5;
        private const int MaximumWorldRequestsPerSpectator = 2;
        private const double WorldRequestCooldownSeconds = 10.0;
        private const int StreamRequestBurst = 3;
        private const double StreamRequestWindowSeconds = 10.0;
        private const double StreamRequestMinIntervalSeconds = 0.5;
        private const double WallSampleIntervalSeconds = 0.25;
        private const double PasswordBackoffMaxSeconds = 60.0;
        private const double PasswordBackoffRetentionSeconds = 300.0;
        private const int MaximumPasswordBackoffEntries = 1024;
        private static readonly TimeSpan StatusInterval = TimeSpan.FromSeconds(1);
        private const int ChatBurstCount = 5;
        private const int ChatSustainedCount = 20;
        private static readonly TimeSpan ChatBurstWindow = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan ChatSustainedWindow = TimeSpan.FromSeconds(30);

        private sealed class Spectator
        {
            public Spectator(uint id, string name, string identity, int delaySeconds)
            {
                Id = id;
                Name = name;
                Identity = identity;
                DelaySeconds = delaySeconds;
            }

            public uint Id { get; }
            public string Name { get; }
            public string Identity { get; }

            // Fixed at its join: a later policy only delays new watchers.
            public int DelaySeconds { get; }
            public bool EndAnnounced;
            public uint? WorldAsked;
            public int WorldRequestCount;
            public double LastWorldRequestAt = double.NegativeInfinity;
            public C3TransferSender? WorldSender;
            public bool StreamActive;
            public uint RequestId;
            public bool NeedBootstrap;
            public ulong? PendingCheckpointTick;
            public int NextBatchSeq;
            public ulong? AfterTickExclusive;
            public bool WaitingForAllowedAdvance;
            public ulong WaitForAllowedAfter;
            public bool CaughtUp;
            public double NextChunkAt = double.NegativeInfinity;
            public int ConsecutiveReadFailures;
            public double NextReadAfter = double.NegativeInfinity;
            public C3TransferSender? ChunkSender;
            public Task<PreparedChunk?>? PendingRead;
            public CancellationTokenSource? ReadCts;
            public uint PendingReadRequestId;
            public readonly Queue<double> StreamRequests = new(StreamRequestBurst);
            public double LastStreamRequestAt = double.NegativeInfinity;
            public readonly Queue<double> ChatAccepted = new(ChatSustainedCount);
            public bool ChatWarned;
            public bool EndSent;
        }

        private readonly struct PreparedChunk
        {
            public PreparedChunk(uint requestId, byte[] packed, int nextBatchSeq, ulong? afterTickExclusive,
                bool clearedCheckpoint, bool truncated, ulong readAllowedTick)
            {
                RequestId = requestId;
                Packed = packed;
                NextBatchSeq = nextBatchSeq;
                AfterTickExclusive = afterTickExclusive;
                ClearedCheckpoint = clearedCheckpoint;
                Truncated = truncated;
                ReadAllowedTick = readAllowedTick;
            }

            public uint RequestId { get; }
            public byte[] Packed { get; }
            public int NextBatchSeq { get; }
            public ulong? AfterTickExclusive { get; }
            public bool ClearedCheckpoint { get; }
            public bool Truncated { get; }
            public ulong ReadAllowedTick { get; }
        }

        private struct PasswordAttempt
        {
            public int Failures;
            public double BlockedUntil;
            public double LastAttempt;
        }

        private readonly Dictionary<int, Spectator> spectators = new();
        private readonly Dictionary<string, PasswordAttempt> passwordBackoff = new(StringComparer.Ordinal);
        private readonly Queue<(double WallTime, ulong Tick)> wallHistory = new();
        private double lastWallSample = double.NegativeInfinity;
        private ulong lastWallTick;
        private readonly object readerGate = new();
        private C3MatchDatabase? readerDb;
        private Decompressor? decompressor;
        private readonly C3ReplayValuePacks valuePacks = new();
        private C3ServerSession? session;
        private C3NetworkTransportSystem? transport;
        private C3MatchPlayersServer? players;
        private C3MatchControlServer? control;
        private EntityQuery clocks;
        private Func<Task<byte[]>>? serveWorld;
        private Task<byte[]>? worldTask;
        private double lastStatus = double.NegativeInfinity;
        private uint nextTransferId = 1;
        private int activeReads;
        private double uploadTokens;
        private double lastUploadRefill = double.NegativeInfinity;
        private bool matchDecided;
        private ulong matchEndTick;
        private bool stopped;
        private C3SpectatorsRule? spectatorModeOverride;
        private string? spectatorPasswordOverride;
        private C3SpectatorDelayRule? spectatorDelayOverride;
        private uint nextWatcherId = 1;
        // Each watcher's allowed tick in this update, by delay.
        private readonly Dictionary<int, ulong> allowedByDelay = new();

        internal Func<double> Clock { get; set; } = () =>
            Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        internal Func<int, string>? PeerAddressResolver { get; set; }
        internal double ChunkCadenceSeconds { get; set; } = 1.0;
        internal long UploadBytesPerSecond { get; set; } = 2 * 1024 * 1024;
        internal int BatchReadsStarted { get; private set; }
        internal int StreamRequestsRejectedForRateLimit { get; private set; }
        internal int WorldRequestsRejectedForRateLimit { get; private set; }

        internal int Count => spectators.Count;

        internal void Configure(C3ServerSession serverSession, C3MatchPlayersServer matchPlayers,
            C3MatchControlServer matchControl)
        {
            session = serverSession;
            players = matchPlayers;
            control = matchControl;
            transport = World.GetExistingSystemManaged<C3NetworkTransportSystem>();
            transport.Handle(C3Packets.SpectatorJoin, OnJoin);
            transport.Handle(C3Packets.SpectatorWorldRequest, OnWorldRequest);
            transport.Handle(C3Packets.SpectatorStreamRequest, OnStreamRequest);
            transport.Handle(C3Packets.SpectatorChatSend, OnChatSend);
            transport.TransferReceived += OnTransferReceived;
            transport.PeerDisconnected += OnPeerDisconnected;
        }

        internal void ServeWorld(Func<Task<byte[]>> starting) => serveWorld = starting;

        // The players' game menus list who watches (C3MatchWatchers).
        private void TellPlayers() =>
            players?.SetWatchers(System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Select(spectators.Values,
                watcher => new C3MatchWatcher(watcher.Id, watcher.Name, watcher.Identity))));

        // The match started with external spectators on, as its recorder
        // batches for them (C3ReplayRecorder), and records what they watch:
        // only then may the host change the policy.
        internal bool Streams => session is { } served && served.Recorder?.SpectatorView != null &&
            served.Bootstrap.StartRules.Spectators != C3SpectatorsRule.Off &&
            (served.Bootstrap.StartRules.Spectators != C3SpectatorsRule.AskHost || served.Options.CoordinatorSpectators);

        internal C3SpectatorPolicy Policy => session == null
            ? default
            : new C3SpectatorPolicy(spectatorModeOverride ?? session.Rules.Spectators,
                spectatorDelayOverride ?? session.Rules.SpectatorDelay,
                (spectatorPasswordOverride ?? session.Options.SpectatorPassword).Length != 0, Streams);

        // Updates external spectator admission and delay for new joins
        // without disconnecting existing spectators. password: null keeps it.
        internal void UpdateSpectatorPolicy(C3SpectatorsRule mode, string? password = null,
            C3SpectatorDelayRule? delay = null)
        {
            spectatorModeOverride = mode;
            if (password != null) spectatorPasswordOverride = password;
            if (delay != null) spectatorDelayOverride = delay;
        }

        // Drops a watcher with Kicked.
        internal bool Kick(uint id, out C3MatchWatcher watcher)
        {
            watcher = default;
            int? kicked = null;
            foreach ((int peerId, Spectator spectator) in spectators)
            {
                if (spectator.Id != id) continue;
                watcher = new C3MatchWatcher(spectator.Id, spectator.Name, spectator.Identity);
                kicked = peerId;
                break;
            }

            if (kicked is not { } peer) return false;
            UnityEngine.Debug.Log($"C3 external spectator peer {peer} ('{watcher.Name}') was kicked by the host.");
            Reject(peer, C3SpectatorRejectReason.Kicked);
            return true;
        }

        // The delay a watcher that joins now gets.
        private int CurrentDelaySeconds => session == null ? 0
            : C3SpectatorDelays.Seconds(spectatorDelayOverride ?? session.Rules.SpectatorDelay);

        internal void NotifyMatchEnded(ulong finalTick)
        {
            if (matchDecided) return;
            matchDecided = true;
            matchEndTick = finalTick;
        }

        internal void Stop()
        {
            if (stopped) return;
            stopped = true;
            List<Task> pending = new();
            foreach (Spectator spectator in spectators.Values)
            {
                spectator.WorldSender?.Stop();
                spectator.ChunkSender?.Stop();
                CancelPendingRead(spectator, pending);
            }
            spectators.Clear();

            C3MatchDatabase? dbToClose;
            Decompressor? decToClose;
            lock (readerGate)
            {
                decToClose = decompressor;
                decompressor = null;
                dbToClose = readerDb;
                readerDb = null;
            }
            valuePacks.Clear();

            if (pending.Count == 0)
            {
                decToClose?.Dispose();
                dbToClose?.Dispose();
            }
            else
            {
                // Avoid blocking the main thread while cancelled worker reads unwind;
                // SQLite FinishWrites on the recorder worker retries until the reader closes.
                _ = Task.WhenAll(pending).ContinueWith(_ =>
                {
                    lock (readerGate)
                    {
                        decToClose?.Dispose();
                        dbToClose?.Dispose();
                    }
                }, TaskScheduler.Default);
            }
        }

        protected override void OnCreate()
        {
            clocks = GetEntityQuery(ComponentType.ReadOnly<C3SimulationClock>());
        }

        protected override void OnDestroy()
        {
            if (transport != null)
            {
                transport.Unhandle(C3Packets.SpectatorJoin, OnJoin);
                transport.Unhandle(C3Packets.SpectatorWorldRequest, OnWorldRequest);
                transport.Unhandle(C3Packets.SpectatorStreamRequest, OnStreamRequest);
                transport.Unhandle(C3Packets.SpectatorChatSend, OnChatSend);
                transport.TransferReceived -= OnTransferReceived;
                transport.PeerDisconnected -= OnPeerDisconnected;
            }
            Stop();
        }

        // What a watcher that joins now may see.
        internal ulong AllowedTick()
        {
            if (session == null || clocks.IsEmptyIgnoreFilter) return 0;
            RecordWallSample(Clock(), clocks.GetSingleton<C3SimulationClock>().Tick);
            return AllowedTick(CurrentDelaySeconds);
        }

        private ulong AllowedTick(int delaySeconds)
        {
            if (session == null || clocks.IsEmptyIgnoreFilter) return 0;
            // A decided match has nothing left to hide: every watcher may see it to its result at once.
            if (matchDecided) return matchEndTick;
            if (delaySeconds <= 0) return clocks.GetSingleton<C3SimulationClock>().Tick;

            double cutoff = Clock() - delaySeconds;
            ulong allowed = 0;
            foreach ((double wallTime, ulong tick) in wallHistory)
            {
                if (wallTime <= cutoff) allowed = tick;
                else break;
            }
            return allowed;
        }

        protected override void OnUpdate()
        {
            if (stopped || session == null || transport == null) return;

            double now = Clock();
            if (!clocks.IsEmptyIgnoreFilter)
            {
                ulong currentTick = clocks.GetSingleton<C3SimulationClock>().Tick;
                RecordWallSample(now, currentTick);
                if (!matchDecided && players is { MatchDecided: true })
                {
                    matchDecided = true;
                    matchEndTick = currentTick;
                }
            }

            if (spectators.Count == 0) return;

            RefillUploadBudget(now);
            PumpWorlds();
            C3SpectatorRecordingView? view = session.Recorder?.SpectatorView;
            allowedByDelay.Clear();
            if (view is { IsReady: true })
            {
                PumpStreams(view, now);
            }

            bool due = now - lastStatus >= StatusInterval.TotalSeconds;
            if (due) lastStatus = now;
            foreach ((int peerId, Spectator spectator) in spectators)
            {
                ulong allowed = AllowedFor(spectator);
                bool streamEnded = matchDecided && allowed >= matchEndTick;
                if (!due && (!streamEnded || spectator.EndAnnounced)) continue;
                spectator.EndAnnounced |= streamEnded;
                ulong[] checkpoints = view?.CheckpointTicks(allowed) ?? Array.Empty<ulong>();
                transport.SendOutOfBand(peerId,
                    C3SpectatorStatusCodec.Packet(new C3SpectatorStatus(allowed, streamEnded, checkpoints)));
            }
        }

        // Within one update every watcher of one delay shares its tick.
        private ulong AllowedFor(Spectator spectator)
        {
            if (!allowedByDelay.TryGetValue(spectator.DelaySeconds, out ulong allowed))
                allowedByDelay[spectator.DelaySeconds] = allowed = AllowedTick(spectator.DelaySeconds);
            return allowed;
        }

        // The history covers the longest delay in use: a new watcher's, or
        // one watching from before the host changed it.
        private void RecordWallSample(double now, ulong tick)
        {
            int delaySeconds = CurrentDelaySeconds;
            foreach (Spectator spectator in spectators.Values) delaySeconds = Math.Max(delaySeconds, spectator.DelaySeconds);
            if (wallHistory.Count == 0 || (tick != lastWallTick && now - lastWallSample >= WallSampleIntervalSeconds))
            {
                wallHistory.Enqueue((now, tick));
                lastWallSample = now;
                lastWallTick = tick;
            }

            double pruneBefore = now - Math.Max(delaySeconds, 1) - 5.0;
            while (wallHistory.Count > 1)
            {
                // Keep the newest sample at or before pruneBefore so AllowedTick never drops to 0.
                using var enumerator = wallHistory.GetEnumerator();
                enumerator.MoveNext();
                enumerator.MoveNext();
                if (enumerator.Current.WallTime <= pruneBefore) wallHistory.Dequeue();
                else break;
            }
        }

        private void RefillUploadBudget(double now)
        {
            if (double.IsNegativeInfinity(lastUploadRefill))
            {
                lastUploadRefill = now;
                uploadTokens = UploadBytesPerSecond;
                return;
            }
            double elapsed = Math.Max(0, now - lastUploadRefill);
            lastUploadRefill = now;
            uploadTokens = Math.Min(UploadBytesPerSecond, uploadTokens + elapsed * UploadBytesPerSecond);
        }

        private bool TryConsumeUploadBytes(int bytes)
        {
            if (UploadBytesPerSecond <= 0) return true;
            if (uploadTokens < bytes) return false;
            uploadTokens -= bytes;
            return true;
        }

        private int EffectiveMaxSpectators()
        {
            if (session == null) return MaximumConnections;
            return Math.Clamp(session.Options.MaxSpectators, 0, MaximumConnections);
        }

        private string PeerAddressKey(int peerId)
        {
            if (PeerAddressResolver != null) return PeerAddressResolver(peerId);
            if (transport != null && transport.TryGetPeerAddress(peerId, out string address) && address.Length != 0)
                return address;
            return $"peer:{peerId}";
        }

        private void PrunePasswordBackoff(double now)
        {
            if (passwordBackoff.Count <= MaximumPasswordBackoffEntries / 2) return;
            List<string>? stale = null;
            foreach (var entry in passwordBackoff)
            {
                if (now - entry.Value.LastAttempt >= PasswordBackoffRetentionSeconds)
                {
                    stale ??= new List<string>();
                    stale.Add(entry.Key);
                }
            }
            if (stale != null)
                foreach (string key in stale) passwordBackoff.Remove(key);
        }

        private void OnJoin(int peerId, in C3SpectatorJoin message)
        {
            if (stopped || session == null || transport == null || players == null) return;
            if (!transport.TryGetConnection(peerId, out Entity connection)) return;

            C3SpectatorsRule mode = spectatorModeOverride ?? session.Rules.Spectators;
            if (mode == C3SpectatorsRule.Off ||
                (mode == C3SpectatorsRule.AskHost && !session.Options.CoordinatorSpectators))
            {
                Reject(peerId, C3SpectatorRejectReason.Disabled);
                return;
            }

            if (mode == C3SpectatorsRule.Password)
            {
                string requiredPassword = spectatorPasswordOverride ?? session.Options.SpectatorPassword;
                if (requiredPassword.Length == 0)
                {
                    Reject(peerId, C3SpectatorRejectReason.Disabled);
                    return;
                }
                double now = Clock();
                PrunePasswordBackoff(now);
                string addressKey = PeerAddressKey(peerId);
                passwordBackoff.TryGetValue(addressKey, out PasswordAttempt attempt);
                if (now < attempt.BlockedUntil)
                {
                    attempt.LastAttempt = now;
                    passwordBackoff[addressKey] = attempt;
                    Reject(peerId, C3SpectatorRejectReason.WrongPassword);
                    return;
                }

                if (!string.Equals(message.Password, requiredPassword, StringComparison.Ordinal))
                {
                    attempt.Failures++;
                    attempt.LastAttempt = now;
                    double penalty = Math.Min(PasswordBackoffMaxSeconds, 1.0 * (1 << Math.Min(6, attempt.Failures - 1)));
                    attempt.BlockedUntil = now + penalty;
                    if (passwordBackoff.Count < MaximumPasswordBackoffEntries || passwordBackoff.ContainsKey(addressKey))
                        passwordBackoff[addressKey] = attempt;
                    Reject(peerId, C3SpectatorRejectReason.WrongPassword);
                    return;
                }

                passwordBackoff.Remove(addressKey);
            }

            C3SpectatorRecordingView? view = session.Recorder?.SpectatorView;
            if (view == null)
            {
                Reject(peerId, C3SpectatorRejectReason.Unavailable);
                return;
            }

            if (spectators.Count >= EffectiveMaxSpectators())
            {
                Reject(peerId, C3SpectatorRejectReason.Full);
                return;
            }

            string name = string.IsNullOrWhiteSpace(message.Name)
                ? C3MatchRoster.DefaultPlayerName
                : message.Name.Trim();
            transport.TryGetPeerIdentity(peerId, out string identity);
            int delay = CurrentDelaySeconds;
            spectators.Add(peerId, new Spectator(nextWatcherId++, name, identity, delay));
            if (nextWatcherId == 0) nextWatcherId = 1;
            TellPlayers();
            if (EntityManager.HasComponent<C3PreJoinConnection>(connection))
                EntityManager.RemoveComponent<C3PreJoinConnection>(connection);
            EntityManager.AddComponent<C3SpectatorConnection>(connection);

            ulong allowed = AllowedTick(delay);
            bool streamEnded = matchDecided && allowed >= matchEndTick;
            C3MatchMeta meta = C3SpectatorFeedFilter.SanitizeMeta(view.InitialMeta, allowed, view.TicksPerSecond);
            ulong[] checkpoints = view.CheckpointTicks(allowed);
            uint delaySeconds = (uint)delay;
            transport.SendOutOfBand(peerId, C3SpectatorAcceptedCodec.Packet(new C3SpectatorAccepted(
                delaySeconds, view.TicksPerSecond, allowed, streamEnded, meta.ToJson(), checkpoints)));
            UnityEngine.Debug.Log($"C3 external spectator peer {peerId} ('{name}') connected (delay {delaySeconds} s, allowed tick {allowed}).");
        }

        private void Reject(int peerId, C3SpectatorRejectReason reason) =>
            transport!.Disconnect(peerId, C3SpectatorRejectedCodec.Packet(new C3SpectatorRejected(reason)));

        private void OnWorldRequest(int peerId, in C3SpectatorWorldRequest request)
        {
            if (!spectators.TryGetValue(peerId, out Spectator spectator)) return;
            double now = Clock();
            if (spectator.WorldRequestCount >= MaximumWorldRequestsPerSpectator ||
                now - spectator.LastWorldRequestAt < WorldRequestCooldownSeconds)
            {
                WorldRequestsRejectedForRateLimit++;
                return;
            }

            spectator.WorldRequestCount++;
            spectator.LastWorldRequestAt = now;
            spectator.WorldSender?.Stop();
            spectator.WorldSender = null;
            spectator.WorldAsked = null;
            worldTask ??= serveWorld?.Invoke();
            if (worldTask is { IsFaulted: false, IsCanceled: false })
            {
                spectator.WorldAsked = request.Transfer;
                return;
            }

            if (worldTask?.Exception is { } failure)
            {
                UnityEngine.Debug.LogError($"C3 spectator server has no world to send: {C3PreJoinServerSystem.Cause(failure)}");
                UnityEngine.Debug.LogException(C3PreJoinServerSystem.Unwrapped(failure));
            }
            // A world that could not be made is made again for the next request.
            if (worldTask is { IsFaulted: true } or { IsCanceled: true }) worldTask = null;
            Reject(peerId, C3SpectatorRejectReason.Unavailable);
        }

        private void OnStreamRequest(int peerId, in C3SpectatorStreamRequest request)
        {
            if (session == null || transport == null || !spectators.TryGetValue(peerId, out Spectator spectator)) return;
            ulong allowed = AllowedTick(spectator.DelaySeconds);
            double now = Clock();

            while (spectator.StreamRequests.Count > 0 && now - spectator.StreamRequests.Peek() >= StreamRequestWindowSeconds)
                spectator.StreamRequests.Dequeue();
            if (now - spectator.LastStreamRequestAt < StreamRequestMinIntervalSeconds ||
                spectator.StreamRequests.Count >= StreamRequestBurst)
            {
                StreamRequestsRejectedForRateLimit++;
                transport.SendOutOfBand(peerId, C3SpectatorSeekRejectedCodec.Packet(
                    new C3SpectatorSeekRejected(request.RequestId, allowed)));
                return;
            }
            spectator.LastStreamRequestAt = now;
            spectator.StreamRequests.Enqueue(now);

            // Server-enforced delay boundary: refuse any explicit request newer than now - delay.
            if (request.TargetTick != C3SpectatorStreamRequest.LiveEdge && request.TargetTick > allowed)
            {
                transport.SendOutOfBand(peerId, C3SpectatorSeekRejectedCodec.Packet(
                    new C3SpectatorSeekRejected(request.RequestId, allowed)));
                return;
            }

            ulong target = request.TargetTick == C3SpectatorStreamRequest.LiveEdge ? allowed : request.TargetTick;
            C3SpectatorRecordingView? view = session.Recorder?.SpectatorView;
            if (view == null)
            {
                Reject(peerId, C3SpectatorRejectReason.Unavailable);
                return;
            }

            spectator.ChunkSender?.Stop();
            spectator.ChunkSender = null;
            CancelPendingRead(spectator, pending: null);
            spectator.StreamActive = true;
            spectator.RequestId = request.RequestId;
            spectator.NeedBootstrap = request.IncludeBootstrap;
            spectator.AfterTickExclusive = null;
            spectator.WaitingForAllowedAdvance = false;
            spectator.WaitForAllowedAfter = 0;
            spectator.CaughtUp = false;
            spectator.NextChunkAt = double.NegativeInfinity;
            spectator.ConsecutiveReadFailures = 0;
            spectator.NextReadAfter = double.NegativeInfinity;
            spectator.EndSent = false;

            if (view.FindCheckpointAtOrBefore(target) is { } checkpoint)
            {
                spectator.PendingCheckpointTick = checkpoint.Tick;
                spectator.NextBatchSeq = checkpoint.ResumeSeq;
            }
            else
            {
                spectator.PendingCheckpointTick = null;
                spectator.NextBatchSeq = 0;
            }
        }

        private void OnChatSend(int peerId, in C3SpectatorChatSend message)
        {
            if (transport == null || !spectators.TryGetValue(peerId, out Spectator sender)) return;
            string text = message.Text.Trim();
            if (text.Length == 0) return;

            double now = Clock();
            while (sender.ChatAccepted.Count > 0 && now - sender.ChatAccepted.Peek() >= ChatSustainedWindow.TotalSeconds)
                sender.ChatAccepted.Dequeue();
            int burst = 0;
            foreach (double at in sender.ChatAccepted)
                if (now - at < ChatBurstWindow.TotalSeconds) burst++;
            if (burst >= ChatBurstCount || sender.ChatAccepted.Count >= ChatSustainedCount)
            {
                if (!sender.ChatWarned)
                {
                    sender.ChatWarned = true;
                    transport.SendOutOfBand(peerId, C3SpectatorChatCodec.ChatPacket(
                        new C3SpectatorChat(string.Empty, string.Empty, rateLimited: true)));
                }
                return;
            }

            sender.ChatWarned = false;
            sender.ChatAccepted.Enqueue(now);
            // Spectator chat goes strictly to spectators, external and in the
            // room: never players, never the recorder.
            byte[] packet = C3SpectatorChatCodec.ChatPacket(new C3SpectatorChat(sender.Name, text));
            SendToSpectators(packet);
            session?.Players.SendToSpectators(packet);
        }

        // A spectator chat line to every connected external spectator.
        internal void SendToSpectators(byte[] packet)
        {
            if (transport == null) return;
            foreach (int recipient in spectators.Keys) transport.SendOutOfBand(recipient, packet);
        }

        private void OnTransferReceived(int peerId, ReadOnlySpan<byte> message)
        {
            if (!spectators.TryGetValue(peerId, out Spectator spectator)) return;
            spectator.WorldSender?.Acknowledge(message);
            spectator.ChunkSender?.Acknowledge(message);
        }

        private void OnPeerDisconnected(int peerId)
        {
            if (!spectators.Remove(peerId, out Spectator spectator)) return;
            TellPlayers();
            spectator.WorldSender?.Stop();
            spectator.ChunkSender?.Stop();
            CancelPendingRead(spectator, pending: null);
        }

        private static void CancelPendingRead(Spectator spectator, List<Task>? pending)
        {
            if (spectator.ReadCts != null)
            {
                try { spectator.ReadCts.Cancel(); }
                catch (ObjectDisposedException) { }
                spectator.ReadCts.Dispose();
                spectator.ReadCts = null;
            }
            if (spectator.PendingRead is { IsCompleted: false } running) pending?.Add(running);
            spectator.PendingRead = null;
        }

        private void PumpWorlds()
        {
            if (worldTask is not { IsCompletedSuccessfully: true }) return;
            byte[] bytes = worldTask.Result;
            foreach ((int peerId, Spectator spectator) in spectators)
            {
                if (spectator.WorldAsked is { } transfer)
                {
                    spectator.WorldAsked = null;
                    int peer = peerId;
                    spectator.WorldSender = new C3TransferSender(transfer, C3TransferKind.MatchWorld,
                        new MemoryStream(bytes, writable: false), bytes.Length,
                        (message, length) => TryConsumeUploadBytes(length) &&
                            transport!.SendTransfer(peer, message, length, paced: true));
                }

                spectator.WorldSender?.Update();
                if (spectator.WorldSender is { Done: true }) spectator.WorldSender = null;
            }
        }

        private void PumpStreams(C3SpectatorRecordingView view, double now)
        {
            List<int>? toReject = null;
            foreach ((int peerId, Spectator spectator) in spectators)
            {
                if (!spectator.StreamActive) continue;
                ulong allowed = AllowedFor(spectator);
                bool streamEnded = matchDecided && allowed >= matchEndTick;

                if (spectator.ChunkSender != null)
                {
                    spectator.ChunkSender.Update();
                    if (spectator.ChunkSender.Done) spectator.ChunkSender = null;
                    continue;
                }

                if (spectator.PendingRead != null)
                {
                    if (!spectator.PendingRead.IsCompleted) continue;
                    Task<PreparedChunk?> done = spectator.PendingRead;
                    uint readReq = spectator.PendingReadRequestId;
                    spectator.PendingRead = null;
                    spectator.ReadCts?.Dispose();
                    spectator.ReadCts = null;
                    if (readReq != spectator.RequestId) continue;
                    if (done.IsCanceled) continue;
                    if (done.IsFaulted || done.Result is not { } prepared)
                    {
                        if (done.IsFaulted)
                            UnityEngine.Debug.LogWarning($"C3 spectator stream read failed: {done.Exception?.GetBaseException().Message}");
                        if (RecordReadFailure(spectator, now))
                        {
                            toReject ??= new List<int>();
                            toReject.Add(peerId);
                        }
                        continue;
                    }

                    spectator.ConsecutiveReadFailures = 0;
                    spectator.NextReadAfter = double.NegativeInfinity;
                    spectator.NextBatchSeq = prepared.NextBatchSeq;
                    spectator.AfterTickExclusive = prepared.AfterTickExclusive;
                    if (prepared.ClearedCheckpoint) spectator.PendingCheckpointTick = null;
                    if (prepared.Truncated)
                    {
                        spectator.WaitingForAllowedAdvance = true;
                        spectator.WaitForAllowedAfter = prepared.ReadAllowedTick;
                        spectator.CaughtUp = true;
                        spectator.NextChunkAt = now + ChunkCadenceSeconds;
                    }
                    else if (!prepared.ClearedCheckpoint &&
                        (!view.TryGetBatch(spectator.NextBatchSeq, out ulong nextFirst, out _) || nextFirst > allowed))
                    {
                        spectator.CaughtUp = true;
                        spectator.NextChunkAt = now + ChunkCadenceSeconds;
                    }

                    if (prepared.Packed.Length > 0) StartChunk(peerId, spectator, prepared.Packed);
                    continue;
                }

                if (now < spectator.NextReadAfter) continue;

                if (spectator.NeedBootstrap)
                {
                    try
                    {
                        byte[] packed = C3SpectatorChunkCodec.Pack(spectator.RequestId, C3SpectatorChunkKind.Bootstrap,
                            0, -1, view.Bootstrap);
                        spectator.NeedBootstrap = false;
                        spectator.ConsecutiveReadFailures = 0;
                        StartChunk(peerId, spectator, packed);
                    }
                    catch (Exception exception)
                    {
                        UnityEngine.Debug.LogWarning($"C3 spectator bootstrap pack failed: {exception.Message}");
                        if (RecordReadFailure(spectator, now))
                        {
                            toReject ??= new List<int>();
                            toReject.Add(peerId);
                        }
                    }
                    continue;
                }

                if (Volatile.Read(ref activeReads) >= MaximumConcurrentReads) continue;

                if (spectator.PendingCheckpointTick is { } checkpointTick)
                {
                    if (checkpointTick > allowed) continue;
                    uint req = spectator.RequestId;
                    int nextSeq = spectator.NextBatchSeq;
                    string path = view.ArchivePath;
                    var cts = new CancellationTokenSource();
                    spectator.ReadCts = cts;
                    spectator.PendingReadRequestId = req;
                    CancellationToken token = cts.Token;
                    Interlocked.Increment(ref activeReads);
                    spectator.PendingRead = Task.Run(() =>
                    {
                        try { return ReadCheckpoint(path, req, checkpointTick, allowed, nextSeq, token); }
                        finally { Interlocked.Decrement(ref activeReads); }
                    });
                    continue;
                }

                if (spectator.WaitingForAllowedAdvance && allowed <= spectator.WaitForAllowedAfter) continue;
                if (spectator.CaughtUp && now < spectator.NextChunkAt) continue;

                while (view.TryGetBatch(spectator.NextBatchSeq, out ulong batchFirst, out ulong batchLast) &&
                    batchFirst <= allowed && spectator.AfterTickExclusive is { } after && batchLast <= after)
                {
                    spectator.NextBatchSeq++;
                    spectator.AfterTickExclusive = null;
                }

                if (view.TryGetBatch(spectator.NextBatchSeq, out ulong firstTick, out _) && firstTick <= allowed)
                {
                    spectator.WaitingForAllowedAdvance = false;
                    uint req = spectator.RequestId;
                    int seq = spectator.NextBatchSeq;
                    ulong? after = spectator.AfterTickExclusive;
                    string path = view.ArchivePath;
                    var cts = new CancellationTokenSource();
                    spectator.ReadCts = cts;
                    spectator.PendingReadRequestId = req;
                    CancellationToken token = cts.Token;
                    BatchReadsStarted++;
                    Interlocked.Increment(ref activeReads);
                    spectator.PendingRead = Task.Run(() =>
                    {
                        try { return ReadBatch(path, req, seq, after, allowed, token); }
                        finally { Interlocked.Decrement(ref activeReads); }
                    });
                    continue;
                }

                if (streamEnded && !spectator.EndSent)
                {
                    spectator.EndSent = true;
                    ulong[] checkpoints = view.CheckpointTicks(allowed);
                    transport!.SendOutOfBand(peerId, C3SpectatorStatusCodec.Packet(
                        new C3SpectatorStatus(allowed, matchEnded: true, checkpoints)));
                }
            }

            if (toReject != null)
                foreach (int peerId in toReject) Reject(peerId, C3SpectatorRejectReason.Unavailable);
        }

        private static bool RecordReadFailure(Spectator spectator, double now)
        {
            spectator.ConsecutiveReadFailures++;
            if (spectator.ConsecutiveReadFailures >= MaximumReadFailures) return true;
            double backoff = Math.Min(8.0, 0.25 * (1 << Math.Min(5, spectator.ConsecutiveReadFailures - 1)));
            spectator.NextReadAfter = now + backoff;
            return false;
        }

        private void StartChunk(int peerId, Spectator spectator, byte[] packed)
        {
            uint transfer = nextTransferId++;
            if (nextTransferId == 0) nextTransferId = 1;
            int peer = peerId;
            spectator.ChunkSender = new C3TransferSender(transfer, C3TransferKind.SpectatorChunk,
                new MemoryStream(packed, writable: false), packed.Length,
                (message, length) => TryConsumeUploadBytes(length) &&
                    transport!.SendTransfer(peer, message, length, paced: true));
            spectator.ChunkSender.Update();
            if (spectator.ChunkSender.Done) spectator.ChunkSender = null;
        }

        private PreparedChunk? ReadCheckpoint(string path, uint requestId, ulong checkpointTick, ulong allowed,
            int nextSeq, CancellationToken token)
        {
            if (token.IsCancellationRequested) return null;
            byte[]? raw = ReadStored(path, checked((long)checkpointTick), checkpoint: true, token);
            if (raw == null || token.IsCancellationRequested) return null;
            byte[] filtered = C3SpectatorFeedFilter.FilterCheckpoint(raw, allowed);
            if (token.IsCancellationRequested) return null;
            byte[] packed = C3SpectatorChunkCodec.Pack(requestId, C3SpectatorChunkKind.Checkpoint,
                checkpointTick, -1, filtered);
            return new PreparedChunk(requestId, packed, nextSeq, afterTickExclusive: null,
                clearedCheckpoint: true, truncated: false, readAllowedTick: allowed);
        }

        private PreparedChunk? ReadBatch(string path, uint requestId, int seq, ulong? afterTickExclusive,
            ulong allowed, CancellationToken token)
        {
            if (token.IsCancellationRequested) return null;
            byte[]? raw = ReadStored(path, seq, checkpoint: false, token);
            if (raw == null || token.IsCancellationRequested) return null;
            byte[]? filtered = C3SpectatorFeedFilter.FilterBatch(raw, afterTickExclusive, allowed,
                out ulong lastKeptTick, out bool truncated);
            if (token.IsCancellationRequested) return null;
            if (filtered == null)
            {
                if (truncated)
                    return new PreparedChunk(requestId, Array.Empty<byte>(), seq, afterTickExclusive,
                        clearedCheckpoint: false, truncated: true, readAllowedTick: allowed);
                return new PreparedChunk(requestId, Array.Empty<byte>(), seq + 1, afterTickExclusive: null,
                    clearedCheckpoint: false, truncated: false, readAllowedTick: allowed);
            }

            byte[] packed = C3SpectatorChunkCodec.Pack(requestId, C3SpectatorChunkKind.Batch, lastKeptTick, seq, filtered);
            return truncated
                ? new PreparedChunk(requestId, packed, seq, lastKeptTick,
                    clearedCheckpoint: false, truncated: true, readAllowedTick: allowed)
                : new PreparedChunk(requestId, packed, seq + 1, afterTickExclusive: null,
                    clearedCheckpoint: false, truncated: false, readAllowedTick: allowed);
        }

        private byte[]? ReadStored(string path, long key, bool checkpoint, CancellationToken token)
        {
            lock (readerGate)
            {
                if (stopped || token.IsCancellationRequested) return null;
                readerDb ??= new C3MatchDatabase(path, liveReader: true);
                decompressor ??= C3MatchContainer.NewDecompressor();
                return checkpoint ? valuePacks.ReadCheckpoint(readerDb, decompressor, key)
                    : valuePacks.Read(readerDb, decompressor, key);
            }
        }
    }
}
