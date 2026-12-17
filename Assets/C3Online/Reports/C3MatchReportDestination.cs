// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using C3World;
using Newtonsoft.Json;
using UnityEngine;

namespace C3Lobby
{
    internal sealed class C3MatchReportDestination : IC3MatchReportTarget
    {
        // Behind the coordinator's edge a queue keeps a report until it lands;
        // a standalone coordinator needs these tries, about half a minute.
        private const int Attempts = 6;
        // The most a Retry-After makes it wait between two tries.
        private static readonly TimeSpan MaximumWait = TimeSpan.FromMinutes(1);
        private readonly Uri server;
        private readonly string coordinatorToken;
        private readonly string credential;
        private readonly string userAgent;

        internal C3MatchReportDestination(Uri server, string coordinatorToken, string credential, string room)
        {
            this.server = server;
            this.coordinatorToken = coordinatorToken;
            this.credential = credential;
            userAgent = C3CoordinatorApi.UserAgent;
            Room = room;
        }

        internal string Room { get; }

        public IC3ClientMatchReport Client(C3ClientSession session, IWorldSource source, WorldBootstrap world) =>
            new C3MatchReportClient(session, source, world, this);

        internal Task Send(Guid matchId, C3MatchReportEvent body, Task? after = null) => Task.Run(async () =>
        {
            if (after != null) await after.ConfigureAwait(false);
            // One id for every try: the coordinator records a report once.
            body.ReportId ??= Guid.NewGuid();
            C3MatchReportKind kind = body.Kind;
            string? json = null;
            string path = $"matches/{matchId:D}/events";
            for (int attempt = 0; attempt < Attempts; attempt++)
            {
                TimeSpan wait = TimeSpan.FromMilliseconds(500 << attempt);
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    using HttpRequestMessage request = C3CoordinatorApi.Request(
                        HttpMethod.Post, server, coordinatorToken, path, token: credential, userAgent: userAgent);
                    json ??= JsonConvert.SerializeObject(body);
                    request.Content = new StringContent(json, Encoding.UTF8, "application/json");
                    using HttpResponseMessage response = await C3CoordinatorApi.Http.SendAsync(
                        request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                    if (response.IsSuccessStatusCode) return;
                    int status = (int)response.StatusCode;
                    if (response.Headers.RetryAfter?.Delta is { } later && later > wait)
                        wait = later < MaximumWait ? later : MaximumWait;
                    // A report can reach the coordinator before the server's start
                    // (403, or 409 while the start is not stored yet); 429 and 5xx
                    // pass. Any other refusal stays one.
                    if (attempt == Attempts - 1 || (status < 500 && response.StatusCode is not
                        (HttpStatusCode.Conflict or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)))
                    {
                        Debug.LogWarning($"C3 match {matchId:D}: {kind} report failed (HTTP {status}).");
                        return;
                    }
                }
                catch (Exception exception)
                {
                    if (attempt == Attempts - 1 || exception is not (HttpRequestException or OperationCanceledException))
                    {
                        string cause = C3CoordinatorApi.SafeFailureMessage(exception, coordinatorToken, credential);
                        Debug.LogWarning($"C3 match {matchId:D}: {kind} report failed: {cause}");
                        return;
                    }
                }

                await Task.Delay(wait).ConfigureAwait(false);
            }
        });
    }
}
