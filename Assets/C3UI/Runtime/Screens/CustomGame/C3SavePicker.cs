// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.Menu;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.CustomGame
{
    // What a Custom Game or a room starts from: the generated map, or a match
    // file to continue. Load Save opens the Load Game list of the saves that
    // continue and the original battles, missions and maps, which it imports
    // here into a match file at tick 0 (C3MatchImport) to continue the same
    // way; with one loaded, the same button goes back to a random map. Only the host, or a hosted room's controller, has the button; the
    // controller also picks from its server's own matches.
    internal sealed class C3SavePicker
    {
        private readonly C3Button button;
        private readonly VisualElement screen;
        private readonly C3Process process;
        private readonly C3UiText text;
        private C3LoadGameScreen? browser;
        private bool loaded;
        private IReadOnlyList<C3MatchListing> roomMatches = Array.Empty<C3MatchListing>();

        public C3SavePicker(C3Process process, C3UiText text, VisualElement screen, bool host)
        {
            this.process = process;
            this.text = text;
            this.screen = screen;
            button = screen.Q<C3Button>("load-save");
            // The list lies beside the screen: it goes with it.
            screen.RegisterCallback<DetachFromPanelEvent>(_ => Close());
            button.style.display = host ? DisplayStyle.Flex : DisplayStyle.None;
            button.clicked += () =>
            {
                if (loaded) Picked?.Invoke(null, null, false);
                else Open();
            };
            Show(null);
        }

        // The host picked a save's path and checkpoint (null: the last
        // saved), or the generated map (a null path).
        // asNewMatch: the match goes on in a cut copy, made when it starts.
        public event Action<string?, ulong?, bool>? Picked;

        // A hosted room's controller picked one of its server's own matches
        // by file name, and a checkpoint (null: the last saved).
        public event Action<string, ulong?>? RoomMatchPicked;

        // Whether this player may pick: a hosted room's controller changes.
        public bool Shown
        {
            set
            {
                button.style.display = value ? DisplayStyle.Flex : DisplayStyle.None;
                if (!value) Close();
            }
        }

        // The hosted room's own matches, while this player controls it.
        public void SetRoomMatches(IReadOnlyList<C3MatchListing> matches)
        {
            roomMatches = matches;
            browser?.SetRoomMatches(matches);
        }

        // The room's or Custom Game's save, by name, or none.
        public void Show(string? saveName)
        {
            loaded = saveName != null;
            if (loaded) button.SetCaptionKey("ui.rejoin.random_map", "Random map");
            else button.SetCaptionKey("ui.custom_game.from_save", "From Save");
        }

        // The host's pick could not be continued: back to the generated map.
        public void Reset() => Show(null);

        private void Open()
        {
            if (browser != null) return;
            string gameRoot = process.Install.ResolveGameRoot();
            browser = new C3LoadGameScreen(process, text, gameRoot, C3LoadGameMode.PickSave);
            // Over the whole screen, as Load Game from the main menu: a room
            // fills less than the window, and the bands beside it would show.
            browser.style.position = Position.Absolute;
            browser.style.left = browser.style.right = browser.style.top = browser.style.bottom = 0;
            browser.BackRequested += Close;
            if (roomMatches.Count != 0) browser.SetRoomMatches(roomMatches);
            browser.RoomContinueRequested += (name, tick) =>
            {
                Close();
                RoomMatchPicked?.Invoke(name, tick);
            };
            C3LoadGameScreen opened = browser;
            opened.LoadRequested += map => _ = ImportAsync(opened, gameRoot, map, opened.SelectedName, opened.SelectedSides);
            browser.ContinueRequested += (path, tick, asNewMatch) =>
            {
                Close();
                Picked?.Invoke(path, tick, asNewMatch);
            };
            (screen.GetFirstAncestorOfType<C3ControlsRoot>() ?? screen).Add(browser);
        }

        // An original map continues as its imported match file, from its
        // only checkpoint, as a new match.
        private async Task ImportAsync(C3LoadGameScreen opened, string gameRoot, string map, string? title,
            IReadOnlyDictionary<string, string>? sides)
        {
            opened.ShowLaunching();
            opened.ShowProgress(text.Key("ui.load_game.importing", "Preparing the map..."));
            string imported;
            try
            {
                var minimapTime = System.Diagnostics.Stopwatch.StartNew();
                byte[]? minimap = await MinimapAsync(process, gameRoot, map);
                Debug.Log(FormattableString.Invariant($"C3 import: the minimap of {map} took {minimapTime.ElapsedMilliseconds} ms."));
                imported = await C3MatchImport.ImportAsync(gameRoot, process.Install, map, title, process.UserData.Imported,
                    CancellationToken.None, sides, minimap, C3Presentation.C3ReplayImages.Preview(minimap));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Whatever the map's decoder or the server world throws, the
                // list takes its input back and says why.
                Debug.LogException(exception);
                if (browser == opened) opened.ShowLaunchFailure(exception.Message);
                return;
            }

            if (browser != opened) return;
            Close();
            // A new match from its one checkpoint, tick 0 for an original map
            // and the saved tick for our own: the played match goes into a
            // file of its own among the match files, never the import.
            Picked?.Invoke(imported, null, true);
        }

        // The map's minimap terrain (C3GeneratedMapPreview), which the room
        // previews; without it the preview stays empty.
        internal static async Task<byte[]?> MinimapAsync(C3Process process, string gameRoot, string map)
        {
            if (C3MapFiles.IsMap(map)) return await Task.Run(() => C3MapFiles.Minimap(map));
            return null;
        }

        private void Close()
        {
            browser?.RemoveFromHierarchy();
            browser = null;
        }
    }
}
