// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Net;
using Debug = UnityEngine.Debug;

namespace C3World
{
    internal sealed class C3RemoteSaveServer : IDisposable
    {
        // Tests shorten it.
        internal TimeSpan PreparationTimeout { get; set; } = TimeSpan.FromSeconds(45);
        private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(45);

        private readonly C3ReplayRecorder recorder;
        private readonly C3NetworkTransportSystem transport;
        private readonly C3MatchPlayersServer players;
        private readonly Offers offers = new();

        private C3RemoteSaveServer(C3ReplayRecorder recorder, C3NetworkTransportSystem transport, C3MatchPlayersServer players)
        {
            this.recorder = recorder;
            this.transport = transport;
            this.players = players;
        }

        internal static C3RemoteSaveServer Start(C3ReplayRecorder recorder, C3NetworkTransportSystem transport, C3MatchPlayersServer players)
        {
            var started = new C3RemoteSaveServer(recorder, transport, players);
            try
            {
                transport.Handle(C3Packets.SaveRequest, started.OnSaveRequest);
                transport.Handle(C3Packets.SaveWanted, started.OnSaveWanted);
                transport.PeerDisconnected += started.Drop;
                return started;
            }
            catch
            {
                started.Dispose();
                throw;
            }
        }

        public void Poll()
        {
            List<int>? dropped = null;
            foreach ((int peer, Offer offer) in offers.Active)
                if (!Poll(peer, offer)) (dropped ??= new List<int>()).Add(peer);
            if (dropped != null)
                foreach (int peer in dropped) Drop(peer);
            offers.Prune();
        }

        private bool Poll(int peer, Offer offer)
        {
            if (players.DownloadDenial(peer) != null)
            {
                Reject(peer, offer, C3SaveReadyStatus.Refused);
                return false;
            }

            if (offer.Export == null)
            {
                if (offer.Preparing.IsCompletedSuccessfully)
                {
                    offer.Export = offer.Preparing.Result;
                    offer.MovedAt = Stopwatch.GetTimestamp();
                    Ready(peer, new C3SaveReady(C3SaveReadyStatus.Ready, offer.Export.Tick, offer.Export.EstimatedBytes,
                        offer.Token, offer.Request));
                }
                else if (offer.Preparing.IsCompleted || TimedOut(offer.MovedAt, PreparationTimeout))
                {
                    Debug.LogWarning($"C3 could not prepare peer {peer}'s match download: {offer.Preparing.Exception?.GetBaseException().Message ?? "the recording did not answer"}.");
                    Reject(peer, offer, C3SaveReadyStatus.Failed);
                    return false;
                }
                return true;
            }

            if (TimedOut(offer.MovedAt, DownloadTimeout))
            {
                Reject(peer, offer, C3SaveReadyStatus.Failed);
                return false;
            }
            if (offer.Sender == null) return true;
            try
            {
                long sent = offer.Sender.Sent;
                offer.Sender.Update();
                if (offer.Sender.Sent != sent) offer.MovedAt = Stopwatch.GetTimestamp();
                return !offer.Sender.Done;
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                Debug.LogWarning($"C3 stops sending peer {peer} its match: {exception.Message}");
                Reject(peer, offer, C3SaveReadyStatus.Failed);
                return false;
            }
        }

        private static bool TimedOut(long since, TimeSpan timeout) =>
            Stopwatch.GetTimestamp() - since > timeout.TotalSeconds * Stopwatch.Frequency;

        public void Dispose() => _ = CloseAsync();

        internal Task CloseAsync()
        {
            transport.Unhandle(C3Packets.SaveRequest, OnSaveRequest);
            transport.Unhandle(C3Packets.SaveWanted, OnSaveWanted);
            transport.PeerDisconnected -= Drop;
            return offers.CloseAsync();
        }

        private void OnSaveRequest(int peer, in C3SaveRequest message)
        {
            if (players.DownloadDenial(peer) != null)
            {
                Ready(peer, new C3SaveReady(C3SaveReadyStatus.Refused, request: message.Request));
                return;
            }
            C3SaveKind kind = !message.Replay && players.MaySaveMatch(peer) ? C3SaveKind.Save : C3SaveKind.Copy;
            string name = message.Name;
            bool replay = message.Replay;
            if (!offers.TryStart(peer, message.Request, token => recorder.ExportAsync(name, kind, replay, token)))
                Ready(peer, new C3SaveReady(C3SaveReadyStatus.Busy, request: message.Request));
        }

        private void OnSaveWanted(int peer, in C3SaveWanted message)
        {
            if (!offers.Active.TryGetValue(peer, out Offer? offer) || offer.Request != message.Request) return;
            if (message.Transfer == 0)
            {
                // A cancel can arrive before the peer has seen the offer.
                Drop(peer);
                return;
            }
            if (offer.Export == null || offer.Sender != null || !message.Digest.AsSpan().SequenceEqual(offer.Token))
                return;
            if (players.DownloadDenial(peer) != null)
            {
                Reject(peer, offer, C3SaveReadyStatus.Refused);
                Drop(peer);
                return;
            }
            offer.Transfer = message.Transfer;
            offer.MovedAt = Stopwatch.GetTimestamp();
            offer.Sender = C3TransferSender.Streaming(message.Transfer, C3TransferKind.MatchExport, offer.Export,
                C3MatchFiles.MaximumTransferBytes, (bytes, length) => transport.SendTransfer(peer, bytes, length, paced: true));
        }

        private void Ready(int peer, C3SaveReady ready) => transport.SendOutOfBand(peer, C3MatchSaveCodec.Ready(ready));

        private void Reject(int peer, Offer offer, C3SaveReadyStatus status)
        {
            if (offer.Sender == null)
            {
                Ready(peer, new C3SaveReady(status, request: offer.Request));
                return;
            }
            byte[] abort = new byte[C3Transfer.HeaderBytes];
            C3Transfer.WriteHeader(abort, C3Transfer.Abort, offer.Transfer);
            transport.SendTransfer(peer, abort, abort.Length, paced: false);
        }

        private void Drop(int peer) => offers.Drop(peer);

        internal sealed class Offers
        {
            private readonly Dictionary<int, Offer> active = new();
            private readonly Dictionary<int, Task> retiring = new();

            internal IReadOnlyDictionary<int, Offer> Active => active;

            internal bool TryStart(int peer, uint request, Func<CancellationToken, Task<C3MatchExportStream>> prepare)
            {
                if (retiring.TryGetValue(peer, out Task? previous) && !previous.IsCompleted) return false;
                if (active.TryGetValue(peer, out Offer? current) &&
                    (!current.Preparing.IsCompleted || current.Export == null && current.Request == request))
                    return false;
                retiring.Remove(peer);
                Drop(peer);
                active.Add(peer, new Offer(request, prepare));
                return true;
            }

            internal void Drop(int peer)
            {
                if (!active.Remove(peer, out Offer? offer)) return;
                Task finishing = offer.CloseAsync();
                retiring[peer] = retiring.TryGetValue(peer, out Task? old) && !old.IsCompleted
                    ? Task.WhenAll(old, finishing) : finishing;
            }

            internal void Prune()
            {
                foreach (int peer in retiring.Where(entry => entry.Value.IsCompleted).Select(entry => entry.Key).ToArray())
                    retiring.Remove(peer);
            }

            internal Task CloseAsync()
            {
                foreach (int peer in active.Keys.ToArray()) Drop(peer);
                return Task.WhenAll(retiring.Values);
            }
        }

        internal sealed class Offer
        {
            private readonly CancellationTokenSource cancelled = new();
            public readonly uint Request;
            public readonly byte[] Token = C3MatchSaveCodec.NewOffer();
            public readonly Task<C3MatchExportStream> Preparing;
            public long MovedAt = Stopwatch.GetTimestamp();
            public uint Transfer;
            public C3MatchExportStream? Export;
            public C3TransferSender? Sender;

            public Offer(uint request, Func<CancellationToken, Task<C3MatchExportStream>> prepare)
            {
                Request = request;
                Preparing = prepare(cancelled.Token);
            }

            public Task CloseAsync()
            {
                cancelled.Cancel();
                cancelled.Dispose();
                return Release();
            }

            private async Task Release()
            {
                try
                {
                    if (Sender != null) await Sender.StopAsync().ConfigureAwait(false);
                    else
                    {
                        C3MatchExportStream stream = await Preparing.ConfigureAwait(false);
                        await Task.Run(stream.Dispose).ConfigureAwait(false);
                    }
                }
                catch (Exception exception)
                {
                    if (Preparing.IsCompletedSuccessfully)
                        Debug.LogWarning($"C3 could not release a match export: {exception.Message}");
                }
            }
        }
    }
}
