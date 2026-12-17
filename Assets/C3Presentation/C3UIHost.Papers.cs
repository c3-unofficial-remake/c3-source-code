// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Audio;
using C3Gameplay;
using C3Lobby;
using C3MapGenerator;
using C3Objects;
using C3Runtime;
using C3Terrain;
using C3UI;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.CustomGame;
using C3UI.Screens.Lobby;
using C3UI.Screens.Menu;
using C3UI.Screens.Settings;
using C3UI.Screens.Statistics;
using C3UI.Screens.UnitControl;
using C3Bot;
using C3World;
using Unity.Entities;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;
using C3Net;
using C3Replication;

namespace C3Presentation
{
    // The papers over the main menu and a match: the remembered match's
    // Rejoin, the reconnect over a dropped match, and the resume over a
    // hosted match whose server stopped.
    public sealed partial class C3UIHost
    {
        // A fresh remembered match shows Rejoin with its status.
        private void OfferRejoin()
        {
            C3Rejoins rejoins = session.Rejoins;
            if (rejoins.Offered != null || mainMenu == null) return;
            if (rejoins.LoadFresh() is not { } match)
            {
                mainMenu.ShowRejoin(null, false);
                return;
            }

            rejoins.ReleaseAbandoning();
            C3Rejoin offered = rejoins.New(match);
            rejoins.Offered = offered;
            offered.Changed += () =>
            {
                if (rejoins.Offered != offered) return;
                mainMenu?.ShowRejoin(offered.Text, offered.CanRejoin, offered.CanRetry, offered.Stopped);
                mainMenu?.ShowStopServer(offered.CanStopServer);
            };
            offered.Gone += _ =>
            {
                if (rejoins.Offered != offered) return;
                rejoins.Offered = null;
                mainMenu?.ShowRejoin(null, false);
                mainMenu?.ShowStopServer(false);
            };
            mainMenu.ShowRejoin(offered.Text, false);
        }

        private void ReleaseRejoin()
        {
            session.Rejoins.ReleaseOffered();
            mainMenu?.ShowRejoin(null, false);
        }

        // The paper is gone already; the match is forgotten at once and its
        // rejoin gives the seat up in the background.
        private void AbandonRejoin()
        {
            C3Rejoin? offered = session.Rejoins.Offered;
            session.Rejoins.Offered = null;
            mainMenu?.ShowRejoin(null, false);
            if (offered != null) session.Rejoins.GiveUpInBackground(offered);
        }

        // Rejoin joins over the connection that showed the match status, or
        // tries again where the coordinator refused this player.
        private void RejoinMatch()
        {
            if (session.Rejoins.Offered is { CanRejoin: false, CanRetry: true } refused)
            {
                refused.RetryNow();
                return;
            }

            if (session.Flow.Transitioning || session.Rejoins.Offered is not { CanRejoin: true } offered || lifetime == null ||
                mainMenu == null) return;
            session.Rejoins.Offered = null;
            mainMenu.ShowRejoin(null, false);
            mainMenu.SetBusy(true);
            LaunchRejoin(offered, null);
        }

        // Joins over the connection a rejoin reached, in the match's world
        // from its server. lost: the dropped match this replaces, unloaded
        // under the loading screen.
        private void LaunchRejoin(C3Rejoin offered, C3Match? lost)
        {
            if (lifetime == null || mainMenu == null) return;
            _ = LaunchAsync(session.Flow.Rejoin(session, offered, lost), mainMenu, lifetime.Token, () =>
            {
                // Cancelled over the dropped match: it leaves as Main Menu would.
                deferred = lost != null && session.Match.Current == lost
                    ? ReturnToMainMenu
                    : OfferRejoin;
            });
        }

        // A remembered match whose connection dropped stays, frozen, under a
        // paper that reaches its server again as the main menu's Rejoin does.
        // Reconnect joins once the server answers, or tries again after a
        // refusal; Main Menu leaves, and the menu offers Rejoin.
        private void OfferReconnect(C3Match lost, C3RememberedMatch match, string failure)
        {
            if (controls == null || view == null) return;
            C3Rejoins rejoins = session.Rejoins;
            rejoins.StopRemembering();
            CloseCheats();
            settings?.Close();
            addons?.Close();
            ReleaseSaveDialog();
            CloseStatistics();
            CloseResult();
            gameMenu?.RemoveFromHierarchy();
            gameMenu = null;
            // The rejoin goes online on its own, as from the main menu.
            if (session.Rooms.MatchRoom is { Key: { } room }) Debug.Log($"C3 online: leaves room {room}; the reconnect enters it again.");
            ReleaseOnline();
            C3ConfirmDialog paper = new("@ui.reconnect.title", string.Empty, "@ui.reconnect.reconnect",
                "@menu.btn.backtomainmenu") { name = "match-disconnected" };
            Label message = paper.Q<Label>("message");
            rejoins.ReleaseAbandoning();
            C3Rejoin offered = rejoins.New(match);
            disconnected = paper;
            rejoins.Reconnect = offered;
            void ShowReason(string? reason)
            {
                message.text = reason ?? string.Empty;
                message.style.display = reason == null ? DisplayStyle.None : DisplayStyle.Flex;
            }
            // Why: a refusal, the last try's failure, else the drop itself.
            void ShowReconnect(bool shown) =>
                paper.ConfirmButton.style.display = shown ? DisplayStyle.Flex : DisplayStyle.None;
            void Show()
            {
                ShowReason(offered.Reason ?? failure);
                ShowReconnect(offered.CanRejoin || offered.CanRetry);
            }
            offered.Changed += () =>
            {
                if (rejoins.Reconnect == offered) Show();
            };
            // A match that ended says so; nothing is left to reconnect to.
            offered.Gone += shown =>
            {
                if (rejoins.Reconnect != offered) return;
                rejoins.Reconnect = null;
                ShowReason(shown ?? failure);
                ShowReconnect(false);
            };
            paper.Confirmed += () =>
            {
                if (session.Flow.Transitioning || disconnected != paper) return;
                if (offered is { CanRejoin: false, CanRetry: true })
                {
                    offered.RetryNow();
                    return;
                }

                if (!offered.CanRejoin) return;
                rejoins.Reconnect = null;
                disconnected = null;
                paper.RemoveFromHierarchy();
                LaunchRejoin(offered, lost);
            };
            paper.Cancelled += () =>
            {
                if (session.Flow.Transitioning || disconnected != paper) return;
                // A server gone for good leaves nothing for the menu's Rejoin.
                if (offered.CanLeave) offered.Abandon();
                ReleaseReconnect();
                ReturnToMainMenu();
            };
            Show();
            if (rejoins.StoppedMatch == lost) offered.ServerStopped();
            if (rejoins.MovedServer is { } moved) offered.MoveTo(moved);
            rejoins.StoppedMatch = null;
            rejoins.MovedServer = null;
            paper.Open(controls);
            view.SetInputBlocked(true);
            paper.schedule.Execute(() => paper.CancelButton.Focus()).ExecuteLater(1);
        }

        private void ReleaseReconnect()
        {
            session.Rejoins.ReleaseReconnect();
            disconnected?.RemoveFromHierarchy();
            disconnected = null;
        }

        // The host's match server stopped unexpectedly: a paper over the
        // frozen match offers Continue, which resumes it from its file's
        // latest checkpoint for every seat (C3HostLaunch.Resume), or Main
        // Menu, which leaves it.
        internal void OfferResume(C3Match lost, Action resume)
        {
            if (controls == null || view == null) return;
            CloseCheats();
            settings?.Close();
            addons?.Close();
            ReleaseSaveDialog();
            CloseStatistics();
            CloseResult();
            gameMenu?.RemoveFromHierarchy();
            gameMenu = null;
            C3ConfirmDialog paper = new("@ui.reconnect.title",
                session.Text.Key("ui.match.server_stopped", "The match server stopped unexpectedly."),
                "@menu.btn.continue", "@menu.btn.backtomainmenu") { name = "match-server-stopped" };
            disconnected = paper;
            paper.Confirmed += () =>
            {
                if (session.Flow.Transitioning || disconnected != paper) return;
                disconnected = null;
                paper.RemoveFromHierarchy();
                resume();
            };
            paper.Cancelled += () =>
            {
                if (session.Flow.Transitioning || disconnected != paper) return;
                ReleaseReconnect();
                ReleaseHosted();
                ReturnToMainMenu();
            };
            paper.Open(controls);
            view.SetInputBlocked(true);
            paper.schedule.Execute(() => paper.ConfirmButton.Focus()).ExecuteLater(1);
        }

        // The stopped match again on a new child server, under the loading
        // screen: the host rejoins its seat, its joiners theirs.
        private void ResumeHostedMatch(C3Match lost, C3HostLaunch stopped, C3LobbyStart start,
            C3LobbySummary summary)
        {
            if (lifetime == null || mainMenu == null) return;
            C3MatchStart resumed;
            try
            {
                resumed = session.Flow.ResumeHosted(lost, stopped, start, summary, lifetime.Token);
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
                ReleaseHosted();
                deferred = ReturnToMainMenu;
                return;
            }

            _ = LaunchAsync(resumed, mainMenu, lifetime.Token);
        }

        // The flow watches the match's end (C3MatchFlow.Watch); these
        // papers and the main menu show it.
        internal void WatchMatch(C3Match match)
        {
            if (lifetime != null) session.Flow.Watch(match, lifetime.Token);
        }

        private void OnMatchDropped(C3Match lost, C3RememberedMatch match, string failure) =>
            OfferReconnect(lost, match, failure);

        private void OnHostedServerStopped(C3Match lost, C3HostLaunch stopped, C3LobbyStart start,
            C3LobbySummary summary) =>
            OfferResume(lost, () => ResumeHostedMatch(lost, stopped, start, summary));

        private void OnMatchEnded(C3Match match, string failure)
        {
            settings?.Close();
            addons?.Close();
            gameMenu = null;
            result = null;
            statistics = null;
            EnsureMenuAudio();
            ShowMainMenu();
            // The failure's details would title it a start failure; the log has them.
            mainMenu?.ShowLaunchFailure(match is ServerProcessMatch { ServerStoppedUnexpectedly: true }
                ? session.Text.Key("ui.match.server_stopped", "The match server stopped unexpectedly.")
                : failure);
        }
    }
}
