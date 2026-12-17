// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace C3Lobby
{
    // A block request belongs to the account and can outlive the stream that sent it.
    internal sealed class C3UserBlocks : IDisposable
    {
        private readonly Uri server;
        private readonly string coordinatorToken;
        private readonly CancellationTokenSource lifetime = new();
        private CancellationTokenSource? fallback;
        private C3CentralClient? stream;
        private long? pending;

        internal C3UserBlocks(C3CentralClient client)
        {
            server = client.Server;
            coordinatorToken = client.CoordinatorToken;
            Token = client.Token;
        }

        internal string Token { get; }
        internal IReadOnlyList<C3CentralEvent> OfflineHistory { get; private set; } = Array.Empty<C3CentralEvent>();
        internal event Action? OfflineHistoryReceived;

        internal void Connect(C3CentralClient client)
        {
            fallback?.Cancel();
            OfflineHistory = Array.Empty<C3CentralEvent>();
            stream = client;
            client.ChatHistoryReceived += Acknowledge;
        }

        private void Acknowledge()
        {
            if (stream?.SnapshotBlockRevision >= pending) pending = null;
        }

        internal void Disconnect()
        {
            stream!.ChatHistoryReceived -= Acknowledge;
            stream = null;
            if (pending.HasValue) _ = RefreshOfflineAsync();
        }

        public void Dispose()
        {
            lifetime.Cancel();
            OfflineHistory = Array.Empty<C3CentralEvent>();
            if (stream != null) stream.ChatHistoryReceived -= Acknowledge;
            stream = null;
        }

        internal Task BlockAsync(long messageId) =>
            BlockAsync(new JObject { ["messageId"] = messageId });

        internal Task BlockAsync(string roomId, string memberId) =>
            BlockAsync(new JObject { ["roomId"] = roomId, ["memberId"] = memberId });

        private async Task BlockAsync(JObject body)
        {
            var started = stream;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            deadline.CancelAfter(C3CoordinatorApi.Http.Timeout);
            var (_, headers) = await C3CoordinatorApi.SendJsonAsync(server, coordinatorToken, "blocks",
                HttpMethod.Post, body, Token, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            if (!headers.TryGetValues("X-Block-Revision", out var revisions) ||
                !long.TryParse(revisions.Single(), NumberStyles.None, CultureInfo.InvariantCulture, out long revision))
                throw new C3CoordinatorAuthResponseException("Missing block revision.");

            pending = Math.Max(pending ?? 0, revision);
            if (stream == null)
            {
                _ = RefreshOfflineAsync();
                return;
            }
            // An old response cannot set the new connection's revision floor.
            if (started == stream) stream.ExpectBlockRevision(revision);
            Acknowledge();
        }

        private async Task RefreshOfflineAsync()
        {
            fallback?.Cancel();
            using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            fallback = request;
            request.CancelAfter(C3CoordinatorApi.Http.Timeout);
            try
            {
                var json = await C3CoordinatorApi.CallAsync(server, coordinatorToken, "snapshot",
                    HttpMethod.Get, null, Token, request.Token);
                if (request.IsCancellationRequested || stream != null ||
                    (json.Value<long?>("blockRevision") ?? 0) < pending) return;

                var messages = json["messages"]?.ToObject<C3CentralEvent[]>() ?? Array.Empty<C3CentralEvent>();
                foreach (var line in messages) line.StripStaffFields();
                pending = null;
                OfflineHistory = messages;
                OfflineHistoryReceived?.Invoke();
            }
            catch (Exception) when (request.IsCancellationRequested) { }
            catch (Exception exception)
            {
                Debug.LogWarning($"C3 online: could not refresh offline chat: {exception.Message}");
            }
            finally
            {
                if (fallback == request) fallback = null;
            }
        }

        internal static string FailureKey(Exception error) => error switch
        {
            C3CoordinatorRequestException { Status: HttpStatusCode.BadRequest, Message: "cannot block guests" }
                => "@ui.blocks.guest",
            C3CoordinatorRequestException { Status: HttpStatusCode.Conflict } => "@ui.blocks.limit",
            C3CoordinatorRequestException { Status: HttpStatusCode.NotFound or HttpStatusCode.BadRequest }
                => "@ui.blocks.unavailable",
            C3SignInRequiredException or C3CoordinatorRequestException { Status: HttpStatusCode.Forbidden }
                => "@ui.blocks.sign_in",
            _ => "@ui.blocks.failed"
        };
    }
}
