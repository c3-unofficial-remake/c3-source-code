// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using System.IO.Pipes;

namespace C3Runtime
{
    public sealed class C3NamedPipeLinkTransport : IC3GameLinkTransport
    {
        // A listening player answers at once; waiting longer would only
        // delay every start without one.
        private const int ConnectMilliseconds = 500;

        private readonly string name;
        private NamedPipeServerStream? server;

        public C3NamedPipeLinkTransport(string name)
        {
            this.name = name;
        }

        public bool TryListen()
        {
            try
            {
                // One instance: a second player's fails while this one runs.
                // The default access list lets only this user, the
                // administrators and the system write; everyone else may
                // only read, so cannot send a link.
                server = new NamedPipeServerStream(name, PipeDirection.InOut, 1);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
        }

        public void Accept(Action<Stream> serve)
        {
            server!.WaitForConnection();
            try
            {
                serve(server);
                // Disconnecting drops what the sender has not read yet.
                server.WaitForPipeDrain();
            }
            finally
            {
                server.Disconnect();
            }
        }

        public Stream? Connect()
        {
            var client = new NamedPipeClientStream(".", name, PipeDirection.InOut);
            try
            {
                client.Connect(ConnectMilliseconds);
                return client;
            }
            catch (TimeoutException)
            {
                client.Dispose();
                return null;
            }
        }

        public void Dispose() => server?.Dispose();
    }
}
