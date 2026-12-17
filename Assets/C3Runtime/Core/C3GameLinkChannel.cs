// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace C3Runtime
{
    // Hands a c3:// link to the player this user already runs, so a second
    // copy does not start. The player names its
    // process, the sender its link, and the player answers "ok". The
    // launcher, which shares this source, sends.
    public static class C3GameLinkChannel
    {
        private static readonly Encoding Text = new UTF8Encoding(false);

        // True once a running player took the link. grant: the player's
        // process, so it may come to the front.
        public static bool Send(IC3GameLinkTransport transport, string link, Action<int> grant)
        {
            try
            {
                using Stream? stream = transport.Connect();
                if (stream == null) return false;
                (StreamReader reader, StreamWriter writer) = Open(stream);
                if (int.TryParse(reader.ReadLine(), NumberStyles.None, CultureInfo.InvariantCulture, out int process))
                    grant(process);
                writer.WriteLine(link);
                return reader.ReadLine() == "ok";
            }
            // The player went meanwhile: a new one starts.
            catch (IOException)
            {
                return false;
            }
        }

        internal static (StreamReader, StreamWriter) Open(Stream stream) =>
            (new StreamReader(stream, Text, false, 256, leaveOpen: true),
                new StreamWriter(stream, Text, 256, leaveOpen: true) { AutoFlush = true, NewLine = "\n" });
    }

    // The running player's end: links arrive on a thread of their own and
    // wait for the main thread's TryTake.
    public sealed class C3GameLinkListener : IDisposable
    {
        private readonly IC3GameLinkTransport transport;
        private readonly Action<string> log;
        private readonly ConcurrentQueue<string> links = new();
        private volatile bool stopping;

        private C3GameLinkListener(IC3GameLinkTransport transport, Action<string> log)
        {
            this.transport = transport;
            this.log = log;
        }

        // Null, with the transport disposed, where another player listens.
        public static C3GameLinkListener? Start(IC3GameLinkTransport transport, Action<string> log)
        {
            if (!transport.TryListen())
            {
                transport.Dispose();
                return null;
            }
            var listener = new C3GameLinkListener(transport, log);
            new Thread(listener.Run) { IsBackground = true, Name = "C3 game links" }.Start();
            return listener;
        }

        public bool TryTake(out string link) => links.TryDequeue(out link!);

        private void Run()
        {
            try
            {
                while (!stopping) transport.Accept(Serve);
            }
            catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException)
            {
                if (!stopping) log($"C3 game links: stopped listening: {exception.Message}");
            }
        }

        private void Serve(Stream stream)
        {
            if (stopping) return;
            try
            {
                (StreamReader reader, StreamWriter writer) = C3GameLinkChannel.Open(stream);
                writer.WriteLine(System.Diagnostics.Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture));
                if (reader.ReadLine() is not { } link) return;
                links.Enqueue(link);
                writer.WriteLine("ok");
            }
            catch (IOException exception)
            {
                log($"C3 game links: a link did not arrive: {exception.Message}");
            }
        }

        public void Dispose()
        {
            stopping = true;
            // Accept blocks until a sender comes, so one comes.
            transport.Connect()?.Dispose();
            transport.Dispose();
        }
    }
}
