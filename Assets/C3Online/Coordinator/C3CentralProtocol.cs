// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.Serialization;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using C3World;

namespace C3Lobby
{
    // Go OpenAPI HTTP/SSE control and the room relay contract.
    public static class C3CentralProtocol
    {
        // Close codes the coordinator's room relay closes a socket with on
        // purpose: another socket of the same member took over, a request was
        // refused, and the member was removed from the room (kicked).
        public const int CloseReplaced = 4001;
        public const int CloseRejected = 4003;
        public const int CloseKicked = 4011;

        // A hosted or started room whose host left: every member closes with it.
        public const int CloseRoomEnded = 4010;

        public static C3CentralEvent Decode(string json) => DecodeAs<C3CentralEvent>(json);

        public static T DecodeAs<T>(string json)
        {
            try
            {
                return JsonConvert.DeserializeObject<T>(json)
                    ?? throw new FormatException("Empty coordinator event.");
            }
            catch (JsonException exception)
            {
                throw new FormatException("Invalid coordinator event.", exception);
            }
        }

        // A joined or status event's room status, which both require.
        public static C3CentralRoomStatus RoomStatus(C3CentralEvent message) =>
            message.status
            ?? throw new FormatException($"The coordinator's {message.type} event has no status.");

        // One listing of a rooms or room event.
        public static C3CentralListing Listing(JObject listing)
        {
            JObject summary =
                listing["summary"] as JObject ?? throw new FormatException("Missing room summary.");
            JObject data =
                (summary["data"] as JObject)?.DeepClone() as JObject
                ?? throw new FormatException("Room preview is not published.");
            foreach (string field in new[] { "name", "map", "started" })
                data[field] = summary[field];
            data["spectators"] = summary["spectators"] ?? false;
            data["spectatorMode"] = summary["spectatorMode"] ?? string.Empty;
            data["players"] = summary["players"] ?? 0;
            data["slots"] = summary["slots"] ?? 0;
            data["room"] = listing["id"];
            data["host"] = listing["host"];
            data["hosted"] = listing["hosted"];
            data["status"] = listing["status"];
            data["members"] = listing["members"];
            listing = data;
            try
            {
                return listing.ToObject<C3CentralListing>()
                    ?? throw new FormatException("Empty coordinator listing.");
            }
            catch (JsonException exception)
            {
                throw new FormatException("Invalid coordinator listing.", exception);
            }
        }

        public static Uri RoomUri(Uri server, string room) =>
            Socket(server, "api/rooms/" + Uri.EscapeDataString(room) + "/socket");

        // A room's name, chosen by the client that creates it: 32 random hex digits.
        public static string NewRoomName()
        {
            byte[] bytes = new byte[16];
            using (RandomNumberGenerator random = RandomNumberGenerator.Create())
            {
                random.GetBytes(bytes);
            }

            return C3CentralRelay.Hex(bytes);
        }

        private const int PasswordHashIterations = 10000;
        private const int PasswordSaltBytes = 16;
        private const int PasswordDerivedBytes = 32;

        // Salted PBKDF2-HMAC-SHA256 hash sent to the coordinator on room creation;
        // the coordinator verifies joiners against it before issuing ICE.
        public static string HashRoomPassword(string password)
        {
            if (string.IsNullOrEmpty(password)) return string.Empty;
            byte[] salt = new byte[PasswordSaltBytes];
            using (RandomNumberGenerator random = RandomNumberGenerator.Create())
                random.GetBytes(salt);
            using var pbkdf2 = new Rfc2898DeriveBytes(
                Encoding.UTF8.GetBytes(password), salt, PasswordHashIterations, HashAlgorithmName.SHA256);
            byte[] derived = pbkdf2.GetBytes(PasswordDerivedBytes);
            return $"pbkdf2-sha256${PasswordHashIterations}${C3CentralRelay.Hex(salt)}${C3CentralRelay.Hex(derived)}";
        }

        // http(s) becomes ws(s).
        private static Uri Socket(Uri server, string path)
        {
            UriBuilder builder = new(new Uri(C3CoordinatorApi.Root(server), path))
            {
                Scheme = server.Scheme == Uri.UriSchemeHttps ? "wss" : "ws",
            };
            return builder.Uri;
        }
    }

    // Waiting means a newly created room has no connected host yet.
    [JsonConverter(typeof(StringEnumConverter))]
    public enum C3CentralRoomStatus
    {
        [EnumMember(Value = "active")]
        Active,

        [EnumMember(Value = "waiting")]
        Waiting,

        [EnumMember(Value = "in_game")]
        InGame,
    }

    public enum C3CentralRelayKind : byte
    {
        Lobby = 1,
        Signal = 2,
    }

    // A binary frame on the room socket: the kind byte, a peer session id
    // (8 bytes) and the opaque payload. From a client the peer is the target,
    // from the coordinator the sender. A member's lobby packet always reaches
    // the host; the host sends to one member or, with the zero peer, to all.
    public static class C3CentralRelay
    {
        private const int HeaderBytes = 9;

        // peer: a session id, or null for everyone (host lobby packets only).
        public static byte[] Encode(C3CentralRelayKind kind, string? peer, byte[] payload)
        {
            byte[] frame = new byte[HeaderBytes + payload.Length];
            frame[0] = (byte)kind;
            if (peer != null)
            {
                for (int index = 0; index < 8; index++)
                {
                    frame[1 + index] = byte.Parse(
                        peer.AsSpan(index * 2, 2),
                        NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture
                    );
                }
            }

            payload.CopyTo(frame, HeaderBytes);
            return frame;
        }

        public static bool TryDecode(
            byte[] frame,
            out C3CentralRelayKind kind,
            out string peer,
            out byte[] payload
        )
        {
            kind = frame.Length > 0 ? (C3CentralRelayKind)frame[0] : 0;
            peer = string.Empty;
            payload = Array.Empty<byte>();
            if (
                frame.Length < HeaderBytes
                || kind is not (C3CentralRelayKind.Lobby or C3CentralRelayKind.Signal)
            )
            {
                return false;
            }

            peer = Hex(frame.AsSpan(1, 8));
            payload = frame.AsSpan(HeaderBytes).ToArray();
            return true;
        }

        internal static string Hex(ReadOnlySpan<byte> bytes)
        {
            StringBuilder hex = new(bytes.Length * 2);
            foreach (byte value in bytes)
            {
                hex.Append(value.ToString("x2", CultureInfo.InvariantCulture));
            }

            return hex.ToString();
        }
    }

#pragma warning disable CS0649 // Assigned by the JSON serializer.
    public sealed class C3CentralEvent
    {
        public string type = string.Empty;

        // The same wire key carries a room request number or a 64-bit chat message id.
        [JsonProperty("id")]
        public long wireId;
        [JsonIgnore]
        public int id
        {
            get => checked((int)wireId);
            set => wireId = value;
        }

        public long? messageId;
        public bool chatStaff;
        public bool blocked;
        public long? chatRevision;
        public long? blockRevision;
        public bool deleted;
        public string? accountId;
        [JsonIgnore]
        public long ChatId => messageId ?? wireId;

        internal void StripStaffFields()
        {
            accountId = null;
            if (blocked) nickname = string.Empty;
            if (deleted || blocked) text = string.Empty;
        }

        public string nickname = string.Empty;
        public string room = string.Empty;
        public string text = string.Empty;
        // chat: "markdown" when the text is Markdown, plain text otherwise.
        public string format = string.Empty;
        // chat: "announcement" for the coordinator's own message set apart as a
        // block, such as the message of the day; a normal line otherwise.
        public string kind = string.Empty;
        public string code = string.Empty;
        public string error = string.Empty;
        public string state = string.Empty;
        public string requestId = string.Empty;
        public JObject summary = new();
        public string you = string.Empty;
        public string host = string.Empty;

        // Hosted rooms: the player whose requests the room server takes;
        // empty when none.
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public string controller = string.Empty;

        // joined and the status event, which require it (RoomStatus).
        public C3CentralRoomStatus? status;
        public long at;

        // shutdown: when to connect again.
        public int retryMs;

        [JsonProperty("presence")]
        public C3CentralUser[] users = Array.Empty<C3CentralUser>();
        public C3CentralEvent[] messages = Array.Empty<C3CentralEvent>();

        // Listings stay raw: each decodes alone (C3CentralProtocol.Listing),
        // so one the client cannot read leaves the rest of the list.
        public JObject[] rooms = Array.Empty<JObject>();
        public C3CentralMember[] members = Array.Empty<C3CentralMember>();
        public C3CentralIceServer[] ice = Array.Empty<C3CentralIceServer>();
    }

    public sealed class C3CentralUser
    {
        [JsonProperty("id")]
        public string session = string.Empty;
        public string nickname = string.Empty;

        // idle, lobby or game.
        public string status = string.Empty;
    }

    // A room in the browser: what its host published, and who hosts it.
    public sealed class C3CentralListing
    {
        public string room = string.Empty;
        public string name = string.Empty;
        public string map = string.Empty;
        // C3LobbySummary.Players and Seats.
        public int players;
        public int slots;
        public bool started;
        public bool spectators;
        public string spectatorMode = string.Empty;

        // Optional in the coordinator's room summary: none and 0 when missing.
        public bool password;

        // The host's flag colour and the complete settings the room publishes.
        public int color;

        [JsonProperty(Required = Required.Always)]
        public Dictionary<string, string> rules = null!;

        public (C3LobbyMap Map, C3MatchRules Rules) Settings() =>
            C3LobbySummary.ParseSettings(rules);

        public string host = string.Empty;
        // Multiplayer protocol version (C3NetworkProtocol.Version); 0 when
        // omitted by an older host.
        public int protocol;
        public string build = string.Empty;
        public string version = string.Empty;
        public string watch = string.Empty;
        public int members;

        // A hosted room's addons that are always on, by id.
        public List<string> required = new();

        // Run by a room server; host is the server's nickname. Listings the
        // coordinator stored before it sent this have none: not hosted.
        public bool hosted;

        [JsonProperty(Required = Required.Always)]
        public C3CentralRoomStatus status;
    }

    public sealed class C3CentralMember
    {
        // The member's presence session.
        [JsonProperty("id")]
        public string member = string.Empty;
        public bool connected;
        public bool server;
        public bool signallingOnly;
        // An external spectator: signalling only, no seat, no say.
        public bool spectator;
        public string nickname = string.Empty;

        // The member's C3PeerEndpoint: ICE identity, with a hosted fixed endpoint when configured.
        public string p2p = string.Empty;
    }

    // An ICE server for this member, in WebRTC's shape: STUN, or TURN with
    // short-lived credentials.
    public sealed class C3CentralIceServer
    {
        public string[] urls = Array.Empty<string>();
        public string username = string.Empty;
        public string credential = string.Empty;
    }
#pragma warning restore CS0649

    // Writes one request:
    // new C3CentralRequest("transfer").Add("id", id).Add("member", member).
    public sealed class C3CentralRequest
    {
        private readonly StringBuilder json = new("{");
        private bool first = true;

        public C3CentralRequest(string type)
        {
            Add("type", type);
        }

        public C3CentralRequest Add(string key, string value)
        {
            Key(key);
            Quote(value);
            return this;
        }

        public C3CentralRequest Add(string key, long value)
        {
            Key(key);
            json.Append(value.ToString(CultureInfo.InvariantCulture));
            return this;
        }

        public C3CentralRequest Add(string key, bool value)
        {
            Key(key);
            json.Append(value ? "true" : "false");
            return this;
        }

        // Opens a nested object; End closes it.
        public C3CentralRequest Begin(string key)
        {
            Key(key);
            json.Append('{');
            first = true;
            return this;
        }

        public C3CentralRequest End()
        {
            json.Append('}');
            first = false;
            return this;
        }

        public override string ToString() => json + "}";

        private void Key(string key)
        {
            if (!first)
                json.Append(',');
            first = false;
            Quote(key);
            json.Append(':');
        }

        private void Quote(string value)
        {
            json.Append('"');
            foreach (char character in value)
            {
                switch (character)
                {
                    case '"':
                        json.Append("\\\"");
                        break;
                    case '\\':
                        json.Append("\\\\");
                        break;
                    default:
                        if (character < ' ')
                        {
                            json.Append("\\u")
                                .Append(
                                    ((int)character).ToString("x4", CultureInfo.InvariantCulture)
                                );
                        }
                        else
                        {
                            json.Append(character);
                        }

                        break;
                }
            }

            json.Append('"');
        }
    }
}
