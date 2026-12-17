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
    // The loading screen a match starts under (C3MatchFlow starts it),
    // the camera it opens over, and a file's addon prompt.
    public sealed partial class C3UIHost
    {
        // The centre of the starting units the camera opens over: the primary
        // country's, or every country's for a spectator. Returns their count.
        // Generated starting units belong to spawn points, which the setup
        // assigns to countries.
        internal static int StartCenter(PlayerSlotId primary, GeneratedMap map, C3MatchSetup? setup, out Vector3 center)
        {
            int country = (int)primary.Value - 1;
            int spawn = primary.IsValid ? setup?.SpawnPoint(country) ?? country : -1;
            Vector3 sum = Vector3.zero;
            int count = 0;
            foreach (GeneratedStartingUnit unit in map.StartingUnits)
            {
                if (spawn >= 0 && unit.PlayerIndex != spawn) continue;
                sum += C3MapObjectBuilder.ToUnityPosition(new Vector3(unit.X, unit.Y, unit.Z));
                count++;
            }
            center = count > 0 ? sum / count : Vector3.zero;
            return count;
        }

        // The same over the world a match opened, and the map's size; zero
        // for a world that is not generated. One from the server keeps the
        // starting units as genesis units of their countries.
        internal static int StartCenter(PlayerSlotId primary, IWorldSource? world, out Vector3 center, out int width,
            out int height)
        {
            center = Vector3.zero;
            width = height = 0;
            if (world is C3GeneratedWorldSource generated)
            {
                width = generated.Generated.Width;
                height = generated.Generated.Height;
                return StartCenter(primary, generated.Generated, generated.Setup, out center);
            }

            if (world is not C3MatchWorldSource { Setup: { Length: > 0 } } opened) return 0;
            width = opened.World.Blueprint.Terrain.Width;
            height = opened.World.Blueprint.Terrain.Height;
            Vector3 sum = Vector3.zero;
            int count = 0;
            foreach (GenesisEntityDeclaration entity in opened.World.Genesis.Entities)
            {
                if (entity is not UnitGenesisEntity unit || primary.IsValid && !unit.Owner.Equals(primary)) continue;
                sum += (Vector3)unit.Pose.Position;
                count++;
            }
            center = count > 0 ? sum / count : Vector3.zero;
            return count;
        }

        // openWorld: null when the launch loads the world from its server.
        // abandon: what the screens undo besides the start's own.
        private async Task LaunchAsync(C3MatchStart launched, VisualElement previousScreen,
            CancellationToken lifetimeToken, Action? abandon = null, Action<C3LoadingScreen>? describe = null)
        {
            if (controls == null || view == null || mainMenu == null) return;
            using C3MatchFlow.Transition? transition = session.Flow.TryBeginTransition();
            if (transition == null) return;
            // Custom Game and Load Game stand in the main menu, which goes and comes back with them.
            VisualElement screen = mainMenu.Contains(previousScreen) ? mainMenu : previousScreen;
            ReleaseRejoin();
            session.Rejoins.ReleaseAbandoning();
            // Nothing but the host's lifetime cancels a launch: Escape never does.
            CancellationToken cancellationToken = lifetimeToken;
            menuAudio?.SetLoading();
            menuAudio?.Dispose();
            menuAudio = null;
            C3Match? startedMatch = null;
            using var loadingCursor = new C3GameCursorSet(process, gameRoot);
            loadingCursor.Set(C3GameCursorKind.Wait);
            var loading = new C3LoadingScreen(session.Text, session.Load);
            describe?.Invoke(loading);
            controls.Add(loading);
            discordLoading = true;
            try
            {
                await loading.FadeToAsync(1, 0.35f, cancellationToken);
                loading.SetStatus(C3LoadingScreen.Step(session.Text, "generate"));
                // The native generator cannot stop; a cancelled launch leaves its
                // result to the Custom Game screen.
                IWorldSource? source = await launched.OpenWorld(cancellationToken);
                // A world from its server waits for that server first.
                loading.SetStatus(source == null ? session.Text.Key("internet.connecting", "Connecting...")
                    : C3LoadingScreen.Step(session.Text, "data"));
                await Awaitable.NextFrameAsync(cancellationToken);
                startedMatch = await launched.Launch(source, cancellationToken);
                WatchMatch(startedMatch);
                // Without a saved camera, start over this client's primary
                // country, or the whole map for a spectator.
                // A launch that loaded its world from its server has it.
                IWorldSource? world = (startedMatch as ServerProcessMatch)?.Source ?? source;
                Vector3 center = Vector3.zero;
                int width = 0, height = 0;
                int startingUnits = MatchClientOf(startedMatch)?.Players.InitialCamera == null
                    ? StartCenter(startedMatch.Sessions.OfType<C3ClientSession>().FirstOrDefault()?.PrimarySlot ?? default,
                        world, out center, out width, out height)
                    : 0;
                var cameraController = Camera.main != null ? Camera.main.GetComponent<C3TerrainCameraController>() : null;
                // A map's own start view: the editor's last, the side's, or
                // the spectators', else a spectator's over its centre.
                if (cameraController != null && MatchClientOf(startedMatch) is { Players: { InitialCamera: null } } viewer &&
                    world is C3MatchWorldSource { Setup: { Length: 0 } } map)
                {
                    PlayerSlotId side = viewer.PrimarySlot;
                    if (map.World.Scene.Views.Start(map.Editing, side) is { } view)
                    {
                        C3PresentationAttachment.ApplyPlayerCamera(Camera.main!, view);
                        cameraController.CaptureDefaultView();
                    }
                    else if (!side.IsValid)
                        (center, width, height) = (Vector3.zero, map.World.Blueprint.Terrain.Width, map.World.Blueprint.Terrain.Height);
                }
                if (cameraController != null && width > 0)
                {
                    cameraController.CenterOnWorldPoint(center, width, height);
                    cameraController.CaptureDefaultView();
                }
                screen.RemoveFromHierarchy();
                // A room's launch leaves the multiplayer screen around it.
                ReleaseMultiplayer();
                await Awaitable.NextFrameAsync(cancellationToken);
                await Awaitable.NextFrameAsync(cancellationToken);
                // A match that holds its start arrives at the shared start,
                // after every loading screen is hidden; one that does not
                // arrives while the loading screen fades.
                var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (MatchClientOf(startedMatch)?.Control.WaitingForPlayers != true) start.TrySetResult(true);
                Task arrival = startingUnits > 0 && cameraController != null
                    ? cameraController.PlayArrivalAsync(center, 1.2f, start.Task, cancellationToken)
                    : Task.CompletedTask;
                await loading.FadeToAsync(0, 0.75f, cancellationToken);
                await session.Flow.WaitForStartAsync(startedMatch, cancellationToken);
                discordLoading = false;
                start.TrySetResult(true);
                await arrival;
                ReleaseCustomGame();
                ReleaseRooms();
                ReleaseLoadGame();
                // The match runs from a file of its own: the picks and
                // copies it started from go.
                _ = C3MatchFiles.DeleteTemporaryAsync(process.UserData);
                view?.SetInputBlocked(false);
            }
            catch (Exception exception)
            {
                bool canceled = exception is OperationCanceledException && cancellationToken.IsCancellationRequested;
                if (!canceled) Debug.LogException(exception);
                launched.Abandon?.Invoke();
                abandon?.Invoke();
                if (startedMatch != null && session.Match.Current == startedMatch)
                {
                    try { await session.Match.UnloadAsync(); }
                    catch (Exception teardownFailure) { Debug.LogException(teardownFailure); }
                }
                if (!canceled)
                {
                    EnsureMenuAudio();
                    // A server's refusal reads in the player's language.
                    string message = exception switch
                    {
                        C3JoinRejectedException rejected => session.Text.Key(C3JoinRejection.Key(rejected.Reason), rejected.Message),
                        C3PresetLoadException failure => C3PresetLoadNotice.Message(session.Text, failure),
                        _ => exception.Message
                    };
                    if (previousScreen is C3LobbyRoomScreen)
                    {
                        // The room closed at Start; its members return to the list.
                        loading.RemoveFromHierarchy();
                        transition.Dispose();
                        OpenMultiplayer(message, FailureDetails(exception));
                    }
                    else
                    {
                        string? details = FailureDetails(exception);
                        if (screen.parent == null) controls.Insert(0, screen);
                        if (previousScreen is C3CustomGameScreen form) form.ShowLaunchFailure(message, details);
                        else if (previousScreen is C3LoadGameScreen panel) panel.ShowLaunchFailure(message, details);
                        else if (previousScreen is C3MultiplayerScreen browser) browser.ShowStatus(message, details);
                        else mainMenu?.ShowLaunchFailure(message, details);
                    }
                }
            }
            finally
            {
                loading.RemoveFromHierarchy();
                discordLoading = false;
            }
        }

        // A file asks for the addons it needs and the player lacks before
        // it opens (C3AddonPrompt); open goes on once they are there.
        // Cancelled, the screen takes input again. A file that cannot be
        // read opens anyway, which says why.
        private async Task OpenFileAsync(string path, VisualElement screen, Func<Task> open)
        {
            if (controls == null || lifetime == null) return;
            C3AddonNeed[] needs;
            try
            {
                needs = C3MatchAddons.Needs(await Task.Run(() =>
                    C3MatchContainer.ReadMeta(path, out _).addons ?? Array.Empty<C3MatchAddon>(), lifetime.Token));
            }
            catch (Exception exception) when (exception is System.IO.IOException or System.IO.InvalidDataException or
                UnauthorizedAccessException or C3WireFormatException or Microsoft.Data.Sqlite.SqliteException)
            {
                needs = Array.Empty<C3AddonNeed>();
            }
            catch (OperationCanceledException) { return; }

            if (controls == null || lifetime == null) return;
            if (!await C3AddonPrompt.RequireAsync(process, session.Text, controls, needs, null, lifetime.Token,
                    prompt => AddonPrompt = prompt))
            {
                AddonPrompt = null;
                if (screen is C3LoadGameScreen panel) panel.ShowLaunchFailure(string.Empty);
                else if (screen is C3CustomGameScreen form) form.ShowLaunchFailure(string.Empty);
                return;
            }

            AddonPrompt = null;
            // The versions that meet it load in this process, whichever process opens it.
            C3AddonNeeds.Pin(process.Install, needs);
            await open();
        }

        // The prompt over the menu while a file asks for its addons; null otherwise.
        internal C3AddonPrompt? AddonPrompt { get; private set; }

        // A child server that failed to start: its output, for the failure's details.
        private static string? FailureDetails(Exception exception)
        {
            for (Exception? cause = exception; cause != null; cause = cause.InnerException)
                if (cause is C3ServerStartException start) return start.Output;
            return null;
        }
    }
}
