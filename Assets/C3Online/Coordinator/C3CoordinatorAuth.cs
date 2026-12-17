// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace C3Lobby
{
    // An account session on one coordinator; Expires in Unix milliseconds.
    public sealed class C3CoordinatorSession
    {
        public C3CoordinatorSession(string session, long expires, C3ChatRole role = C3ChatRole.None)
        {
            Session = session;
            Expires = expires;
            Role = role;
        }

        public C3ChatRole Role { get; }
        public string Session { get; }
        public long Expires { get; }
    }

    // The coordinator turned the session away, or the sign-in attempt ended:
    // sign in again.
    public sealed class C3SignInRequiredException : Exception
    {
        public C3SignInRequiredException(string message)
            : base(message) { }
    }

    public sealed class C3AccountBannedException : Exception
    {
        public C3AccountBannedException(string message)
            : base(message) { }
    }

    // The coordinator answered sign-in with something this game cannot read.
    public sealed class C3CoordinatorAuthResponseException : Exception
    {
        public C3CoordinatorAuthResponseException(string message, Exception? inner = null)
            : base(message, inner) { }
    }

    // Sign-in on a coordinator that requires it: the
    // player signs in in the system browser, on the coordinator's page that
    // offers its providers, and approves the device explicitly. Its private
    // device code stays in this process; the browser sees only the user code.
    public static partial class C3CoordinatorAuth
    {
        // The browser has its own sign-in; no game credential belongs in this URL.
        public static Uri AccountPage(Uri server) => new(C3CoordinatorApi.Root(server), "account");

        private static readonly HttpClient Http = C3CoordinatorApi.Http;

        // The longest operator text and image the sign-in view takes.
        public const int MaximumTextLength = 200;
        private const int MaximumThumbnailBytes = 1 << 20;

        // Whether the coordinator needs a signed-in player and how many
        // providers its page offers, with the operator's optional sign-in
        // text and thumbnail, both untrusted: dropped unless plain and short,
        // or an HTTPS (HTTP on localhost) URL.
        public sealed class Metadata
        {
            public Metadata(
                bool required,
                int providers,
                string? text,
                Uri? thumbnail,
                DeviceAuthorization? device
            )
            {
                Required = required;
                Providers = providers;
                Text = text;
                Thumbnail = thumbnail;
                Device = device;
            }

            public bool Required { get; }
            public int Providers { get; }
            public string? Text { get; }
            public Uri? Thumbnail { get; }
            public DeviceAuthorization? Device { get; }
        }

        public static async Task<Metadata> MetadataAsync(
            Uri server,
            string coordinatorToken,
            CancellationToken cancellationToken
        )
        {
            JObject json = await C3CoordinatorApi.CallAsync(
                server,
                coordinatorToken,
                "me",
                HttpMethod.Get,
                null,
                null,
                cancellationToken
            );
            if (json.Value<bool?>("initialized") != true)
                throw new C3CoordinatorAuthResponseException(
                    "The coordinator has not completed setup."
                );
            bool required =
                json.Value<bool?>("authRequired")
                ?? throw new C3CoordinatorAuthResponseException(
                    "This coordinator does not expose the supported game API."
                );
            string? text = json.Value<string>("signInText");
            if (
                text != null
                && (
                    text.Length > MaximumTextLength
                    || text.Any(char.IsControl)
                    || text.Trim().Length == 0
                )
            )
                text = null;
            Uri? thumbnail =
                Uri.TryCreate(json.Value<string>("thumbnail"), UriKind.Absolute, out Uri url)
                && Secure(url)
                    ? url
                    : null;
            return new Metadata(
                required,
                required ? (json["providers"] as JArray)?.Count ?? 0 : 0,
                text,
                thumbnail,
                required
                    ? new DeviceAuthorization(
                        "C3 Unity",
                        C3CoordinatorApi.Endpoint(server, "device"),
                        C3CoordinatorApi.Endpoint(server, "device/token")
                    )
                    : null
            );
        }

        // The operator's sign-in image, at most 1 MiB of PNG or JPEG; null
        // for anything else. The caller decodes it.
        public static async Task<byte[]?> ThumbnailAsync(
            Uri url,
            CancellationToken cancellationToken
        )
        {
            if (!Secure(url))
                return null;
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using HttpResponseMessage response = await Http.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken
            );
            if (
                !response.IsSuccessStatusCode
                || response.Content.Headers.ContentLength > MaximumThumbnailBytes
            )
                return null;
            using Stream body = await response.Content.ReadAsStreamAsync();
            using var bytes = new MemoryStream();
            byte[] buffer = new byte[16384];
            int read;
            while ((read = await body.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) > 0)
            {
                if (bytes.Length + read > MaximumThumbnailBytes)
                    return null;
                bytes.Write(buffer, 0, read);
            }

            byte[] image = bytes.ToArray();
            // Sized from the header before anything decodes it: a small file
            // can still claim a huge picture.
            return
                Size(image) is var (width, height)
                && width is > 0 and <= MaximumThumbnailSide
                && height is > 0 and <= MaximumThumbnailSide
                ? image
                : null;
        }

        public const int MaximumThumbnailSide = 2048;

        // A PNG's or baseline/progressive JPEG's pixel size; null for anything else.
        private static (int width, int height)? Size(byte[] image)
        {
            int Read16(int at) => image[at] << 8 | image[at + 1];
            if (
                image.Length >= 24
                && image[0] == 0x89
                && image[1] == 'P'
                && image[2] == 'N'
                && image[3] == 'G'
            )
                return (Read16(16) << 16 | Read16(18), Read16(20) << 16 | Read16(22));
            if (image.Length < 4 || image[0] != 0xFF || image[1] != 0xD8)
                return null;
            int index = 2;
            while (index + 9 < image.Length)
            {
                if (image[index] != 0xFF)
                    return null;
                byte marker = image[index + 1];
                if (marker == 0xFF)
                {
                    index++;
                    continue;
                }

                if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
                    return (Read16(index + 7), Read16(index + 5));
                index += 2 + Read16(index + 2);
            }

            return null;
        }

        private static bool Secure(Uri url) =>
            url.UserInfo.Length == 0
            && (
                url.Scheme == Uri.UriSchemeHttps
                || url.Scheme == Uri.UriSchemeHttp && url.IsLoopback
            );

        // Native credentials do not rotate. Validate the saved token and read its authoritative expiry.
        public static async Task<C3CoordinatorSession> ValidateAsync(
            Uri server,
            string coordinatorToken,
            string session,
            CancellationToken cancellationToken
        )
        {
            JObject json = await C3CoordinatorApi.CallAsync(
                server,
                coordinatorToken,
                "session",
                HttpMethod.Get,
                null,
                session,
                cancellationToken
            );
            return new C3CoordinatorSession(session, json.Value<long>("expires"), C3ChatModeration.Role(json));
        }

        public static async Task LogoutAsync(
            Uri server,
            string coordinatorToken,
            string session,
            CancellationToken cancellationToken
        )
        {
            try
            {
                await C3CoordinatorApi.CallAsync(
                    server,
                    coordinatorToken,
                    "logout",
                    HttpMethod.Post,
                    new JObject(),
                    session,
                    cancellationToken
                );
            }
            catch (C3SignInRequiredException exception)
            {
                Debug.LogWarning(
                    $"C3 online: the coordinator had already ended the signed-out session: {exception.Message}"
                );
            }
        }
    }
}
