// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Net;

namespace C3World
{
    public enum C3RemoteSaveFailure
    {
        // The match's download rules do not allow this player.
        Refused,
        // The server could not write the save.
        NotWritten,
        // The server is still making another save.
        Busy,
        // The server did not answer in time.
        NoAnswer,
        // The file did not arrive, or the connection ended.
        NotReceived
    }

    public sealed class C3RemoteSaveException : Exception
    {
        public C3RemoteSaveException(C3RemoteSaveFailure failure, string message) : base(message)
        {
            Failure = failure;
        }

        public C3RemoteSaveFailure Failure { get; }
    }

    // The requester's end of a save made on the match server
    // (C3RemoteSaveServer): asks for the save, then for the file it offers,
    // which arrives on the match connection's transfer lane into the
    // received directory (C3MatchFiles.SaveReceiver). One save at a time;
    // main thread only.
    public sealed class C3RemoteSaveClient : IDisposable
    {
        private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(60);

        private readonly C3NetworkTransportSystem transport;
        private TaskCompletionSource<C3SaveReady>? answer;
        private C3TransferReceiver? receiver;
        private string? arrived;
        private readonly string working;
        private string? failure;
        private bool disposed;
        private uint request;

        // working: where the save arrives (C3UserData.Working).
        private C3RemoteSaveClient(C3NetworkTransportSystem transport, string working)
        {
            this.transport = transport;
            this.working = working;
        }

        // Receives the saves the server hands over from here.
        internal static C3RemoteSaveClient Start(C3NetworkTransportSystem transport, string working)
        {
            var started = new C3RemoteSaveClient(transport, working);
            try
            {
                started.Begin();
                return started;
            }
            catch
            {
                started.Dispose();
                throw;
            }
        }

        private void Begin()
        {
            transport.Handle(C3Packets.SaveReady, OnSaveReady);
            transport.TransferReceived += OnTransfer;
        }

        public bool Saving { get; private set; }

        // The size estimate while downloading, and the actual size once
        // complete. The transfer may grow past the estimate.
        public long Size { get; private set; }
        public long Received { get; private set; }

        // Asks the server to save the match under name and downloads the
        // save: its path in the received directory and the tick its
        // checkpoint continues from. A replay comes without the checkpoint.
        // Fails with C3RemoteSaveException.
        public Task<(string Path, ulong Tick)> SaveAsync(string name, bool replay = false,
            CancellationToken cancellationToken = default) =>
            SaveAsync(name, replay, (received, tick) =>
            {
                string match = System.IO.Path.ChangeExtension(received, C3MatchContainer.Extension);
                C3MatchFiles.AssembleReceived(received, match, tick, replay, cancellationToken);
                return match;
            }, cancellationToken);

        public Task<(string Path, ulong Tick)> SaveToAsync(string name, string destination, byte[]? screenshot,
            byte[]? minimap, uint minimapPlayer, bool replay = false, CancellationToken cancellationToken = default) =>
            SaveAsync(name, replay, (received, tick) =>
            {
                C3MatchFiles.AssembleReceived(received, destination, tick, replay, cancellationToken, screenshot, minimap, minimapPlayer);
                return destination;
            }, cancellationToken);

        private async Task<(string Path, ulong Tick)> SaveAsync(string name, bool replay,
            Func<string, ulong, string> keep, CancellationToken cancellationToken)
        {
            if (Saving) throw new InvalidOperationException("A save is already on its way.");
            Saving = true;
            Size = 0;
            Received = 0;
            arrived = null;
            failure = null;
            bool requested = false;
            uint currentRequest = ++request;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsureConnected();
                answer = new TaskCompletionSource<C3SaveReady>(TaskCreationOptions.RunContinuationsAsynchronously);
                transport.SendOutOfBandToServer(C3MatchSaveCodec.Request(new C3SaveRequest(name, replay, currentRequest)));
                requested = true;
                long asked = Stopwatch.GetTimestamp();
                while (!answer.Task.IsCompleted)
                {
                    EnsureConnected();
                    if (Stopwatch.GetTimestamp() - asked > AnswerTimeout.TotalSeconds * Stopwatch.Frequency)
                        throw new C3RemoteSaveException(C3RemoteSaveFailure.NoAnswer, "The match server did not answer the save.");
                    await Task.Delay(50, cancellationToken);
                }

                C3SaveReady ready = answer.Task.Result;
                if (ready.Status == C3SaveReadyStatus.Refused)
                {
                    requested = false;
                    throw new C3RemoteSaveException(C3RemoteSaveFailure.Refused, "The match server refused the save.");
                }
                if (ready.Status == C3SaveReadyStatus.Busy)
                {
                    requested = false;
                    throw new C3RemoteSaveException(C3RemoteSaveFailure.Busy, "The match server is making another save.");
                }
                if (ready.Status != C3SaveReadyStatus.Ready)
                {
                    requested = false;
                    throw new C3RemoteSaveException(C3RemoteSaveFailure.NotWritten, "The match server could not write the save.");
                }

                cancellationToken.ThrowIfCancellationRequested();
                EnsureConnected();
                if (ready.Size > C3MatchFiles.MaximumTransferBytes)
                    throw new C3RemoteSaveException(C3RemoteSaveFailure.NotReceived, "The match export is too large.");
                Size = ready.Size;
                receiver = new C3TransferReceiver(C3TransferKind.MatchExport, C3MatchFiles.MaximumTransferBytes, asks: 1,
                    (message, length) => transport.SendTransfer(C3NetworkTransportSystem.ServerPeerId, message, length, paced: false),
                    working, extension: ".c3export", streaming: true);
                receiver.Want(transfer => transport.SendOutOfBandToServer(
                    C3MatchSaveCodec.Wanted(new C3SaveWanted(ready.Digest, transfer, currentRequest))));
                while (arrived == null)
                {
                    EnsureConnected();
                    receiver.Update();
                    if ((failure ?? receiver.Failure) is { } why)
                        throw new C3RemoteSaveException(C3RemoteSaveFailure.NotReceived, why);
                    await Task.Delay(50, cancellationToken);
                }

                string received = arrived;
                try
                {
                    string match = await Task.Run(() => keep(received, ready.SnapshotTick));
                    return (match, ready.SnapshotTick);
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    throw new C3RemoteSaveException(C3RemoteSaveFailure.NotReceived, "The match export could not be opened.");
                }
            }
            finally
            {
                if (requested && !disposed) CancelRequest();
                try
                {
                    if (arrived != null) C3MatchFiles.Delete(arrived);
                    receiver?.Dispose();
                }
                finally
                {
                    answer = null;
                    receiver = null;
                    Saving = false;
                }
            }
        }

        public void Dispose()
        {
            if (Saving && !disposed) CancelRequest();
            disposed = true;
            transport.Unhandle(C3Packets.SaveReady, OnSaveReady);
            transport.TransferReceived -= OnTransfer;
            receiver?.Dispose();
            receiver = null;
        }

        private void CancelRequest()
        {
            if (arrived == null && transport.IsConnected)
                transport.SendOutOfBandToServer(C3MatchSaveCodec.Wanted(new C3SaveWanted(C3MatchSaveCodec.PendingOffer, 0, request)));
        }

        private void EnsureConnected()
        {
            if (disposed || !transport.IsConnected)
                throw new C3RemoteSaveException(C3RemoteSaveFailure.NotReceived, "The connection to the match server ended.");
        }

        private void OnSaveReady(int peerId, in C3SaveReady message)
        {
            if (peerId != C3NetworkTransportSystem.ServerPeerId || message.Request != request || answer == null) return;
            if (!answer.TrySetResult(message) && message.Status != C3SaveReadyStatus.Ready)
                failure = "The match server stopped the download.";
        }

        private void OnTransfer(int peerId, ReadOnlySpan<byte> message)
        {
            if (peerId != C3NetworkTransportSystem.ServerPeerId || receiver == null || arrived != null || failure != null) return;
            try
            {
                long before = receiver.Received;
                if (receiver.Receive(message) is { } file)
                {
                    arrived = file.Path;
                    // Finish carries no payload.
                    Received = Size = before;
                }
                // Receiver cleanup and retries reset its counters. The save
                // owns the completed prefix until the next save starts, including
                // while C3MatchSave adds images and installs the received file.
                else
                {
                    Received = Math.Max(Received, receiver.Received);
                    Size = Math.Max(Size, Received + 1);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failure = exception.Message;
            }
        }
    }
}
