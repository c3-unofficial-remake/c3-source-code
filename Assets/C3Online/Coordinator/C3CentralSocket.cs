// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using UnityEngine;

namespace C3Lobby
{
    // A message on a central socket: JSON text, or a binary relay frame.
    public readonly struct C3CentralMessage
    {
        private C3CentralMessage(string? text, byte[]? bytes)
        {
            Text = text;
            Bytes = bytes;
        }

        public string? Text { get; }
        public byte[]? Bytes { get; }

        public static C3CentralMessage OfText(string text) => new(text, null);
        public static C3CentralMessage OfBytes(byte[] bytes) => new(null, bytes);
    }

    // One WebSocket to the game coordinator: JSON text
    // and binary relay frames in both directions. Receiving and sending run
    // on the thread pool; the owner drains TryReceive on its own thread.
    public sealed class C3CentralSocket : IDisposable
    {
        // Fits the retained chat window even when JSON escapes every character.
        private const int MaximumMessageBytes = 256 * 1024;

        // Mono's KeepAliveInterval sends no pings, and the edge proxy drops a
        // socket idle for about two minutes: one that sent nothing for this
        // long sends the coordinator's ping. Tests shorten it.
        internal TimeSpan PingInterval { get; private set; } = TimeSpan.FromSeconds(30);

        private readonly ClientWebSocket socket = new();
        private readonly CancellationTokenSource lifetime = new();
        private readonly BlockingCollection<C3CentralMessage> outgoing = new();
        private readonly ConcurrentQueue<C3CentralMessage> received = new();
        private volatile string? closeReason;
        // 0 until a close frame came: none comes when the connection broke.
        private volatile int closeCode;
        private readonly TaskCompletionSource<bool> gone = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> receiveFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool detached;

        private C3CentralSocket()
        {
        }

        // Set once the socket is gone: the server closed it, or it failed.
        public string? CloseReason => closeReason;

        // The close frame's status, once CloseReason is set; null when the
        // connection broke without one.
        public int? CloseCode => closeCode == 0 ? null : closeCode;

        // Completes after the close handshake, or once the socket failed.
        public Task Gone => gone.Task;

        // coordinatorToken: the process's coordinatorToken setting; empty sends none.
        // pingInterval: PingInterval, when not the game's own.
        public static async Task<C3CentralSocket> ConnectAsync(Uri uri, string coordinatorToken,
            CancellationToken cancellationToken, TimeSpan? pingInterval = null)
        {
            C3CentralSocket central = new();
            if (pingInterval is { } interval) central.PingInterval = interval;
            try
            {
                try
                {
                    central.socket.Options.SetRequestHeader("User-Agent", C3CoordinatorApi.UserAgent);
                    if (coordinatorToken.Length != 0)
                        central.socket.Options.SetRequestHeader(C3CoordinatorApi.TokenHeader, coordinatorToken);

                }
                catch (Exception exception) when (exception is ArgumentException or FormatException)
                {
                    // Header validation errors can contain the configured secret.
                    throw new InvalidOperationException("Invalid coordinator request headers; check coordinatorToken.");
                }
                // Mono's TLS handshake ignores cancellation and ends only when
                // the server closes TCP: stop waiting at the deadline, and log
                // how the abandoned connect ends.
                Task connect = central.socket.ConnectAsync(uri, cancellationToken);
                using (var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                    if (await Task.WhenAny(connect, Task.Delay(Timeout.Infinite, waiting.Token)) != connect)
                    {
                        _ = connect.ContinueWith(
                            late => Debug.LogWarning(
                                $"C3 online: the abandoned room socket connect ended: {late.Exception?.GetBaseException().Message ?? late.Status.ToString()}"),
                            TaskScheduler.Default);
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                await connect;
            }
            catch
            {
                central.socket.Dispose();
                throw;
            }

            _ = central.ReceiveAsync();
            _ = Task.Run(central.SendLoop);
            return central;
        }

        // No coordinator behind it: a test plays the coordinator through
        // TryTakeSent and Receive.
        internal static C3CentralSocket Detached() => new() { detached = true };

        internal bool TryTakeSent(out C3CentralMessage message) => outgoing.TryTake(out message);

        internal void Receive(C3CentralMessage message) => received.Enqueue(message);

        // The coordinator closes a detached socket with code (tests).
        internal void CloseFromServer(int code, string reason)
        {
            closeCode = code;
            closeReason = $"{reason} ({code})";
            outgoing.CompleteAdding();
            gone.TrySetResult(true);
        }

        public void Send(string json) => Enqueue(C3CentralMessage.OfText(json));

        public void Send(byte[] frame) => Enqueue(C3CentralMessage.OfBytes(frame));

        public bool TryReceive(out C3CentralMessage message) => received.TryDequeue(out message);

        // Closes the socket after what is queued, waiting at most a second,
        // with 1000: the coordinator ends a host's room at once only on that
        // code, and waits for a host whose socket closed otherwise.
        public void Dispose()
        {
            closeReason ??= "closed";
            outgoing.CompleteAdding();
            lifetime.CancelAfter(1000);
            if (detached) gone.TrySetResult(true);
        }

        private void Enqueue(C3CentralMessage message)
        {
            try
            {
                outgoing.Add(message);
            }
            catch (InvalidOperationException)
            {
                // Closing: dropped.
            }
        }

        private async Task ReceiveAsync()
        {
            byte[] buffer = new byte[MaximumMessageBytes];
            try
            {
                while (true)
                {
                    int length = 0;
                    WebSocketReceiveResult result;
                    do
                    {
                        if (length == buffer.Length)
                        {
                            throw new InvalidOperationException("The game coordinator sent an oversized message.");
                        }

                        result = await socket.ReceiveAsync(
                            new ArraySegment<byte>(buffer, length, buffer.Length - length), lifetime.Token);
                        length += result.Count;
                    }
                    while (!result.EndOfMessage);

                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        closeCode = (int?)socket.CloseStatus ?? (int)WebSocketCloseStatus.Empty;
                        closeReason = string.IsNullOrEmpty(socket.CloseStatusDescription)
                            ? $"closed ({socket.CloseStatus})"
                            : $"{socket.CloseStatusDescription} ({(int?)socket.CloseStatus})";
                        break;
                    }

                    received.Enqueue(result.MessageType == WebSocketMessageType.Text
                        ? C3CentralMessage.OfText(Encoding.UTF8.GetString(buffer, 0, length))
                        : C3CentralMessage.OfBytes(buffer.AsSpan(0, length).ToArray()));
                }
            }
            catch (Exception exception)
            {
                closeReason ??= exception.Message;
            }

            outgoing.CompleteAdding();
            receiveFinished.TrySetResult(true);
        }

        private async Task SendLoop()
        {
            try
            {
                while (!outgoing.IsCompleted)
                {
                    if (!outgoing.TryTake(out C3CentralMessage message, (int)PingInterval.TotalMilliseconds, lifetime.Token))
                    {
                        if (outgoing.IsCompleted)
                            break;
                        message = C3CentralMessage.OfText("{\"type\":\"ping\"}");
                    }

                    if (message.Text != null)
                    {
                        byte[] bytes = Encoding.UTF8.GetBytes(message.Text);
                        await socket.SendAsync(
                            new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, lifetime.Token);
                    }
                    else
                    {
                        await socket.SendAsync(
                            new ArraySegment<byte>(message.Bytes!), WebSocketMessageType.Binary, true, lifetime.Token);
                    }
                }

                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    try
                    {
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", lifetime.Token);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        Debug.LogWarning($"C3 online: could not send the room socket close: {exception.Message}");
                        throw;
                    }
                    await receiveFinished.Task;
                }
            }
            catch (Exception exception)
            {
                closeReason ??= exception.Message;
            }
            finally
            {
                socket.Dispose();
                gone.TrySetResult(true);
            }
        }
    }
}
