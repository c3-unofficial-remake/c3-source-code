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
    // Escape, the interface hotkeys, pause, speed and screenshots.
    public sealed partial class C3UIHost
    {
        // Under every open dialog (C3Layers). In the original Escape cancels
        // an order mode or placement, or else unpauses; it never opens the
        // game menu.
        private bool MatchEscape()
        {
            // Nothing but the host's lifetime cancels a launch.
            if (session.Flow.Transitioning) return true;
            if (MatchHud() is not { } hud) return false;
            if (!hud.HandleEscape()) ResumeGame();
            return true;
        }

        // A match command armed from the HUD, with its gesture (a Shift line
        // under way), goes before the tool windows; a palette's pick is its
        // window's to drop, and the editor's own tools keep their order.
        private bool MatchEscapeArmed() =>
            !session.Flow.Transitioning && MatchClient() is { } client && !client.Editing.PlacementDefinition.HasValue &&
            !client.Editing.Tools && MatchHud() is { HasSelectedCommand: true } hud && hud.HandleEscape();

        private bool MatchEscapeOverTools(VisualElement window) =>
            MatchEscapeArmed() || ResumesOver(window) && MatchEscapeResumesFirst();

        // The cheats' windows and the spectator controls; a replay's Record,
        // Cameras and Photo windows close without resuming, so closing Record
        // at its Out mark does not play past it.
        private bool ResumesOver(VisualElement window) =>
            window == CheatsBar || window == CheatsPlayers || window is C3CheatsPanel or C3CheatsDialog ||
            spectatorControls is { } controls && (window == controls.Players || window == controls.Window);

        // In the original Escape unpauses whatever panels are open; only an
        // order mode, a placement or a query window takes it first. So the
        // player's own pause ends before a tool window closes, and a pause
        // the player cannot end leaves Escape to the windows. An armed
        // palette pick or start is a placement: its window drops it first.
        private bool MatchEscapeResumesFirst()
        {
            // A text field, the chat, photo mode or the Cameras window keeps
            // the keyboard, as under no window (UnitControlView.HandleEscape).
            if (session.Flow.Transitioning || gameMenu != null || SettingsOpen || disconnected != null ||
                session.MapEditor.IsOpen && !session.MapEditor.InPlay || MatchHud()?.IsKeyboardInputBlocked == true) return false;
            C3ClientSession? client = MatchClient();
            if (client != null && (client.Editing.PlacementDefinition.HasValue || client.Editing.PlacingStart != null)) return false;
            bool resumes = session.Match.Current switch
            {
                ReplayMatch replay => replay.IsPaused && spectatorControls != null,
                OfflineMatch offline => offline.PlayerPaused && EscapeResumes(true, client),
                ServerProcessMatch or RemoteClientMatch => client != null && EscapeEndsPlayersPause(client),
                _ => false
            };
            if (resumes) SetPaused(false);
            return resumes;
        }

        // A playing player (or a spectator alone with bots) ends a player's
        // pause or a drop's; the server turns anyone else down.
        internal static bool EscapeEndsPlayersPause(C3ClientSession client) =>
            client.Control.ResumeEndsPause && PausesAsPlayer(client) && EscapeResumes(client.Control.IsPaused, client);

        private void ResumeGame()
        {
            if (EscapeResumes(MatchPaused(), MatchClient())) SetPaused(false);
        }

        private bool MatchPaused() => session.Match.Current switch
        {
            ReplayMatch replay => replay.IsPaused,
            OfflineMatch offline => offline.IsPaused,
            ServerProcessMatch server => server.IsPaused,
            RemoteClientMatch remote => remote.IsPaused,
            _ => false
        };

        // The start hold also reads as paused, but the host's resume there
        // starts without the players still loading: only the Pause key may.
        public static bool EscapeResumes(bool paused, C3ClientSession? client) =>
            paused && client?.Control.WaitingForPlayers != true &&
            client?.Control.Holds.HasFlag(C3PauseHolds.MissionDialog) != true;

        private void HandleInterfaceHotkeys()
        {
            UnitControlView? hud = MatchHud();
            if (session.Flow.Transitioning || SettingsOpen || saveDialog != null || MatchLoadOpen || result != null ||
                disconnected != null || hud == null) return;
            if (process.Hotkeys.Released("interface:gamemenu") && Time.frameCount > menuOpenedFrame)
            {
                if (gameMenu != null)
                {
                    if (!gameMenu.IsConfirming && gameMenu.TransferDialog == null) ContinueGame();
                }
                else if (!hud.IsKeyboardInputBlocked || session.Ui.IsGameMenuPassThrough)
                {
                    hud.RequestGameMenu();
                }
                return;
            }
            if (gameMenu == null && !hud.IsTypingBlocked && process.Hotkeys.Pressed("camera:photo"))
            {
                TogglePhotoMode();
                return;
            }
            if (gameMenu != null || hud.IsKeyboardInputBlocked) return;
            if (process.Hotkeys.Pressed("interface:cheats")) { OpenCheats(); return; }
            // Ctrl+F also toggles the fog in the Editor, as in the original;
            // spectators toggle theirs in their own controls.
            if (process.Hotkeys.Pressed("interface:fog") && MatchClient() is { Editing: { Available: true } } editor &&
                !editor.Players.IsSpectator)
            {
                editor.Players.ShowFog(!FogDrawn(editor));
                if (CheatsBar != null) CheatsBar.Fog.SetValueWithoutNotify(FogDrawn(editor));
            }
            // The original has no quick load key.
            if (process.Hotkeys.Pressed("interface:quicksave") && MatchClient() is { } saver &&
                C3MatchSave.MayQuickSave(saver)) QuickSave();
            if (process.Hotkeys.Pressed("interface:viewcollision"))
            {
                session.Overlays.OccupiedCells.Enabled = !session.Overlays.OccupiedCells.Enabled;
                CheatsBar?.Passability.SetValueWithoutNotify(session.Overlays.OccupiedCells.Enabled);
            }
            bool full = process.Hotkeys.Pressed("interface:screenshotfull");
            if ((full || process.Hotkeys.Pressed("interface:screenshot")) && screenshotTask is not { IsCompleted: false })
                screenshotTask = TakeScreenshotAsync(full);
        }

        private async Task TakeScreenshotAsync(bool includeInterface)
        {
            if (Camera.main is not { } camera || lifetime == null) return;
            try
            {
                string directory = process.UserData.Screenshots;
                string path = System.IO.Path.Combine(directory, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff") + ".png");
                await C3Screenshots.Capture(camera, includeInterface, path, lifetime.Token);
                Debug.Log("Screenshot saved: " + path);
            }
            catch (OperationCanceledException) { }
            catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException)
            {
                Debug.LogException(exception);
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }
        }

        // A mission dialog takes normal HUD input, but the player can set
        // or clear their own pause while the dialog holds the match.
        private bool PauseHotkeyAllowed() =>
            MatchHud()?.IsTypingBlocked != true ||
            session.Match.Current is { IsLocalPlay: true } &&
            MatchClient()?.Control.Holds.HasFlag(C3PauseHolds.MissionDialog) == true &&
            session.Ui.IsGameMenuPassThrough && !session.Ui.IsMenuInputBlocked &&
            !session.Ui.IsLoadingScreenActive && !session.Ui.IsTyping;

        internal void TogglePause()
        {
            switch (session.Match.Current)
            {
                case ReplayMatch replay:
                    SetPaused(!replay.IsPaused);
                    break;
                case OfflineMatch offline:
                    SetPaused(!offline.PlayerPaused);
                    break;
                case ServerProcessMatch server:
                    SetPaused(!server.Client.Control.ResumeEndsPause);
                    break;
                case RemoteClientMatch remote:
                    SetPaused(!remote.Client.Control.ResumeEndsPause);
                    break;
            }
        }

        // The Pause key's pause or resume, and /pause and /resume's.
        internal void SetPaused(bool paused)
        {
            // The editor's Edit stops the match itself; its Play pauses as a match.
            if (session.Flow.Transitioning || gameMenu != null || SettingsOpen || disconnected != null ||
                session.MapEditor.IsOpen && !session.MapEditor.InPlay) return;
            switch (session.Match.Current)
            {
                case ReplayMatch replay:
                    if (replay.IsPaused != paused) spectatorControls?.TogglePause();
                    break;
                case OfflineMatch offline:
                    offline.SetPaused(paused);
                    break;
                case ServerProcessMatch server:
                    server.SetPaused(paused);
                    break;
                case RemoteClientMatch remote:
                    remote.SetPaused(paused);
                    break;
            }
        }

        // The menu's Pause follows the Pause key: a player still in the
        // match may pause, unless the pause rule of a match of several
        // humans is Off; a spectator, a replay and the start hold show none,
        // but a spectator alone with bots pauses as a player does. A match
        // only this machine plays shows none either: the open menu already
        // holds it, and the pause paper names the keys that resume it.
        private void ConfigurePause(C3InGameMenu menu)
        {
            if (session.Match.Current is { IsLocalPlay: true }) return;
            switch (session.Match.Current)
            {
                case ServerProcessMatch or RemoteClientMatch when MatchClient() is { } client && PausesAsPlayer(client):
                    menu.ConfigurePause(client.Control.ResumeEndsPause, client.Control.PauseRule == C3PauseRule.Off
                        ? session.Text.Key("ui.match.pauses_off", "The match rules turn pauses off.")
                        : null);
                    break;
            }
        }

        private static bool PausesAsPlayer(C3ClientSession client) =>
            (client.Players.Alone || !client.Players.IsSpectator && client.Players.Result == C3PlayerResult.Playing) &&
            !client.Control.WaitingForPlayers;

        // Whether the Pause key may switch the pause here, as the menu's
        // Pause shows it: the server turns down any other player's request.
        private bool PauseAvailable() => session.Match.Current switch
        {
            ReplayMatch => true,
            OfflineMatch => !session.MapEditor.IsOpen || session.MapEditor.InPlay,
            ServerProcessMatch or RemoteClientMatch => MatchClient() is { } client && PausesAsPlayer(client) &&
                client.Control.PauseRule != C3PauseRule.Off,
            _ => false
        };

        private void StepSpeed(int direction)
        {
            if (session.Match.Current is ReplayMatch)
            {
                if (!session.Flow.Transitioning && gameMenu == null && !SettingsOpen) spectatorControls?.StepSpeed(direction);
                return;
            }

            if (session.Flow.Transitioning || gameMenu != null || SettingsOpen || disconnected != null ||
                MatchClient() is not { } client ||
                MatchHud()?.IsKeyboardInputBlocked == true) return;
            if (MatchPresets(client).NearestSpeed(client.Control.Speed) == 0 &&
                (direction < 0 ? !client.Control.IsPaused : client.Control.IsPaused))
            {
                TogglePause();
                return;
            }

            client.Control.StepSpeed(direction);
        }

        // The host of a match whose speed it may change changes it; others
        // see it fixed.
        private C3MatchSpeedSetting? MatchSpeedSetting() => MatchClient() is { } client
            ? new C3MatchSpeedSetting(MatchPresets(client).Speeds.Rows,
                () => MatchPresets(client).NearestSpeed(client.Control.Speed),
                () => client.Players.MayControlMatch && client.Control.SpeedAdjustable,
                preset => client.Control.RequestSpeed(MatchPresets(client).Speeds.Rows[preset].Speed),
                () => !client.Players.MayControlMatch ? "@ui.match.speed_not_host"
                    : !client.Control.SpeedAdjustable ? "@ui.match.speed_not_adjustable"
                    : null)
            : null;

        private static C3MatchPresets MatchPresets(C3ClientSession client) =>
            C3WorldCatalogAccess.TryGet(client.World.EntityManager, out C3WorldCatalogs? catalogs)
                ? catalogs.Presets
                : C3MatchPresets.None;
    }
}
