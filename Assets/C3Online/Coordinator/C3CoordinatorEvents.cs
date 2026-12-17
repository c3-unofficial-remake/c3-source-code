// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace C3Lobby
{
    // One streaming HTTP response. Only Update's owner dispatches the queued events.
    internal sealed class C3CoordinatorEvents : IDisposable
    {
        internal const int MaximumEventBytes = 4 * 1024 * 1024;
        private readonly CancellationTokenSource lifetime;
        private readonly HttpResponseMessage? response;
        private readonly ConcurrentQueue<C3CentralEvent> events = new();
        private volatile string? closeReason;
        private readonly SemaphoreSlim available = new(0);

        private C3CoordinatorEvents(HttpResponseMessage? response, CancellationToken cancellation)
        {
            this.response = response;
            lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        }

        internal static C3CoordinatorEvents Detached() => new(null, CancellationToken.None);

        internal void Receive(C3CentralEvent message)
        {
            events.Enqueue(message);
            available.Release();
        }

        // The reader publishes EOF after its last enqueue. Check the queue after
        // observing EOF so a frame arriving just after an empty read wins.
        internal string? CloseReason => closeReason is { } reason && events.IsEmpty ? reason : null;

        internal bool TryReceive(out C3CentralEvent message)
        {
            if (!events.TryDequeue(out message))
                return false;
            available.Wait(0);
            return true;
        }

        internal async Task<C3CentralEvent> NextAsync(CancellationToken cancellation)
        {
            while (true)
            {
                if (TryReceive(out C3CentralEvent message))
                    return message;
                if (CloseReason is { } reason)
                    throw new IOException(reason);
                await available.WaitAsync(cancellation);
            }
        }

        internal static async Task<C3CoordinatorEvents> ConnectAsync(
            Uri server,
            string coordinatorToken,
            string path,
            string token,
            CancellationToken cancellationToken
        )
        {
            using HttpRequestMessage request = C3CoordinatorApi.Request(
                HttpMethod.Get,
                server,
                coordinatorToken,
                path,
                token: token
            );
            request.Headers.Accept.ParseAdd("text/event-stream");
            HttpResponseMessage response = await C3CoordinatorApi.Http.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken
            );
            if (!response.IsSuccessStatusCode)
            {
                response.Dispose();
                if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                    throw new C3SignInRequiredException("The coordinator ended the game session.");
                if (C3CoordinatorUnavailableException.Is(response.StatusCode))
                    throw new C3CoordinatorUnavailableException(response);
                throw new HttpRequestException(
                    $"Coordinator event stream refused ({(int)response.StatusCode})."
                );
            }
            if (response.Content.Headers.ContentType?.MediaType != "text/event-stream")
            {
                response.Dispose();
                throw new C3CoordinatorAuthResponseException(
                    "Expected a coordinator event stream."
                );
            }
            var stream = new C3CoordinatorEvents(response, cancellationToken);
            _ = Task.Run(stream.ReadAsync);
            return stream;
        }

        private async Task ReadAsync()
        {
            try
            {
                using Stream body = await response!.Content.ReadAsStreamAsync();
                using CancellationTokenRegistration stop = lifetime.Token.Register(body.Dispose);
                await ReadAsync(
                    body,
                    (name, data) =>
                    {
                        JObject json = JObject.Parse(data);
                        json["type"] = name;
                        events.Enqueue(json.ToObject<C3CentralEvent>()!);
                        available.Release();
                    },
                    lifetime.Token
                );
                closeReason = "coordinator stream ended";
            }
            catch (Exception exception) when (lifetime.IsCancellationRequested)
            {
                closeReason = "closed";
                _ = exception;
            }
            catch (Exception exception)
            {
                UnityEngine.Debug.LogWarning($"C3 online: the coordinator's event stream failed: {exception}");
                closeReason = exception.Message;
            }
            finally
            {
                response?.Dispose();
                available.Release();
            }
        }

        internal static async Task ReadAsync(
            Stream body,
            Action<string, string> emit,
            CancellationToken cancellation
        )
        {
            byte[] buffer = new byte[16384];
            using var line = new MemoryStream();
            var data = new StringBuilder();
            string name = "message";
            int eventBytes = 0;
            int count;
            while ((count = await body.ReadAsync(buffer, 0, buffer.Length, cancellation)) != 0)
            {
                int offset = 0;
                while (offset < count)
                {
                    int newline = Array.IndexOf(buffer, (byte)'\n', offset, count - offset);
                    int end = newline < 0 ? count : newline;
                    line.Write(buffer, offset, end - offset);
                    if (line.Length + eventBytes > MaximumEventBytes)
                        throw new FormatException("Oversized coordinator event.");
                    offset = end + 1;
                    if (newline < 0)
                        continue;
                    string text = Encoding.UTF8.GetString(line.ToArray()).TrimEnd('\r');
                    int bytes = (int)line.Length;
                    line.SetLength(0);
                    if (text.Length == 0)
                    {
                        if (data.Length != 0)
                            emit(name, data.ToString(0, data.Length - 1));
                        data.Clear();
                        name = "message";
                        eventBytes = 0;
                    }
                    else if (text.StartsWith("event:", StringComparison.Ordinal))
                        name = Value(text, 6);
                    else if (text.StartsWith("data:", StringComparison.Ordinal))
                    {
                        data.Append(Value(text, 5)).Append('\n');
                        eventBytes += bytes;
                    }
                }
            }
        }

        private static string Value(string line, int start) =>
            line.Length > start && line[start] == ' ' ? line[(start + 1)..] : line[start..];

        public void Dispose()
        {
            closeReason ??= "closed";
            lifetime.Cancel();
            response?.Dispose();
        }
    }
}
