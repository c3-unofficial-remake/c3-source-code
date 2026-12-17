// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using Newtonsoft.Json;

namespace C3Presentation
{
    // Shows this player's activity in the local Discord client. One thread of its own connects, says hello and
    // sends the latest activity whenever it changes; while Discord is not
    // running it tries again with backoff, and it logs only when the
    // connection comes or goes. Closing the connection clears the activity.
    internal sealed class C3DiscordClient : IDisposable
    {
        public static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan LastRetry = TimeSpan.FromMinutes(1);
        // A Discord that quit while the activity stood still is noticed by
        // this ping, so a restarted one gets the activity again.
        public static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(30);

        private readonly string clientId;
        private readonly Func<Stream?> connect;
        private readonly Action<string> log;
        private readonly int process;
        private readonly TimeSpan firstRetry;
        private readonly TimeSpan pingInterval;
        private readonly CancellationTokenSource lifetime = new();
        private readonly AutoResetEvent changed = new(false);
        private readonly object gate = new();
        private C3DiscordActivity? wanted;
        private Stream? stream;
        private long nonce;
        private bool refusalLogged;

        // connect: the stream to the first Discord that answers, or null.
        public C3DiscordClient(string clientId, Func<Stream?> connect, Action<string> log, int process,
            TimeSpan firstRetry, TimeSpan pingInterval)
        {
            this.clientId = clientId;
            this.connect = connect;
            this.log = log;
            this.process = process;
            this.firstRetry = firstRetry;
            this.pingInterval = pingInterval;
        }

        // True from Discord's hello to the connection's end.
        public bool Connected { get => connected; private set => connected = value; }
        private volatile bool connected;

        public void Start()
        {
            new Thread(Run) { IsBackground = true, Name = "C3 Discord" }.Start();
        }

        // Null clears the activity. Sent once, and again after a reconnect.
        public void Show(C3DiscordActivity? activity)
        {
            lock (gate)
            {
                if (Equals(wanted, activity)) return;
                wanted = activity;
            }
            changed.Set();
        }

        public void Dispose()
        {
            lifetime.Cancel();
            changed.Set();
            // A read waiting for Discord's answer ends with the stream.
            lock (gate) stream?.Dispose();
        }

        private void Run()
        {
            var backoff = new C3Backoff(firstRetry, LastRetry);
            CancellationToken cancellation = lifetime.Token;
            while (!cancellation.IsCancellationRequested)
            {
                Stream? opened = connect();
                if (opened != null)
                {
                    lock (gate)
                    {
                        if (cancellation.IsCancellationRequested)
                        {
                            opened.Dispose();
                            return;
                        }
                        stream = opened;
                    }
                    try
                    {
                        Serve(opened, backoff, cancellation);
                    }
                    catch (Exception exception) when (exception is IOException or SocketException or
                                                          ObjectDisposedException or InvalidDataException or
                                                          JsonException or C3DiscordRefusedException)
                    {
                        if (Connected) log($"C3 Discord: the activity connection closed: {exception.Message}");
                        else if (exception is C3DiscordRefusedException && !refusalLogged)
                        {
                            refusalLogged = true;
                            log($"C3 Discord: {exception.Message}");
                        }
                    }
                    finally
                    {
                        Connected = false;
                        lock (gate) stream = null;
                        opened.Dispose();
                    }
                }

                try
                {
                    backoff.WaitAsync(cancellation).Wait(cancellation);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        private void Serve(Stream opened, C3Backoff backoff, CancellationToken cancellation)
        {
            C3DiscordIpc.Write(opened, C3DiscordIpc.Handshake,
                C3DiscordIpc.Serialize(new C3DiscordHandshake { ClientId = clientId }));
            (int opcode, string json) = C3DiscordIpc.Read(opened);
            if (opcode == C3DiscordIpc.Close)
                throw new C3DiscordRefusedException(C3DiscordIpc.Deserialize<C3DiscordAnswer>(json));
            Connected = true;
            backoff.Reset();
            log("C3 Discord: showing the activity in Discord.");

            C3DiscordActivity? sent = null;
            bool first = true;
            while (!cancellation.IsCancellationRequested)
            {
                C3DiscordActivity? next;
                lock (gate) next = wanted;
                if (first || !Equals(next, sent))
                {
                    Command(opened, next);
                    sent = next;
                    first = false;
                }
                else
                {
                    C3DiscordIpc.Write(opened, C3DiscordIpc.Ping, "{}");
                    Answer(opened, null);
                }
                changed.WaitOne(pingInterval);
            }
        }

        private void Command(Stream opened, C3DiscordActivity? activity)
        {
            string id = (++nonce).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var command = new C3DiscordCommand
            {
                Nonce = id,
                Arguments = new C3DiscordActivityArguments { Process = process, Activity = activity?.Payload() }
            };
            C3DiscordIpc.Write(opened, C3DiscordIpc.Frame, C3DiscordIpc.Serialize(command));
            Answer(opened, id);
        }

        // Reads to the answer: the command's, by its nonce, or a ping's pong.
        private void Answer(Stream opened, string? id)
        {
            while (true)
            {
                (int opcode, string json) = C3DiscordIpc.Read(opened);
                switch (opcode)
                {
                    case C3DiscordIpc.Close:
                        C3DiscordAnswer close = C3DiscordIpc.Deserialize<C3DiscordAnswer>(json);
                        throw new EndOfStreamException($"Discord closed the connection: {close.Code} {close.Message}");
                    case C3DiscordIpc.Ping:
                        C3DiscordIpc.Write(opened, C3DiscordIpc.Pong, json);
                        continue;
                    case C3DiscordIpc.Pong when id == null:
                        return;
                    case C3DiscordIpc.Frame when id != null:
                        C3DiscordAnswer answer = C3DiscordIpc.Deserialize<C3DiscordAnswer>(json);
                        if (answer.Nonce != id) continue;
                        // A refused activity is Discord's word on our data; the
                        // next change sends again.
                        if (answer.Event == "ERROR")
                            log($"C3 Discord: Discord refused the activity: {answer.Data?.Code} {answer.Data?.Message}");
                        return;
                }
            }
        }
    }

    // Discord closed the handshake: it does not know the application.
    internal sealed class C3DiscordRefusedException : Exception
    {
        public C3DiscordRefusedException(C3DiscordAnswer close)
            : base($"Discord refused the application: {close.Code} {close.Message}")
        {
        }
    }
}
