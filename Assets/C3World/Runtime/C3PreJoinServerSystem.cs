// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Unity.Entities;
using C3Net;

namespace C3World
{
    // A server connection that asked for the match status before joining
    // (C3PreJoinServerSystem). The unjoined timeout leaves it alone.
    internal struct C3PreJoinConnection : IComponentData
    {
    }

    // Pre-join connections: a connection becomes one
    // with its first MatchProbe, and stays one while it keeps probing within
    // the idle timeout, up to MaximumConnections at once. It is no player:
    // it holds no seat and the start hold never waits for it. It gets the
    // match status at once and then once a second, the seat of the
    // credential it presented included; a probe without one gets public
    // status only. It may give that seat up (MatchLeave), or join over the
    // same connection, which ends its pre-join state, after fetching the
    // match's world (ServeWorld). Runs in the initialization group, so it
    // also runs while the match is paused.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(InitializationSystemGroup))]
    [UpdateAfter(typeof(C3NetworkTransportSystem))]
    public partial class C3PreJoinServerSystem : SystemBase
    {
        public const int MaximumConnections = 16;
        public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan StatusInterval = TimeSpan.FromSeconds(1);

        private sealed class Watcher
        {
            public double LastProbe;
            public C3JoinCredential Credential;
            // The transfer id it asked for the world under, until the world
            // is made; then the world on its way, on the transfer lane.
            public uint? WorldAsked;
            public C3TransferSender? World;
        }

        // By peer; the credentials stay here, never on an entity.
        private readonly Dictionary<int, Watcher> watchers = new();
        private readonly List<int> ended = new();
        private C3NetworkTransportSystem? transport;
        private C3MatchPlayersServer? players;
        private C3MatchControlServer? control;
        private C3MapState? map;
        private double lastStatus = double.NegativeInfinity;
        private EntityQuery clocks;
        private Func<Task<byte[]>>? serve;
        private Task<byte[]>? world;

        internal TimeSpan IdleTimeout { get; set; } = DefaultIdleTimeout;

        // Seconds; tests replace it.
        internal Func<double> Clock { get; set; } = () =>
            System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

        internal int Count => watchers.Count;

        internal void Configure(C3MatchPlayersServer matchPlayers, C3MatchControlServer matchControl, C3MapState mapState)
        {
            players = matchPlayers;
            control = matchControl;
            map = mapState;
            map.TerrainChanged += OnTerrainChanged;
            transport = World.GetExistingSystemManaged<C3NetworkTransportSystem>();
            transport.Handle(C3Packets.Probe, OnProbe);
            transport.Handle(C3Packets.Leave, OnLeave);
            transport.PeerDisconnected += OnPeerDisconnected;
            transport.Handle(C3Packets.WorldRequest, OnWorldRequest);
        }

        // The match's starting world (C3SavedGame.WorldCopy), made at the
        // first request.
        internal void ServeWorld(Func<Task<byte[]>> starting) => serve = starting;

        // What makes the world now; a test wraps it.
        internal Func<Task<byte[]>>? Serving => serve;

        // The editor's brush changed the terrain: the next request gets a
        // world made after it.
        private void OnTerrainChanged() => world = null;

        protected override void OnCreate()
        {
            clocks = GetEntityQuery(ComponentType.ReadOnly<C3SimulationClock>());
        }

        protected override void OnDestroy()
        {
            if (map != null) map.TerrainChanged -= OnTerrainChanged;
            if (transport == null) return;
            transport.Unhandle(C3Packets.Probe, OnProbe);
            transport.Unhandle(C3Packets.Leave, OnLeave);
            transport.PeerDisconnected -= OnPeerDisconnected;
            transport.Unhandle(C3Packets.WorldRequest, OnWorldRequest);
        }

        protected override void OnUpdate()
        {
            if (players == null || watchers.Count == 0) return;
            double now = Clock();
            ended.Clear();
            foreach ((int peerId, Watcher watcher) in watchers)
            {
                if (players.IsJoined(peerId) || now - watcher.LastProbe >= IdleTimeout.TotalSeconds) ended.Add(peerId);
            }

            foreach (int peerId in ended)
            {
                watchers.Remove(peerId);
                if (players.IsJoined(peerId))
                {
                    // Joined: the match connection it became plays on.
                    UnityEngine.Debug.Log($"C3 peer {peerId} joined over its pre-join connection.");
                    if (transport!.TryGetConnection(peerId, out Entity connection))
                        EntityManager.RemoveComponent<C3PreJoinConnection>(connection);
                }
                else
                {
                    UnityEngine.Debug.Log($"C3 peer {peerId} stopped asking for the match status.");
                    transport!.Disconnect(peerId,
                        C3JoinRejectedCodec.Packet(new C3JoinRejected(C3JoinRejectReason.Timeout)));
                }
            }

            SendWorldChunks();
            if (now - lastStatus < StatusInterval.TotalSeconds) return;
            lastStatus = now;
            foreach ((int peerId, Watcher watcher) in watchers) SendStatus(peerId, watcher.Credential);
        }

        private void OnProbe(int peerId, in C3MatchProbe message)
        {
            if (!transport!.TryGetConnection(peerId, out Entity connection)) return;
            if (watchers.TryGetValue(peerId, out Watcher watcher))
            {
                watcher.LastProbe = Clock();
                watcher.Credential = message.Credential;
                return;
            }

            if (watchers.Count >= MaximumConnections)
            {
                UnityEngine.Debug.LogWarning($"C3 peer {peerId} asked for the match status past the pre-join cap.");
                transport.Disconnect(peerId, C3JoinRejectedCodec.Packet(new C3JoinRejected(C3JoinRejectReason.Busy)));
                return;
            }

            watchers.Add(peerId, new Watcher { LastProbe = Clock(), Credential = message.Credential });
            UnityEngine.Debug.Log($"C3 peer {peerId} watches the match before joining.");
            EntityManager.AddComponent<C3PreJoinConnection>(connection);
            SendStatus(peerId, message.Credential);
        }

        // A playing connection leaves by disconnecting, its seat kept, or
        // gives up its own seat only.
        private void OnLeave(int peerId, in C3MatchLeave message)
        {
            if (players!.IsJoined(peerId) && !players.Plays(peerId, message.Credential)) return;
            players.Release(message.Credential);
            if (watchers.TryGetValue(peerId, out Watcher watcher))
            {
                watcher.LastProbe = Clock();
                SendStatus(peerId, message.Credential);
            }
        }

        private void OnPeerDisconnected(int peerId) => watchers.Remove(peerId);

        // A seated credential gets the world, from its start on every
        // request; any other is rejected. A world that could not be made is
        // made again for the next request.
        private void OnWorldRequest(int peerId, in C3MatchWorldRequest request)
        {
            if (!watchers.TryGetValue(peerId, out Watcher watcher)) return;
            watcher.LastProbe = Clock();
            watcher.World = null;
            watcher.WorldAsked = null;
            bool seated = players!.SeatOf(request.Credential) is C3MatchSeat.Free or C3MatchSeat.Taken;
            if (seated) world ??= serve?.Invoke();
            if (seated && world != null)
            {
                watcher.WorldAsked = request.Transfer;
                return;
            }

            transport!.SendOutOfBand(peerId,
                C3JoinRejectedCodec.Packet(new C3JoinRejected(C3JoinRejectReason.UnknownCredential)));
        }

        // A task's failure without the AggregateException around it.
        internal static Exception Unwrapped(Exception failure) =>
            failure is AggregateException aggregate ? aggregate.Flatten().InnerException ?? failure : failure;

        // The cause of a world that could not be made, its inner errors
        // included: a wrapper's message alone names no cause.
        internal static string Cause(Exception failure)
        {
            var causes = new List<string>();
            for (Exception? cause = Unwrapped(failure); cause != null; cause = cause.InnerException)
                causes.Add(cause.Message);
            return string.Join(" ", causes);
        }

        private void SendWorldChunks()
        {
            if (world is { IsFaulted: true } or { IsCanceled: true })
            {
                // The ones waiting for it hear so at once, and ask again.
                Exception failure = (Exception?)world.Exception ?? new OperationCanceledException("The world was not made.");
                UnityEngine.Debug.LogError($"C3 server could not make the match's world for its joiners: {Cause(failure)}");
                UnityEngine.Debug.LogException(Unwrapped(failure));
                world = null;
                foreach ((int peerId, Watcher watcher) in watchers)
                {
                    if (watcher.WorldAsked == null) continue;
                    watcher.WorldAsked = null;
                    transport!.SendOutOfBand(peerId,
                        C3JoinRejectedCodec.Packet(new C3JoinRejected(C3JoinRejectReason.WorldUnavailable)));
                }
                return;
            }

            if (world is not { IsCompletedSuccessfully: true }) return;
            byte[] bytes = world.Result;
            foreach ((int peerId, Watcher watcher) in watchers)
            {
                if (watcher.WorldAsked is { } transfer)
                {
                    watcher.WorldAsked = null;
                    int peer = peerId;
                    watcher.World = new C3TransferSender(transfer, C3TransferKind.MatchWorld,
                        new MemoryStream(bytes, writable: false), bytes.Length,
                        (message, length) => transport!.SendTransfer(peer, message, length, paced: true));
                }

                watcher.World?.Update();
                if (watcher.World is { Done: true }) watcher.World = null;
            }
        }

        private void SendStatus(int peerId, C3JoinCredential credential)
        {
            C3RosterView roster = players!.Roster;
            int connected = 0;
            foreach (C3RosterPlayer player in roster.Players) connected += player.Connected ? 1 : 0;
            C3SimulationClock clock = clocks.GetSingleton<C3SimulationClock>();
            transport!.SendOutOfBand(peerId, C3MatchStatusCodec.Packet(new C3MatchStatus(
                (uint)(clock.Tick / Math.Max(1u, clock.TicksPerSecond)), control!.IsPaused, control.HoldingStart,
                roster.Players.Count, connected, players.SeatOf(credential), players.MayStopServer(credential))));
        }
    }
}
