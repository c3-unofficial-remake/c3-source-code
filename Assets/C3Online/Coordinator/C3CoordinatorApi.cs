// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace C3Lobby
{
    public sealed class C3CoordinatorRequestException : Exception
    {
        public C3CoordinatorRequestException(
            HttpStatusCode status,
            string code,
            string message,
            Exception? inner = null
        )
            : base(message, inner)
        {
            Status = status;
            Code = code;
        }

        public HttpStatusCode Status { get; }
        public string Code { get; }
    }

    // The coordinator is down for now (a 502, 503 or 504, as while it restarts
    // behind its edge): worth another try later, never a refusal. RetryAfter:
    // when its Retry-After says to try again.
    public sealed class C3CoordinatorUnavailableException : HttpRequestException
    {
        public C3CoordinatorUnavailableException(HttpResponseMessage response)
            : base($"The coordinator is unavailable for now (HTTP {(int)response.StatusCode}).") =>
            RetryAfter = response.Headers.RetryAfter?.Delta;

        public TimeSpan? RetryAfter { get; }

        internal static bool Is(HttpStatusCode status) =>
            status is HttpStatusCode.BadGateway
                or HttpStatusCode.ServiceUnavailable
                or HttpStatusCode.GatewayTimeout;
    }

    // HTTP control/auth only. Room packets use the relay; community and auth events use SSE.
    internal static class C3CoordinatorApi
    {
        internal static readonly HttpClient Http = new(
            new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }
        )
        {
            Timeout = TimeSpan.FromSeconds(15),
        };

        // The coordinator token, on every request to the coordinator (never logged).
        internal const string TokenHeader = "X-C3-Coordinator-Token";

        // The coordinator refused this build's coordinator token, on HTTP or a room socket.
        internal const string TokenRefused = "coordinator_token";
        internal const string TokenRefusedText = "This build is not accepted by the coordinator.";

        internal static string UserAgent =>
            $"c3/{UnityEngine.Application.version} ({C3Build.Kind.ToString().ToLowerInvariant()}; {C3Build.Commit}; {UnityEngine.Application.platform})";

        internal static string SafeFailureMessage(Exception exception, params string[] secrets)
        {
            var cause = new StringBuilder(exception.Message);
            for (Exception? inner = exception.InnerException; inner != null; inner = inner.InnerException)
                cause.Append(": ").Append(inner.Message);

            string message = cause.ToString();
            foreach (string secret in secrets.Where(value => value.Length != 0).OrderByDescending(value => value.Length))
                message = message.Replace(secret, "[redacted]");
            return message;
        }

        internal static Uri Root(Uri server)
        {
            var root = new UriBuilder(server)
            {
                Path = server.AbsolutePath.TrimEnd('/') + "/",
                Query = string.Empty,
                Fragment = string.Empty,
                UserName = string.Empty,
                Password = string.Empty,
            };
            return root.Uri;
        }

        internal static Uri Endpoint(Uri server, string path) => new(Root(server), "api/" + path);

        // coordinatorToken: the process's coordinatorToken setting; empty
        // sends none.
        internal static HttpRequestMessage Request(
            HttpMethod method,
            Uri server,
            string coordinatorToken,
            string path,
            JObject? body = null,
            string? token = null,
            string? userAgent = null
        )
        {
            var request = new HttpRequestMessage(method, Endpoint(server, path));
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent ?? UserAgent);
            if (
                coordinatorToken.Length != 0
                && !request.Headers.TryAddWithoutValidation(TokenHeader, coordinatorToken)
            )
            {
                request.Dispose();
                throw new InvalidOperationException("Invalid coordinatorToken.");
            }
            if (token != null)
            {
                foreach (char c in token)
                    if (
                        !(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9')
                        && "._-~+/=".IndexOf(c) < 0
                    )
                    {
                        request.Dispose();
                        throw new InvalidOperationException("Invalid coordinator credential.");
                    }
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
            if (body != null)
                request.Content = new StringContent(
                    body.ToString(Formatting.None),
                    Encoding.UTF8,
                    "application/json"
                );
            return request;
        }

        internal static async Task<JObject> CallAsync(
            Uri server,
            string coordinatorToken,
            string path,
            HttpMethod method,
            JObject? body,
            string? token,
            CancellationToken cancellationToken
        )
        {
            var (json, _) = await SendJsonAsync(server, coordinatorToken, path, method, body, token, cancellationToken);
            return json;
        }

        internal static async Task<(JObject Json, HttpResponseHeaders Headers)> SendJsonAsync(
            Uri server,
            string coordinatorToken,
            string path,
            HttpMethod method,
            JObject? body,
            string? token,
            CancellationToken cancellationToken
        )
        {
            using HttpRequestMessage request = Request(method, server, coordinatorToken, path, body, token);
            using HttpResponseMessage response = await Http.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken
            );
            if (response.StatusCode == HttpStatusCode.SwitchingProtocols)
                throw new C3CoordinatorAuthResponseException(
                    "Expected coordinator JSON, received a protocol upgrade."
                );
            if (C3CoordinatorUnavailableException.Is(response.StatusCode))
                throw new C3CoordinatorUnavailableException(response);
            using Stream stream = await response.Content.ReadAsStreamAsync();
            using CancellationTokenRegistration stop = cancellationToken.Register(stream.Dispose);
            using var bytes = new MemoryStream();
            byte[] buffer = new byte[8192];
            int count;
            int limit = path == "snapshot" ? C3CoordinatorEvents.MaximumEventBytes : 256 * 1024;
            while (
                (count = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) != 0
            )
            {
                if (bytes.Length + count > limit)
                    throw new C3CoordinatorAuthResponseException("Oversized coordinator response.");
                bytes.Write(buffer, 0, count);
            }
            JObject json;
            try
            {
                json = JObject.Parse(Encoding.UTF8.GetString(bytes.ToArray()));
            }
            catch (JsonException exception)
            {
                throw new C3CoordinatorAuthResponseException(
                    "The coordinator's answer is not JSON.",
                    exception
                );
            }
            if (!response.IsSuccessStatusCode)
            {
                string message = json.Value<string>("error") ?? "Coordinator request failed.";
                string code =
                    json.Value<string>("code")
                    ?? (response.StatusCode == HttpStatusCode.NotFound ? "no_room" : "rejected");
                if (response.StatusCode == HttpStatusCode.Unauthorized)
                    throw new C3SignInRequiredException("The coordinator ended the game session.");
                if (code == "banned")
                    throw new C3AccountBannedException(message);
                if (code == TokenRefused)
                    message = TokenRefusedText;
                throw new C3CoordinatorRequestException(response.StatusCode, code, message);
            }
            return (json, response.Headers);
        }

        internal static async Task<C3CoordinatorSession> AnonymousAsync(
            Uri server,
            string coordinatorToken,
            string nickname,
            string key,
            bool roomServer,
            CancellationToken cancellationToken
        )
        {
            var body = new JObject { ["nickname"] = nickname, ["server"] = roomServer };
            body["key"] = key;
            return Session(
                await CallAsync(server, coordinatorToken, "guest", HttpMethod.Post, body, null, cancellationToken)
            );
        }

        internal static C3CoordinatorSession Session(JObject json) =>
            new(
                Text(json, "token"),
                json.Value<long?>("expires")
                    ?? throw new C3CoordinatorAuthResponseException("The session has no expiry."),
                C3ChatModeration.Role(json)
            );

        internal static string Text(JObject json, string key) =>
            json.Value<string>(key) is { Length: > 0 } value
                ? value
                : throw new C3CoordinatorAuthResponseException(
                    $"The coordinator's answer has no {key}."
                );
    }
}
