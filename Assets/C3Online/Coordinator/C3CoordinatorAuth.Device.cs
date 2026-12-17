// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace C3Lobby
{
    public enum C3DeviceAuthorizationFailure
    {
        Denied,
        Expired,
        InvalidGrant,
    }

    public sealed class C3DeviceAuthorizationException : Exception
    {
        public C3DeviceAuthorizationException(C3DeviceAuthorizationFailure failure, Exception? inner = null)
            : base($"Device authorization ended ({failure}).", inner) => Failure = failure;

        public C3DeviceAuthorizationFailure Failure { get; }
    }

    public static partial class C3CoordinatorAuth
    {
        public sealed class DeviceAuthorization
        {
            internal DeviceAuthorization(string clientId, Uri codeUri, Uri tokenUri)
            {
                ClientId = clientId;
                CodeUri = codeUri;
                TokenUri = tokenUri;
            }

            public string ClientId { get; }
            internal Uri CodeUri { get; }
            internal Uri TokenUri { get; }
        }

        public sealed class DeviceCode
        {
            internal DeviceCode(
                DeviceAuthorization authorization,
                string code,
                string userCode,
                Uri verificationUri,
                DateTimeOffset expires
            )
            {
                Authorization = authorization;
                Code = code;
                UserCode = userCode;
                VerificationUri = verificationUri;
                Expires = expires;
            }

            internal DeviceAuthorization Authorization { get; }
            internal string Code { get; }
            public string UserCode { get; }
            public Uri VerificationUri { get; }
            internal DateTimeOffset Expires { get; }
        }

        public static async Task<DeviceCode> RequestDeviceAsync(
            Uri server,
            string coordinatorToken,
            DeviceAuthorization authorization,
            CancellationToken cancellationToken
        )
        {
            JObject json = await C3CoordinatorApi.CallAsync(
                server,
                coordinatorToken,
                "device",
                HttpMethod.Post,
                new JObject { ["client"] = authorization.ClientId },
                null,
                cancellationToken
            );
            string token = C3CoordinatorApi.Text(json, "deviceToken");
            string code = C3CoordinatorApi.Text(json, "userCode");
            if (
                !Uri.TryCreate(
                    C3CoordinatorApi.Text(json, "verificationUrl"),
                    UriKind.Absolute,
                    out Uri verification
                )
                || verification.Scheme != server.Scheme
                || verification.IdnHost != server.IdnHost
                || verification.Port != server.Port
                || verification.UserInfo.Length != 0
                || verification.Fragment.Length != 0
                || !verification.AbsolutePath.StartsWith(
                    C3CoordinatorApi.Root(server).AbsolutePath,
                    StringComparison.Ordinal
                )
            )
                throw new C3CoordinatorAuthResponseException("Invalid device verification URL.");
            if (verification.Query != "?code=" + Uri.EscapeDataString(code))
                throw new C3CoordinatorAuthResponseException(
                    "Invalid public device code in verification URL."
                );
            long expires =
                json.Value<long?>("expires")
                ?? throw new C3CoordinatorAuthResponseException("Device approval has no expiry.");
            return new DeviceCode(
                authorization,
                token,
                code,
                verification,
                DateTimeOffset.FromUnixTimeMilliseconds(expires)
            );
        }

        // The network waits on SSE. The private device token is never placed in a URL.
        public static async Task<C3CoordinatorSession> AwaitDeviceAsync(
            Uri server,
            string coordinatorToken,
            DeviceCode code,
            CancellationToken cancellationToken
        )
        {
            using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            TimeSpan remaining = code.Expires - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new C3DeviceAuthorizationException(C3DeviceAuthorizationFailure.Expired);
            window.CancelAfter(remaining);
            try
            {
                using C3CoordinatorEvents events = await C3CoordinatorEvents.ConnectAsync(
                    server,
                    coordinatorToken,
                    "device/events",
                    code.Code,
                    window.Token
                );
                while (true)
                {
                    C3CentralEvent message = await events.NextAsync(window.Token);
                    if (message.type != "status")
                        continue;
                    switch (message.state)
                    {
                        case "pending":
                            continue;
                        case "approved":
                            JObject session = await C3CoordinatorApi.CallAsync(
                                server,
                                coordinatorToken,
                                "device/token",
                                HttpMethod.Post,
                                new JObject { ["deviceToken"] = code.Code },
                                null,
                                window.Token
                            );
                            return C3CoordinatorApi.Session(session);
                        case "denied":
                            throw new C3DeviceAuthorizationException(
                                C3DeviceAuthorizationFailure.Denied
                            );
                        case "expired":
                            throw new C3DeviceAuthorizationException(
                                C3DeviceAuthorizationFailure.Expired
                            );
                        default:
                            throw new C3DeviceAuthorizationException(
                                C3DeviceAuthorizationFailure.InvalidGrant
                            );
                    }
                }
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
            {
                throw new C3DeviceAuthorizationException(C3DeviceAuthorizationFailure.Expired, exception);
            }
            catch (C3CoordinatorRequestException exception)
                when (exception.Status
                        is HttpStatusCode.BadRequest
                            or HttpStatusCode.Conflict
                            or HttpStatusCode.NotFound
                )
            {
                throw new C3DeviceAuthorizationException(C3DeviceAuthorizationFailure.InvalidGrant, exception);
            }
        }
    }
}
