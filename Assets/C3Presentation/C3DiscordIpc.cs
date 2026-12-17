// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using Newtonsoft.Json;

namespace C3Presentation
{
    // The local Discord client's IPC: frames of a
    // little-endian opcode and length, then that many bytes of UTF-8 JSON.
    internal static class C3DiscordIpc
    {
        public const int Handshake = 0;
        public const int Frame = 1;
        public const int Close = 2;
        public const int Ping = 3;
        public const int Pong = 4;

        // Discord's own frames are small; anything larger is not Discord.
        private const int MaximumLength = 64 * 1024;
        private static readonly Encoding Text = new UTF8Encoding(false);
        private static readonly JsonSerializerSettings Json = new()
        {
            NullValueHandling = NullValueHandling.Ignore,
            Formatting = Formatting.None
        };

        public static string Serialize(object message) => JsonConvert.SerializeObject(message, Json);

        public static T Deserialize<T>(string json) where T : class =>
            JsonConvert.DeserializeObject<T>(json, Json) ?? throw new InvalidDataException("an empty Discord IPC frame");

        public static void Write(Stream stream, int opcode, string json)
        {
            byte[] body = Text.GetBytes(json);
            var frame = new byte[8 + body.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), opcode);
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4, 4), body.Length);
            body.CopyTo(frame, 8);
            // One write per frame: a reader never sees half a header.
            stream.Write(frame, 0, frame.Length);
            stream.Flush();
        }

        // Throws EndOfStreamException once the other end closed.
        public static (int Opcode, string Json) Read(Stream stream)
        {
            var header = new byte[8];
            Fill(stream, header);
            int opcode = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
            int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
            if (length is < 0 or > MaximumLength)
                throw new InvalidDataException($"a Discord IPC frame of {length} bytes");
            var body = new byte[length];
            Fill(stream, body);
            return (opcode, Text.GetString(body));
        }

        private static void Fill(Stream stream, byte[] buffer)
        {
            for (int read = 0; read < buffer.Length;)
            {
                int count = stream.Read(buffer, read, buffer.Length - read);
                if (count == 0) throw new EndOfStreamException("Discord closed the IPC connection");
                read += count;
            }
        }

        // Where a running Discord listens, in the order Discord takes them:
        // the pipes discord-ipc-0 to 9 on Windows; elsewhere the sockets of
        // that name in the user's runtime or temporary folder, or there under
        // a Flatpak or Snap install's folder.
        public static IEnumerable<string> Endpoints(bool windows, Func<string, string?> environment)
        {
            if (windows)
            {
                for (int index = 0; index < 10; index++) yield return $"discord-ipc-{index}";
                yield break;
            }

            // macOS's TMPDIR ends with a slash.
            string root = (new[] { "XDG_RUNTIME_DIR", "TMPDIR", "TMP", "TEMP" }
                .Select(environment)
                .FirstOrDefault(value => !string.IsNullOrEmpty(value)) ?? "/tmp").TrimEnd('/');
            string[] folders =
            {
                root,
                root + "/app/com.discordapp.Discord",
                root + "/app/com.discordapp.DiscordCanary",
                root + "/snap.discord",
                root + "/snap.discord-canary"
            };
            foreach (string folder in folders)
            for (int index = 0; index < 10; index++)
                yield return $"{folder}/discord-ipc-{index}";
        }

        // The first endpoint that answers, or null while Discord is not running.
        public static Stream? Connect(bool windows, Func<string, string?> environment)
        {
            foreach (string endpoint in Endpoints(windows, environment))
                if ((windows ? ConnectPipe(endpoint) : ConnectSocket(endpoint)) is { } stream)
                    return stream;
            return null;
        }

        private static Stream? ConnectPipe(string name)
        {
            var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut);
            try
            {
                // A listening Discord takes the connection at once.
                pipe.Connect(50);
                return pipe;
            }
            catch (Exception exception) when (exception is TimeoutException or IOException)
            {
                pipe.Dispose();
                return null;
            }
        }

        private static Stream? ConnectSocket(string path)
        {
            if (!File.Exists(path)) return null;
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                socket.Connect(new UnixDomainSocketEndPoint(path));
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException)
            {
                socket.Dispose();
                return null;
            }
        }
    }
}
