// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using System.Net.Sockets;

namespace C3Runtime
{
    public sealed class C3UnixSocketLinkTransport : IC3GameLinkTransport
    {
        // Room for senders that arrive before the listening thread accepts:
        // a second player's check that one already runs takes a place too,
        // and macOS refuses a sender past a full queue where Linux makes it
        // wait.
        private const int WaitingSenders = 8;

        private readonly string path;
        private Socket? listening;

        public C3UnixSocketLinkTransport(string path)
        {
            this.path = path;
        }

        public bool TryListen()
        {
            using (Stream? running = Connect())
                if (running != null) return false;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // A socket file nobody answers on is a crashed player's.
            File.Delete(path);
            listening = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listening.Bind(new UnixDomainSocketEndPoint(path));
            listening.Listen(WaitingSenders);
            return true;
        }

        public void Accept(Action<Stream> serve)
        {
            using Socket client = listening!.Accept();
            using var stream = new NetworkStream(client);
            serve(stream);
        }

        public Stream? Connect()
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

        public void Dispose()
        {
            if (listening == null) return;
            listening.Dispose();
            File.Delete(path);
        }
    }
}
