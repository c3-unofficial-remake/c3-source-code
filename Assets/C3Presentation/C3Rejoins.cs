// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using C3Lobby;
using C3Net;
using C3Runtime;
using C3UI.Localization;
using C3World;

namespace C3Presentation
{
    // A session's way back into its remembered match:
    // the match being remembered while it loads or runs, and its rejoins,
    // the one the main menu offers, the one under the paper over a dropped
    // match, and an abandoned one giving its seat up.
    public sealed class C3Rejoins : IDisposable
    {
        private readonly C3Process process;
        private readonly C3UiText text;
        private readonly C3MatchRuntime match;
        private readonly C3SessionRooms rooms;
        // An abandoned match's rejoin, detached from any paper, giving the seat
        // up in the background until it does or its window passes.
        private C3Rejoin? abandoning;
        // When the remembered match's entry was last written.
        private long rememberedAt;

        public C3Rejoins(C3Process process, C3UiText text, C3MatchRuntime match, C3SessionRooms rooms)
        {
            this.process = process;
            this.text = text;
            this.match = match;
            this.rooms = rooms;
        }

        // The way back into the remembered match, while the main menu offers it.
        internal C3Rejoin? Offered { get; set; }

        // The way back in under the paper over a remembered match whose
        // connection dropped.
        internal C3Rejoin? Reconnect { get; set; }

        // A rejoin's pre-join connection until its launch adopts it.
        internal C3PreJoinClient? PreJoined { get; set; }

        // The joined match being remembered: its entry, and the match once
        // launched.
        internal C3RememberedMatch? Remembering { get; private set; }
        internal C3Match? RememberedMatch { get; private set; }

        // The joined match whose room host said its match server stopped, and
        // where the host said it resumed, both for the paper over its drop.
        internal C3Match? StoppedMatch { get; set; }
        internal NetworkConnectEndpoint? MovedServer { get; set; }

        // A host rejoined to the server its process left playing on, which
        // it may stop (C3Rejoin.CanStopServer), with its credential.
        internal (C3Match Match, C3JoinCredential Credential)? RejoinedHost { get; set; }

        // The remembered match while it is fresh; a stale one is forgotten.
        internal C3RememberedMatch? LoadFresh()
        {
            C3RememberedMatch? remembered = C3RememberedMatch.Load(process.Profile);
            if (remembered != null && remembered.IsFresh(DateTimeOffset.UtcNow)) return remembered;
            if (remembered != null) C3RememberedMatch.Forget(process.Profile);
            return null;
        }

        internal C3Rejoin New(C3RememberedMatch remembered) =>
            new(process, text, match.Signals, remembered, rooms.Networks.ToArray());

        // From where the match runs on, a restart can rejoin it.
        internal void Remember(C3RememberedMatch remembered)
        {
            Remembering = remembered.SeenAt(DateTimeOffset.UtcNow);
            Remembering.Save(process.Profile);
            RememberedMatch = null;
            rememberedAt = Stopwatch.GetTimestamp();
        }

        // room: the match's room; one with a key is entered again to rejoin.
        internal async Task RememberWhenServedAsync(Task<NetworkConnectEndpoint> server, C3LobbyStartMessage start,
            IC3Room? room)
        {
            if (await C3RememberedMatch.WhenServedAsync(server, start, room?.Key, room?.Coordinator) is
                { } remembered)
            {
                Remember(remembered);
            }
        }

        // The server ending the match, or refusing the seat, forgets it.
        internal void Watch(C3Match launched)
        {
            if (Remembering == null || ClientOf(launched) is not { } client) return;
            RememberedMatch = launched;
            client.Control.MatchEnded += _ => Forget(launched);
            client.Players.JoinRejected += reason =>
            {
                if (reason is C3JoinRejectReason.UnknownCredential or C3JoinRejectReason.BuildMismatch)
                    Forget(launched);
            };
        }

        internal void Forget(C3Match launched)
        {
            if (RememberedMatch != launched) return;
            Remembering = null;
            RememberedMatch = null;
            C3RememberedMatch.Forget(process.Profile);
        }

        // The remembered match is no longer this session's to keep seeing:
        // a dropped one waits for its rejoin.
        internal void StopRemembering()
        {
            Remembering = null;
            RememberedMatch = null;
        }

        // The player abandoned the match: it is forgotten at once.
        internal C3RememberedMatch ForgetAbandoned()
        {
            C3RememberedMatch abandoned = Remembering!;
            UnityEngine.Debug.Log("C3 rejoin: forgetting the remembered match: this player abandoned it.");
            StopRemembering();
            C3RememberedMatch.Forget(process.Profile);
            return abandoned;
        }

        // The host's own match, while its server would play on without it: a
        // restart rejoins it as a joiner's does, until the server ends.
        internal void RememberHosted(C3Match launched, C3JoinCredential credential, C3MatchSetup? setup, IC3Room? room)
        {
            if (launched is not ServerProcessMatch hosted ||
                C3RememberedMatch.OfHost(hosted, credential, setup, room?.Key, room?.Coordinator)
                    is not { } remembered) return;
            Remember(remembered);
            Watch(hosted);
            _ = ForgetWhenServerEndsAsync(hosted, remembered);
        }

        // Leaving a remembered match this player plays on another machine's
        // server gives its seat up: only an involuntary drop offers a rejoin.
        internal bool LeavingAbandons() =>
            match.Current is RemoteClientMatch current && current == RememberedMatch &&
            Remembering != null && ClientOf(current) is { Players: { IsJoined: true, IsSpectator: false } players } &&
            players.Result == C3PlayerResult.Playing;

        // The room's host resumed the match on another server: the paper
        // over the dropped match reaches it there, and a restart finds it
        // there.
        internal void MatchServerMoved(NetworkConnectEndpoint moved)
        {
            if (Reconnect != null) Reconnect.MoveTo(moved);
            else MovedServer = moved;
            if (Remembering != null && !moved.Equals(Remembering.Server))
            {
                Remembering = Remembering.At(moved);
                Remembering.Save(process.Profile);
            }
        }

        // The room's host says the match server stopped: the paper over the
        // dropped match turns to the stopped state; before the drop, it
        // does as it opens. current: the match the drop would be of.
        internal void MatchServerStopped(C3Match? current)
        {
            if (Reconnect != null) Reconnect.ServerStopped();
            else StoppedMatch = current;
        }

        // One at a time; a launch or another rejoin paper cancels it, and
        // quitting ends it.
        internal void GiveUpInBackground(C3Rejoin giving)
        {
            ReleaseAbandoning();
            abandoning = giving;
            giving.Gone += _ =>
            {
                if (abandoning == giving) abandoning = null;
            };
            giving.Abandon();
        }

        internal void ReleaseAbandoning()
        {
            abandoning?.Dispose();
            abandoning = null;
        }

        internal void ReleaseOffered()
        {
            Offered?.Dispose();
            Offered = null;
        }

        internal void ReleaseReconnect()
        {
            Reconnect?.Dispose();
            Reconnect = null;
        }

        internal void ReleasePreJoined()
        {
            PreJoined?.Dispose();
            PreJoined = null;
        }

        // transitioning: a launch is under way, whose match is not current yet.
        internal void Update(bool transitioning)
        {
            Offered?.Update();
            abandoning?.Update();
            Reconnect?.Update();
            PreJoined?.Update();
            KeepRemembering(transitioning);
        }

        public void Dispose()
        {
            ReleaseOffered();
            ReleaseAbandoning();
            ReleaseReconnect();
            ReleasePreJoined();
        }

        // While the remembered match loads or runs, it is seen once a minute.
        private void KeepRemembering(bool transitioning)
        {
            if (Remembering == null) return;
            if (RememberedMatch != null ? match.Current != RememberedMatch : !transitioning)
            {
                StopRemembering();
                return;
            }

            long now = Stopwatch.GetTimestamp();
            if (now - rememberedAt < 60 * Stopwatch.Frequency) return;
            rememberedAt = now;
            Remembering = Remembering.SeenAt(DateTimeOffset.UtcNow);
            Remembering.Save(process.Profile);
        }

        private async Task ForgetWhenServerEndsAsync(ServerProcessMatch hosted, C3RememberedMatch remembered)
        {
            await hosted.ServerExited;
            if (C3RememberedMatch.Load(process.Profile) is { } saved && saved.Credential == remembered.Credential)
                C3RememberedMatch.Forget(process.Profile);
        }

        private static C3ClientSession? ClientOf(C3Match? launched) => launched switch
        {
            OfflineMatch offline => offline.Client,
            ServerProcessMatch server => server.Client,
            RemoteClientMatch remote => remote.Client,
            _ => null
        };
    }
}
