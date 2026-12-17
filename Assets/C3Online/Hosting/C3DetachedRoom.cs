// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Threading;
using System.Threading.Tasks;
using C3Lobby;
using C3Net;
using C3Runtime;
using UnityEngine;
using UnityEngine.Scripting;

namespace C3Presentation
{
    // An online player-hosted match's server once its host left: its host's room ended with the host, and the
    // server creates it again as a room server with a secret of its own, as a
    // hosted room's server does, listed with the host's started summary. Its
    // players and the host come back to it as members, and their ICE signals
    // reach the match server through it. The match never needs it: a lost
    // presence or room comes back with backoff, and a refusal (the
    // coordinator still holds the host's room) is tried again, until the
    // server ends.
    [Preserve]
    internal sealed class C3DetachedRoom : MonoBehaviour
    {
        private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(1);
        private static readonly TimeSpan MaximumReconnectDelay = TimeSpan.FromSeconds(8);
        private static readonly TimeSpan ReconnectTimeout = TimeSpan.FromSeconds(20);
        // A room that held this long was back for real: the backoff starts
        // over. One the coordinator drops sooner keeps backing off.
        private static readonly TimeSpan HeldRoom = TimeSpan.FromSeconds(30);

        private readonly C3Backoff backoff = new(ReconnectDelay, MaximumReconnectDelay);
        // A room server's nickname and key: room servers have nicknames of
        // their own, and a fresh one never takes another server's.
        private readonly string nickname = "room-" + Guid.NewGuid().ToString("N")[..8];
        private readonly string key = Guid.NewGuid().ToString("N");
        private string secret = string.Empty;
        private string credential = string.Empty;
        private string passwordHash = string.Empty;
        private Uri server = null!;
        private string room = string.Empty;
        private string summary = string.Empty;
        private C3CentralClient? presence;
        private C3OnlineRoom? online;
        private C3Process process = null!;
        private C3PeerSignals signals = null!;
        private Action<C3MatchReportDestination>? reportThrough;

        // The headless host's way to take its host's room over (C3HeadlessHost).
        internal static C3TakeOverRoom TakeOverRoom(
            C3Process process) =>
            (server, room, summary, credential, secret, passwordHash, signals, reportThrough, cancellationToken) =>
                TakeOver(process, server, room, summary, credential, secret, passwordHash, signals, reportThrough, cancellationToken);

        private static Task TakeOver(C3Process process, Uri server, string room, string summary, string credential,
            string secret, string passwordHash, C3PeerSignals signals, Action<C3MatchReportDestination>? reportThrough,
            CancellationToken cancellationToken)
        {
            C3DetachedRoom detached = new GameObject(nameof(C3DetachedRoom)).AddComponent<C3DetachedRoom>();
            DontDestroyOnLoad(detached.gameObject);
            detached.process = process;
            detached.signals = signals;
            detached.server = server;
            detached.room = room;
            detached.summary = summary;
            detached.credential = credential;
            detached.passwordHash = passwordHash;
            detached.reportThrough = reportThrough;
            detached.secret = secret;
            return detached.RunAsync(cancellationToken);
        }

        // Completes once the room is closed, its close sent, after cancellation.
        private async Task RunAsync(CancellationToken cancellationToken)
        {
            try
            {
                await HostAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Its quit only waits on this task: nobody else would see it.
                Debug.LogException(exception);
            }
            finally
            {
                presence?.Dispose();
                presence = null;
                if (online != null) await online.Room.CloseAsync();
            }
        }

        private async Task HostAsync(CancellationToken cancellationToken)
        {
            using CancellationTokenSource lifetime =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, destroyCancellationToken);
            Debug.Log($"C3 server takes its host's room {room} over.");
            while (!lifetime.IsCancellationRequested)
            {
                using CancellationTokenSource attempt = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                attempt.CancelAfter(ReconnectTimeout);
                try
                {
                    if (presence is not { IsClosed: false })
                    {
                        presence?.Dispose();
                        presence = null;
                        presence = await ConnectPresenceAsync(attempt.Token);
                    }

                    if (online == null)
                    {
                        online = await C3OnlineRoom.JoinAsync(presence, room, create: true,
                            C3RoomPeers.OfMatchServer(signals), attempt.Token, secret, initialSummary: summary,
                            passwordHash: passwordHash);
                    }
                    else if (online.Room.IsClosed)
                    {
                        await online.RejoinAsync(presence, attempt.Token);
                    }

                    // The room was created again, or the coordinator lost what
                    // it listed: the summary goes again.
                    online.Room.PublishSummary(summary);
                    reportThrough?.Invoke(online.Room.MatchReports());
                    Debug.Log($"C3 server hosts room {room} as {presence.Nickname}.");
                    float joinedAt = Time.realtimeSinceStartup;
                    while (!presence.IsClosed && !online.Room.IsClosed)
                        await Awaitable.NextFrameAsync(lifetime.Token);
                    if (Time.realtimeSinceStartup - joinedAt >= HeldRoom.TotalSeconds) backoff.Reset();
                    Debug.LogWarning($"C3 server lost room {room}; reconnecting.");
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    // A refusal too: the coordinator may still hold the host's
                    // room, which ends once it sees the host gone.
                    Debug.LogWarning($"C3 server cannot host room {room} ({exception.Message}); " +
                        $"next try in about {backoff.Next.TotalSeconds:0}s.");
                }

                try
                {
                    await backoff.WaitAsync(lifetime.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        private async Task<C3CentralClient> ConnectPresenceAsync(CancellationToken cancellationToken)
        {
            C3CentralClient client = await C3CentralClient.ConnectAsync(
                server, process.Config.Server.CoordinatorToken, nickname, key, cancellationToken, roomServer: true, hostingCredential: credential);
            try
            {
                while (!client.Welcomed)
                {
                    if (client.IsClosed) throw new InvalidOperationException("presence closed");
                    client.Update();
                    await Awaitable.NextFrameAsync(cancellationToken);
                }
            }
            catch
            {
                client.Dispose();
                throw;
            }

            return client;
        }

        private void Update()
        {
            presence?.Update();
            online?.Update();
        }

        private void OnDestroy()
        {
            online?.Dispose();
            presence?.Dispose();
        }
    }
}
