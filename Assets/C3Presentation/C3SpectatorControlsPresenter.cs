// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using C3Objects;
using C3Runtime;
using C3Terrain;
using C3UI;
using C3UI.Controls.Hud;
using C3UI.Localization;
using C3UI.Screens.UnitControl;
using C3World;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;
using C3Replication;

namespace C3Presentation
{
    // Replays and live spectators share player switching, all-seeing and
    // the floating window. Only replays have playback and seek controls.
    internal sealed class C3SpectatorControlsPresenter : IDisposable
    {
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly float[] BaseSpeeds = { 0.25f, 0.5f, 1f, 2f, 4f, 8f };
        // The replay's speeds: the base steps and, once the world's catalogs
        // are in, the match's game speed presets, as a match plays them.
        private float[] Speeds = BaseSpeeds;
        private bool presetSpeeds;
        private readonly C3Match match;
        private readonly C3RecorderDocument recorder;
        private readonly bool ownsRecorder;
        private readonly C3ClientSession client;
        private readonly IC3ReplayPlayer? replay;
        private readonly UnitControlView view;
        private readonly VisualElement root = new() { name = "replay-hud", pickingMode = PickingMode.Ignore };
        private readonly List<PlayerSlotId> slots = new();
        // A replica that never finishes drawing lets the frame go after this.
        private const float HoldSeconds = 10f;
        private readonly VisualElement seekFrame = new() { name = "replay-seek-frame", pickingMode = PickingMode.Ignore };
        private readonly C3LocalizedLabel seekLabel = new() { pickingMode = PickingMode.Ignore };
        // The held frame's texture, kept for the next seek.
        private RenderTexture? frame;
        // Real time the frame has been held since, while it is.
        private float? heldSince;
        // Whether playback goes on once the held seek is drawn: a seek
        // pauses it until then, and the pause button sets this meanwhile.
        private bool resumeAfterSeek;
        private int shownEyes = -1;
        private const double SwitchInterval = 0.25;
        private readonly Func<double> switchTime;
        private double nextSwitch;
        private int? pendingChoice;
        private C3PlayerScores? shownScores;
        private readonly C3ReplayMinimapPreview? minimapPreview;
        // Following a recorded player: their camera drives the viewer's, their
        // selection and its panel replace the viewer's, read-only, and their
        // cursor and box drag draw over the HUD, until the viewer moves
        // the camera, picks the free camera or watches everyone.
        private readonly VisualElement followedCursor = new() { name = "replay-followed-cursor", pickingMode = PickingMode.Ignore };
        private const float FollowedOpacity = .6f;
        private PlayerSlotId? followed;
        private bool freeCamera;
        private Ease cameraEase;
        private Ease pointerEase;
        // The followed cursor as drawn: on the panel and on the screen.
        private (Vector2 Panel, Vector2 Screen)? shownPointer;
        // The view follow set last; any other means the viewer moved,
        // turned or zoomed the camera.
        private (Vector3 Position, Quaternion Rotation, float FieldOfView, bool Orthographic, float Size)? followedView;
        private VisualElement? hoveredElement;
        // The selection showed the followed player's last frame.
        private bool selectionFollowed;
        private C3RecordedPlayerView? liveTrack;
        private C3SelectionRectangleOverlay? followedBox;
        private bool followedBoxShown;
        // The ground the followed box was pressed on, by its track and drag
        // start's tick: the box grows from there as the player's did.
        private (C3RecordedPlayerView Track, ulong Tick, Vector3? Ground)? followedBoxStart;
        // The followed track's inputs seen so far: each later click or box of
        // theirs that picked something voices their selection.
        private int followedInputsSeen;
        // A live watch at the stream's edge shows the knob at the end and Live
        // for the length, as a video site's live player does: the edge moves
        // in steps as the stream's status and chunks arrive, and playback
        // waits at it, so any knob drawn there would jitter. A seek back
        // leaves it; catching up within LiveEdgeSeconds pins it again, and
        // falling LeaveEdgeSeconds behind (a pause) leaves it too.
        private const double LiveEdgeSeconds = 3;
        private const double LeaveEdgeSeconds = 10;
        private bool atLiveEdge = true;
        // A live watch's stream ended with a reason: what arrived plays on to
        // its end, and nothing is left to seek to.
        private bool streamLost;

        private readonly C3Process process;
        private readonly C3UiText text;
        // What a followed player's cursor is drawn with.
        internal C3GameCursorSet Cursors { get; }

        // player: the replay the controls play when match is no replay (the
        // editor's, which its own client watches: C3InPlaceReplay).
        public C3SpectatorControlsPresenter(C3Process process, C3UiText text, C3Match match, C3ClientSession client, UnitControlView view,
            Func<double>? switchTime = null, IC3ReplayPlayer? player = null, C3RecorderDocument? authoring = null)
        {
            this.process = process;
            this.text = text;
            this.match = match;
            this.client = client;
            replay = player ?? match as ReplayMatch;
            recorder = authoring ?? new C3RecorderDocument(replay?.Recorder ?? new C3ReplayRecorderPart(),
                process.Settings.Current.VideoInterface);
            ownsRecorder = authoring == null;
            this.view = view;
            this.switchTime = switchTime ?? (() => Time.realtimeSinceStartupAsDouble);
            Cursors = new C3GameCursorSet(process, process.Install.ResolveGameRoot());
            Window =replay != null ? new C3HudReplayWindow() : null;
            root.style.position = Position.Absolute;
            root.style.left = root.style.top = root.style.right = root.style.bottom = 0;
            List<(string, string?, string, Color, string?)> rows = new();
            var participants = replay != null ? RecordedPlayers(replay) : LivePlayers();
            foreach ((PlayerSlotId slot, string name, string? bot, string? tooltip, string country, int color) in participants)
            {
                slots.Add(slot);
                rows.Add((name, bot, text.Country(country), C3PlayerColors.FlagIn(Palette, color), tooltip));
            }

            Players.SetPlayers(rows);
            view.SetOverlay(root);
            if (Window != null)
            {
                Window.Previews = replay!.Minimap != null;
                if (replay.Minimap is { } minimapSamples)
                {
                    minimapPreview = new C3ReplayMinimapPreview(process, minimapSamples, replay.ReadMinimap,
                        process.Install.ResolveGameRoot(),
                        liveTerrain: () => view.Minimap?.Terrain,
                        addons: C3WorldCatalogAccess.TryGet(client.World.EntityManager, out C3WorldCatalogs? recorded)
                            ? ((C3ObjectCatalog)recorded.Objects).Assets.Addons : null);
                    minimapPreview.Changed += Window.SetPreview;
                    minimapPreview.ScoresChanged += ShowPreviewScores;
                    ShowPreviewScores(null);
                    minimapPreview.Loading += Window.MarkPreviewLoading;
                    Window.PreviewRequested += ShowTerrain;
                    Window.PreviewRequested += Preview;
                    Window.PreviewHidden += minimapPreview.Hide;
                }
                Window.SetSpeeds(Speeds);
                Window.PauseToggled += TogglePause;
                Window.SpeedChosen += speed => replay?.SetSpeed(speed);
                Window.SeekRequested += Seek;
                Window.StepRequested += SeekBy;
                Window.FollowChosen += ChooseFollow;
                // Leaving is the game menu's; the badge or the hotkey reopens it.
                Window.Closed += () => C3Layers.SetWindowVisible(Window, false);
                view.ShowWindow(Window);
            }
            else
            {
                Players.ShowCameraMode = true;
                Players.FollowChosen += ChooseFollow;
            }
            Players.EyesChosen += Watch;
            Players.Closed += () => C3Layers.SetWindowVisible(Players, false);
            view.ShowWindow(Players);
            followedCursor.style.position = Position.Absolute;
            followedCursor.style.display = DisplayStyle.None;
            followedCursor.style.opacity = FollowedOpacity;
            root.Add(followedCursor);
            ShowBadge();
            process.Settings.Changed += ShowBadge;
            view.BadgeClicked += ToggleReplayWindow;
            view.PlayersClicked += TogglePlayers;
            view.RecordClicked += OnRecordClicked;
            view.CamerasClicked += OnCamerasClicked;
            view.FreeCameraToggled += ToggleFreeCamera;
            view.ShowRecordEntry(replay is { IsLiveSpectator: false });
            if (replay != null)
            {
                replay.SeekFailed += ShowSeekFailure;
                replay.Failed += ShowPlaybackFailure;
                replay.SeekStarted += Freeze;
                replay.SeekStarted += SnapFollow;
            }
            // It lies under the HUD layout, outside its style sheet.
            seekFrame.styleSheets.Add(Resources.Load<StyleSheet>("C3HudLayout"));
            seekFrame.AddToClassList("replay-seek-frame");
            // The frame lies beside the HUD, under no session's root: its text is this one's.
            C3UiText.ApplyKey(seekLabel, "ui.replay.seeking", "Seeking…", text);
            seekFrame.Add(seekLabel);
            Update();
            if (replay?.Failure is { } failure) ShowPlaybackFailure(failure);
        }

        public C3Match Match => match;
        // The replay the controls play, if any.
        internal IC3ReplayPlayer? Replay => replay;
        public C3HudReplayWindow? Window { get; }
        internal bool ReplayWindowVisible => Window != null && Window.style.display != DisplayStyle.None;
        internal void ShowReplayWindow()
        {
            if (Window != null) C3Layers.SetWindowVisible(Window, true);
        }
        public C3HudSpectatorPlayers Players { get; } = new();

        // A seek is held: its target is not drawn yet, and playback waits.
        public bool Seeking => heldSince != null;

        public void TogglePause()
        {
            if (replay == null) return;
            if (heldSince != null) resumeAfterSeek = !resumeAfterSeek;
            // Stopped at the recorder's Out, Continue plays its stretch again
            // from In; a seek past Out plays on from where it went.
            else if (replay.IsPaused && Bounds is { } bounds && replay.Tick >= bounds.To && replay.Tick == StoppedAt)
            {
                replay.Seek(bounds.From);
                // Plays once the seek has drawn, as a seek's hold resumes.
                resumeAfterSeek = true;
            }
            else replay.SetPaused(!replay.IsPaused);
        }

        // Paused, also once a seek in flight lands: its hold resumes nothing.
        internal void Pause()
        {
            resumeAfterSeek = false;
            replay?.SetPaused(true);
        }

        // From 0, the start, to 1, the end.
        public void Seek(float fraction)
        {
            if (replay == null) return;
            SeekTo((ulong)(fraction * replay.EndTick));
        }

        public void SeekTo(ulong target)
        {
            if (replay == null || streamLost) return;
            if (Behind(replay, target) > LiveEdgeSeconds) atLiveEdge = false;
            replay.Seek(target);
        }

        public void SeekBy(int seconds)
        {
            if (replay == null || streamLost) return;
            long target = (long)replay.Tick + (long)seconds * replay.TicksPerSecond;
            if (seconds < 0) atLiveEdge = false;
            replay.Seek((ulong)Math.Max(0, target));
        }

        // A client script's seek, to a tick: the next Update starts it, as
        // a click does, since the frame it holds renders the camera at once.
        internal void QueueSeek(ulong tick) => scriptSeek = tick;

        private ulong? scriptSeek;

        internal bool SeekPending => scriptSeek != null;

        // A client script's choice of eyes: a country's slot, or none for
        // everyone; false for a slot no playing country holds.
        internal bool Watch(PlayerSlotId slot)
        {
            int index = slots.IndexOf(slot);
            if (slot.IsValid && index < 0) return false;
            Watch(slot.IsValid ? index + 1 : 0);
            return true;
        }

        // A client script's pause: a held seek resumes or stays paused once drawn.
        internal void SetPaused(bool paused)
        {
            if (replay == null) return;
            if (heldSince != null) resumeAfterSeek = !paused;
            else replay.SetPaused(paused);
        }

        internal bool Paused => heldSince != null ? !resumeAfterSeek : replay?.IsPaused ?? client.Control.IsPaused;

        internal C3ClientSession Client => client;

        public PlayerSlotId Watched => replay?.Watched ?? client.Players.Watched;

        public bool FogHidden => replay?.HidesFog ?? client.Players.FogShown == false;

        // The fog off or on for the watched country, as its key switches it.
        internal void HideFog(bool hidden)
        {
            if (replay != null) replay.HideFog(hidden);
            else client.Players.ShowFog(hidden ? false : null);
        }

        // The first chosen segment's In and Out while the video recorder is
        // open (C3RecorderMode), where playback stops; null: none.
        internal (ulong From, ulong To)? Bounds { get; set; }

        // The tick the recorder stopped playback at, at Out or where a
        // preview ended; Continue from there plays the stretch again.
        internal ulong? StoppedAt { get; set; }

        public void StepSpeed(int direction)
        {
            if (replay == null) return;
            int current = 0;
            for (int index = 1; index < Speeds.Length; index++)
            {
                if (Math.Abs(Speeds[index] - replay.Speed) < Math.Abs(Speeds[current] - replay.Speed)) current = index;
            }

            replay.SetSpeed(Speeds[Math.Clamp(current + direction, 0, Speeds.Length - 1)]);
        }

        private static double Behind(IC3ReplayPlayer shown, ulong tick) =>
            tick >= shown.EndTick ? 0 : (shown.EndTick - tick) / (double)shown.TicksPerSecond;

        // Whether the knob pins to the end; see atLiveEdge.
        private bool AtLiveEdge(IC3ReplayPlayer shown)
        {
            if (!shown.IsLiveSpectator || shown.Finished || streamLost) return false;
            double behind = Behind(shown, shown.Tick);
            if (heldSince == null)
            {
                if (behind <= LiveEdgeSeconds) atLiveEdge = true;
                else if (behind > LeaveEdgeSeconds) atLiveEdge = false;
            }
            return atLiveEdge;
        }

        public void Update()
        {
            if (scriptSeek is { } scripted && replay != null && !streamLost)
            {
                SeekTo(Math.Min(scripted, replay.EndTick));
            }
            scriptSeek = null;

            if (ownsRecorder) recorder.Update();
            // The menu's check follows the camera, which /freecamera also switches.
            view.ShowFreeCamera(C3FreeCamera.Enabled(Camera.main));
            if (asPlayed)
            {
                if (Window != null && Window.style.display != DisplayStyle.None) C3Layers.SetWindowVisible(Window, false);
                if (Players.style.display != DisplayStyle.None) C3Layers.SetWindowVisible(Players, false);
            }
            if (!presetSpeeds && C3WorldCatalogAccess.TryGet(client.World.EntityManager, out C3WorldCatalogs? catalogs))
            {
                presetSpeeds = true;
                var all = new List<float>(BaseSpeeds);
                foreach (C3SpeedPreset preset in catalogs.Presets.Speeds.Rows)
                    if (preset.Speed > 0 && !all.Exists(speed => Mathf.Approximately(speed, preset.Speed))) all.Add(preset.Speed);
                all.Sort();
                Speeds = all.ToArray();
                Window?.SetSpeeds(Speeds);
            }
            if (Window?.PreviewFraction is { } fraction) Preview(fraction);
            minimapPreview?.Update();
            if (heldSince != null)
            {
                string seeking = text.Key("ui.replay.seeking", "Seeking…");
                seekLabel.text = replay?.SeekCheckpointProgress is { } progress
                    ? $"{seeking} {progress:P0}" : seeking;
            }
            C3PlayerScores? state = client.World
                .GetExistingSystemManaged<C3ClientReplicationReceiveSystem>()?.PlayerScores;
            // A seek drops the scores until the target's arrive: those shown hold.
            if (state != shownScores && !(state == null && replay is { Rebuilding: true }))
            {
                shownScores = state;
                for (int index = 0; index < slots.Count; index++)
                    Players.SetScore(index, state != null && state.Values.TryGetValue(slots[index].Value, out int value)
                        ? value : null);
            }
            if (pendingChoice is { } requested && switchTime() >= nextSwitch)
            {
                pendingChoice = null;
                Watch(requested);
            }
            if (heldSince is { } since &&
                (replay is { Rebuilding: false } &&
                 client.World.GetExistingSystemManaged<C3ReplicaEntitiesGraphicsSystem>() is not { AllBound: false } ||
                 replay is not { Rebuilding: true } && Time.realtimeSinceStartup - since > HoldSeconds))
            {
                Release();
            }

            Follow();
            if (replay is { IsLiveSpectator: true, StreamFailure: { } lost } && !streamLost)
            {
                streamLost = true;
                view.ShowProgress(text.Key("ui.spectator.stream_lost", "The connection to the match is gone: %reason%")
                    .Replace("%reason%", lost));
                Window!.Timeline.SetEnabled(false);
                Window.Back.SetEnabled(false);
                Window.Forward.SetEnabled(false);
            }
            if (replay != null)
            {
                double perTick = 1d / replay.TicksPerSecond;
                Window!.Show(TimeSpan.FromSeconds(replay.Tick * perTick), TimeSpan.FromSeconds(replay.EndTick * perTick),
                    heldSince != null ? !resumeAfterSeek : replay.IsPaused, replay.Speed, replay.Finished, AtLiveEdge(replay));
            }
            int chosen = slots.IndexOf(replay?.Watched ?? client.Players.Watched) + 1;
            if (chosen == shownEyes) return;
            shownEyes = chosen;
            Players.Choose(chosen);
        }

        public void Dispose()
        {
            if (ownsRecorder) recorder.Dispose();
            // A video that ended with these controls gives the view back.
            if (asPlayed) view.ShowAsPlayed(false);
            Window?.HidePreview();
            minimapPreview?.Dispose();
            view.BadgeClicked -= ToggleReplayWindow;
            view.PlayersClicked -= TogglePlayers;
            view.RecordClicked -= OnRecordClicked;
            view.CamerasClicked -= OnCamerasClicked;
            view.FreeCameraToggled -= ToggleFreeCamera;
            view.ShowRecordEntry(false);
            process.Settings.Changed -= ShowBadge;
            Players.FollowChosen -= ChooseFollow;
            if (replay != null)
            {
                replay.SeekFailed -= ShowSeekFailure;
                replay.Failed -= ShowPlaybackFailure;
                replay.SeekStarted -= Freeze;
                replay.SeekStarted -= SnapFollow;
            }
            if (followedBoxShown) followedBox!.Hide();
            followedBox = null;
            if (client.State != WorldSessionState.Disposed && client.World.GetExistingSystemManaged<C3SelectionSystem>() is { } selection)
                selection.FollowedSelection = null;
            if (client.State != WorldSessionState.Disposed) client.Followed = null;
            if (Camera.main is { } camera && camera.TryGetComponent(out C3TerrainCameraController controller))
            {
                controller.EdgeScrollingPaused = false;
                controller.ProjectionHeight = null;
            }
            resumeAfterSeek = false;
            Release();
            if (frame != null)
            {
                frame.Release();
                UnityEngine.Object.Destroy(frame);
            }

            view.SetBadge(null);
            if (Window != null) view.HideWindow(Window);
            view.HideWindow(Players);
            view.SetOverlay(null);
            Cursors.Dispose();
        }

        // Again on a language change: the badge holds plain text.
        private void ShowBadge()
        {
            string title;
            if (replay is { IsLiveSpectator: true })
            {
                title = text.Key("ui.spectator.live", "Spectating");
                if (replay.DelaySeconds > 0)
                {
                    string delay = replay.DelaySeconds % 60 == 0
                        ? $"{replay.DelaySeconds / 60} min"
                        : $"{replay.DelaySeconds} s";
                    title += " - " + text.Key("ui.spectator.delayed", "Delayed %delay%").Replace("%delay%", delay);
                }
            }
            else
            {
                title = replay != null ? text.Key("ui.replay.title", "Replay") : text.Key("ui.spectator.title", "Spectator");
            }
            view.SetBadge(title +
                (client.CheatsEnabled ? " - " + text.Key("ui.cheats.title", "Cheats") : "") +
                (followedInMenu ? " - " + text.Key("ui.replay.in_menu", "Player in menu") : ""));
        }

        // The followed player has their menu, statistics or settings open.
        private bool followedInMenu;

        // A video of a replay: the HUD as a player had it and none of the
        // replay's windows (C3RecorderMode).
        internal void ShowAsPlayed(bool shown)
        {
            asPlayed = shown;
            view.ShowAsPlayed(shown);
            if (shown) return;
            if (Window != null) C3Layers.SetWindowVisible(Window, true, focus: false);
            C3Layers.SetWindowVisible(Players, true, focus: false);
        }

        // The country's own view: its fog, and its player's camera followed.
        internal void WatchCountry(PlayerSlotId country)
        {
            int choice = slots.IndexOf(country) + 1;
            if (choice == 0) throw new ArgumentException($"No country plays in slot {country.Value}.", nameof(country));
            Watch(choice);
        }

        // The viewer's own camera, no player's followed.
        internal void FreeCamera()
        {
            if (!freeCamera) ChooseFollow(false);
        }

        // The watched player's camera followed again, if one is watched.
        internal void FollowPlayer() => ChooseFollow(true);

        // A player's camera is followed.
        internal bool FollowsPlayer => !freeCamera && followed != null;

        // The spectator menu's Record: a replay's video recorder (C3RecorderMode).
        internal event Action? RecordRequested;

        private void OnRecordClicked() => RecordRequested?.Invoke();

        // The spectator menu's Cameras: the replay's placed cameras (C3CamerasMode).
        internal event Action? CamerasRequested;

        private void OnCamerasClicked() => CamerasRequested?.Invoke();

        // The spectator menu's Free camera: the viewer's camera flies past the
        // usual limits, as the cheats' free camera does, free of any player's.
        private void ToggleFreeCamera(bool on)
        {
            if (Camera.main is not { } camera || !camera.TryGetComponent(out C3TerrainCameraController controller)) return;
            controller.Unrestricted = on;
            if (on) FreeCamera();
        }

        internal C3PlacedCameras PlacedCameras => recorder.Cameras;
        internal C3RecorderDocument RecorderDocument => recorder;

        // The video's segments, kept while the Record window is closed (C3RecorderSegments).
        internal C3RecordingSegments RecordingSegments => recorder.Segments;
        internal void FlushRecorder() => recorder.Flush();

        // The countries that play, as the players window lists them.
        internal IReadOnlyList<PlayerSlotId> Countries => slots;

        private bool asPlayed;

        internal void Watch(int choice)
        {
            if (choice < 0 || choice > slots.Count) return;
            PlayerSlotId slot = choice == 0 ? default : slots[choice - 1];
            StartFollowing(slot);
            if (slot == (replay?.Watched ?? client.Players.Watched))
            {
                pendingChoice = null;
                return;
            }
            if (switchTime() < nextSwitch)
            {
                pendingChoice = choice;
                return;
            }
            if (replay != null) replay.Watch(slot);
            else if (!client.Players.Watch(slot)) return;
            nextSwitch = switchTime() + SwitchInterval;
            pendingChoice = null;
            // Selection cannot keep exposing an object hidden by the new fog.
            EntityManager entities = client.World.EntityManager;
            using EntityQuery requests = entities.CreateEntityQuery(ComponentType.ReadWrite<C3SelectionRequest>());
            using EntityQuery selected = entities.CreateEntityQuery(ComponentType.ReadOnly<C3Selected>());
            if (!requests.IsEmptyIgnoreFilter)
            {
                var buffer = entities.GetBuffer<C3SelectionRequest>(requests.GetSingletonEntity());
                using NativeArray<Entity> held = selected.ToEntityArray(Allocator.Temp);
                foreach (Entity entity in held)
                    buffer.Add(new C3SelectionRequest { Kind = C3SelectionRequestKind.Deselect, Entity = entity });
            }
            Update();
        }

        // As in the original, numpad picks the N-th country that plays; 0 is
        // the 10th, * the 11th. Past the last country nothing happens.
        // Alt+1..0 also works with Shift. Ctrl+F turns the fog off and on
        // and keeps the watched country.
        // Rebindable as spectator:watch1..16 (C3Hotkeys); 12..16 start unbound.
        public void HandleHotkeys(Keyboard keyboard)
        {
            if (view.IsKeyboardInputBlocked) return;
            if (Window != null && process.Hotkeys.Pressed("spectator:replaywindow"))
            {
                ToggleReplayWindow();
                return;
            }
            if (process.Hotkeys.Pressed("interface:fog"))
            {
                (_, bool hidden) = C3SpectatorViewKeys.ToggleFog(replay?.Watched ?? client.Players.Watched, FogHidden);
                HideFog(hidden);
                return;
            }
            if (process.Hotkeys.Pressed("spectator:everyone"))
            {
                Watch(slots.IndexOf(C3SpectatorViewKeys.Everyone) + 1);
                return;
            }
            // slots holds the playing countries in slot order, mercenaries left out.
            for (int number = 1; number <= C3Hotkeys.SpectatorWatch.Count; number++)
            {
                if (!process.Hotkeys.Pressed(C3Hotkeys.SpectatorWatch[number - 1], anyShift: true)) continue;
                if (C3SpectatorViewKeys.Country(slots, number) is { } country) Watch(slots.IndexOf(country) + 1);
                return;
            }
        }

        private IReadOnlyList<(PlayerSlotId Slot, string Name, string? Bot, string? Tooltip, string Country, int Color)> LivePlayers()
        {
            List<(PlayerSlotId, string, string?, string?, string, int)> result = new();
            C3RosterView roster = client.Players.Roster;
            foreach (WorldParticipant participant in client.Bootstrap!.Blueprint.Participants)
            {
                if (C3MatchRoster.IsNeutral(participant)) continue;
                result.Add((participant.SlotId,
                    text.PlayerName(roster, participant.SlotId, participant.DisplayName, process.Settings.Current),
                    text.BotLabel(roster, participant.SlotId),
                    text.PlayerTooltip(roster, participant.SlotId, participant.DisplayName, process.Settings.Current),
                    participant.CountrySid, participant.Color));
            }
            return result;
        }

        private IReadOnlyList<(PlayerSlotId Slot, string Name, string? Bot, string? Tooltip, string Country, int Color)>
            RecordedPlayers(IC3ReplayPlayer replay)
        {
            List<(PlayerSlotId, string, string?, string?, string, int)> result = new();
            foreach (C3MatchFilePlayer player in replay.Players)
                result.Add((new PlayerSlotId((uint)player.slot), text.FilePlayerName(player, process.Settings.Current),
                    text.FileBotLabel(player),
                    text.FilePlayerTooltip(player, process.Settings.Current), player.country, player.color));
            return result;
        }

        // The recorded or live player controlling the chosen country; choosing
        // it again after moving the camera follows again.
        private void StartFollowing(PlayerSlotId slot)
        {
            followed = slot.IsValid ? slot : null;
            ChooseFollow(true);
        }

        private void ChooseFollow(bool follow)
        {
            freeCamera = !follow;
            SnapFollow();
        }

        // After a seek the followed camera and cursor jump to the new tick's.
        private void SnapFollow()
        {
            followedView = null;
            followedBoxStart = null;
            shownPointer = null;
        }

        // Recorded poses and pointers come a few times a second. What is
        // shown moves linearly to each new sample over the gap since the one
        // before, in playback time: it trails by one gap and never more.
        internal struct Ease
        {
            // An idle player's next sample eases over no longer than this, in
            // match time: a camera reported four times a second at the fastest
            // match speed still eases over its whole gap.
            internal const float MaximumSeconds = .5f;
            private ulong tick;
            private float remaining;

            // The share of the way left to the latest sample to cover now.
            public float Step(ulong sample, float seconds, int ticksPerSecond, bool snap)
            {
                if (sample != tick)
                {
                    remaining = sample > tick ? Mathf.Min((sample - tick) / (float)ticksPerSecond, MaximumSeconds) : 0;
                    tick = sample;
                }
                if (snap || remaining <= seconds)
                {
                    remaining = 0;
                    return 1;
                }
                float share = seconds / remaining;
                remaining -= seconds;
                return share;
            }
        }

        private static (Vector3 Position, Quaternion Rotation, float FieldOfView, bool Orthographic, float Size)
            ViewOf(Camera camera) => (camera.transform.position, camera.transform.rotation, camera.fieldOfView,
            camera.orthographic, camera.orthographicSize);

        // A track appears with its player's first report, so the player is
        // looked up again every frame.
        private C3RecordedPlayerView? FollowedTrack() => followed is { } slot ? Track(slot) : null;

        // The recorded camera of the player controlling the country, while
        // the replay holds one (C3RecorderSegments).
        internal C3PlayerCamera? RecordedCamera(PlayerSlotId slot) => Track(slot)?.Camera;

        // The screen height that player's projection is figured for, as Follow does.
        internal int? RecordedViewportHeight(PlayerSlotId slot) => Track(slot)?.Viewport?.y;

        // That camera once the replay, standing at since, reaches at: read
        // ahead from the recording. Null where nothing recorded lies ahead.
        internal Task<C3ReplayPlayback.ViewOf?>? ReadRecordedCamera(PlayerSlotId slot, ulong since, ulong at, CancellationToken cancel)
        {
            if (replay == null) return null;
            var controllers = new List<C3ReplayPlayback.ViewOf>();
            IReadOnlyList<C3RosterPlayer> players = client.Players.Roster.Players;
            for (int player = 0; player < players.Count; player++)
                if (players[player].Controls.Contains(slot))
                    controllers.Add(new C3ReplayPlayback.ViewOf(player, Views.TryGetValue(player, out C3RecordedPlayerView track),
                        track?.Camera, track?.Viewport?.y));
            return controllers.Count == 0 ? null : replay.ReadPlayerCamera(controllers, since, at, cancel);
        }

        // The country's player as the players window names them, with the
        // country's name where another country has the same player's name;
        // and the country's flag colour.
        internal (string Name, Color Flag) CountryLabel(PlayerSlotId slot)
        {
            if (replay == null) return (slot.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), Color.white);
            var players = RecordedPlayers(replay);
            foreach (var player in players)
            {
                if (player.Slot != slot) continue;
                int same = 0;
                foreach (var other in players)
                    if (other.Name == player.Name) same++;
                string name = same > 1 ? $"{player.Name} ({text.Country(player.Country)})" : player.Name;
                return (name, C3PlayerColors.FlagIn(Palette, player.Color));
            }
            return (slot.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), Color.white);
        }

        // The match's own player colours, a recording's when replaying.
        private Color[] Palette => C3InterfaceData.Of(process, client.World.EntityManager).PlayerColors;

        private IReadOnlyDictionary<int, C3RecordedPlayerView> Views => replay != null ? replay.PlayerViews : client.LivePlayerViews;

        // The first player controlling the country who has a track
        // (C3ReplayPlayback.ViewCamera picks the same one ahead).
        private C3RecordedPlayerView? Track(PlayerSlotId slot)
        {
            IReadOnlyList<C3RosterPlayer> players = client.Players.Roster.Players;
            for (int player = 0; player < players.Count; player++)
                if (players[player].Controls.Contains(slot) &&
                    Views.TryGetValue(player, out C3RecordedPlayerView track)) return track;
            return null;
        }

        private void Follow()
        {
            Camera? camera = Camera.main;
            C3RecordedPlayerView? track = camera != null && !freeCamera ? FollowedTrack() : null;
            // The viewer moved the camera, or a client script holds it. A
            // target of another size changes the field of view (the original's
            // projection derives it from the target's height), which is no
            // move of theirs.
            if (track != null && (camera!.TryGetComponent(out C3TerrainCameraController held) && held.Scripted ||
                followedView is { } last && ViewOf(camera) is var now &&
                ((now.Position - last.Position).sqrMagnitude > 1e-4f || Quaternion.Angle(now.Rotation, last.Rotation) > .01f ||
                 now.Orthographic != last.Orthographic)))
            {
                track = null;
                freeCamera = true;
            }
            C3SelectionSystem? selection = client.World.GetExistingSystemManaged<C3SelectionSystem>();
            // The viewer selected for themselves, which ends following.
            if (track != null && selectionFollowed && selection is { FollowedSelection: null })
            {
                track = null;
                freeCamera = true;
            }
            Window?.ShowFollow(!freeCamera && followed != null, followed != null);
            Players.ShowFollow(!freeCamera && followed != null, followed != null);
            // While a seek rebuilds, and in the frame a new track (another
            // player, a finished seek) arrives, what it restores is not played
            // as their doing: voices, clicks, arrows and notices start after.
            bool rebuilding = replay?.Rebuilding == true;
            // The followed player's minimap view, a player who never zoomed
            // the whole map's; a seek keeps the last until it is rebuilt.
            if (track == null) view.FollowMinimap(null);
            else if (!rebuilding) view.FollowMinimap((track.MinimapView ?? C3PlayerMinimapView.Whole).Rect);
            bool restored = rebuilding || !ReferenceEquals(track, liveTrack);
            liveTrack = rebuilding ? null : track;
            C3RecordedPlayerView? live = restored ? null : track;
            if (selection != null) selection.FollowedSelection = live?.Selection;
            // Restored inputs are not voiced, only those that come after.
            if (live != null)
            {
                for (int index = Math.Max(0, live.Inputs.Count - (live.InputsAdded - followedInputsSeen));
                     index < live.Inputs.Count; index++)
                    if (live.Inputs[index].Input.Input.Kind == C3PlayerInputKind.Selected) selection?.ConfirmFollowed();
            }
            followedInputsSeen = track?.InputsAdded ?? 0;
            selectionFollowed = live != null;
            client.Followed = live;
            client.FollowedSlot = live != null && followed is { } followedSlot ? followedSlot : default;
            if (track?.InMenu == true != followedInMenu)
            {
                followedInMenu = !followedInMenu;
                ShowBadge();
            }
            if (camera != null && camera.TryGetComponent(out C3TerrainCameraController controller))
            {
                controller.EdgeScrollingPaused = track?.Camera != null;
                // Their view of the world, figured for their screen's height.
                controller.ProjectionHeight = track?.Camera != null && track.Viewport is { y: > 0 } height
                    ? height.y : null;
            }
            // Playback or live match time: still while paused. Frame time, not
            // unscaled: a capture at a fixed frame rate steps it by the frame.
            float seconds = replay != null
                ? (replay.IsPaused ? 0 : Time.deltaTime * replay.Speed)
                : (client.Control.IsPaused ? 0 : Time.deltaTime * client.Control.Speed);
            int ticksPerSecond = replay != null
                ? replay.TicksPerSecond
                : (int)(client.Bootstrap?.Blueprint.Timing.SimulationTicksPerSecond ?? 20);
            if (track?.Camera is { } recorded)
            {
                // A seek's restored pose is no step of the player's to ease
                // to, and paused playback would never get there.
                float blend = cameraEase.Step(track.CameraTick, seconds, ticksPerSecond, followedView == null || restored);
                recorded.Position = Vector3.Lerp(camera!.transform.position, recorded.Position, blend);
                // Level, as the player's camera is: a turn eased with a tilt
                // picks up a roll the camera controller levels out later in
                // one step, which would read as the viewer's own move.
                Quaternion eased = Quaternion.Slerp(camera.transform.rotation, recorded.Rotation, blend);
                recorded.Rotation = Quaternion.LookRotation(eased * Vector3.forward, Vector3.up);
                C3PresentationAttachment.ApplyPlayerCamera(camera, recorded);
                followedView = ViewOf(camera);
            }

            followedCursor.style.display = DisplayStyle.None;
            if (followedBoxShown) followedBox!.Hide();
            followedBoxShown = false;
            // The chosen player's cursor draws with the free camera too.
            C3RecordedPlayerView? watched = track ?? (camera != null ? FollowedTrack() : null);
            if (watched?.Pointer is not { } pointer || watched.Viewport is not { } viewport || viewport.x == 0 ||
                viewport.y == 0 || followedCursor.panel == null ||
                (Cursors.Drawn((C3GameCursorKind)Math.Max(0, watched.CursorKind - 1)) ??
                 Cursors.Drawn(C3GameCursorKind.Default)) is not { } cursor)
            {
                shownPointer = null;
                return;
            }
            Vector2 Screen(Vector2 recordedPixel) => new(recordedPixel.x * camera!.pixelWidth / viewport.x,
                recordedPixel.y * camera.pixelHeight / viewport.y);
            Vector2 screen = Screen(new Vector2(pointer.x, pointer.y));
            // Over the world, the ground or object point it was on, seen by
            // this camera; hidden off screen.
            if (watched.UiHover == null && watched.Cursor is { } world)
            {
                Vector3 seen = camera!.WorldToScreenPoint(world);
                if (seen.z <= 0 || seen.x < 0 || seen.y < 0 || seen.x > camera.pixelWidth || seen.y > camera.pixelHeight)
                {
                    shownPointer = null;
                    return;
                }
                screen = seen;
            }
            Vector2 at = PanelPoint(screen);
            // Over a command, the minimap or another HUD or dialog element the
            // viewer also has, point where the player pointed within it,
            // whatever the two layouts.
            C3UiPointerTarget? target = watched.UiHover switch
            {
                C3PlayerUiHover.Command command => new C3UiPointerTarget.Command(command.CommandId, command.Position),
                C3PlayerUiHover.Minimap minimap => new C3UiPointerTarget.Minimap(minimap.Position),
                _ => null
            };
            if (target != null && view.PanelPoint(target) is { } point) at = point;
            else if (watched.UiHover is C3PlayerUiHover.Element hover)
            {
                if (hoveredElement?.name != hover.Name || hoveredElement.panel == null)
                    hoveredElement = followedCursor.panel.visualTree.Q(hover.Name);
                if (hoveredElement is { panel: not null, worldBound: { width: > 0 } } element)
                    at = element.worldBound.min + Vector2.Scale(element.worldBound.size, hover.Position);
            }
            float share = pointerEase.Step(watched.CursorTick ?? 0, seconds, ticksPerSecond, shownPointer == null);
            if (shownPointer is { } shown)
                (at, screen) = (Vector2.Lerp(shown.Panel, at, share), Vector2.Lerp(shown.Screen, screen, share));
            shownPointer = (at, screen);
            // As the player's cursor: its shape, its hotspot on the point, and
            // the hardware cursor's size on their screen, whatever the scale
            // of the HUD it draws in: on a screen twice as tall, twice the
            // pixels. Placed and scaled by its transform: the layout rounds in
            // the HUD's units, a screen pixel apart at 150%.
            float panelPerPixel = (PanelPoint(Vector2.right) - PanelPoint(Vector2.zero)).x;
            float pixelsPerPlayed = camera!.pixelHeight / (float)viewport.y;
            Vector2 corner = new Vector2(Mathf.Round(at.x / panelPerPixel - cursor.Hotspot.x * pixelsPerPlayed),
                Mathf.Round(at.y / panelPerPixel - cursor.Hotspot.y * pixelsPerPlayed)) * panelPerPixel;
            Vector2 topLeft = root.WorldToLocal(corner);
            float unitsPerPixel = (root.WorldToLocal(corner + Vector2.right * panelPerPixel).x - topLeft.x) * pixelsPerPlayed;
            followedCursor.style.backgroundImage = cursor.Texture;
            followedCursor.style.width = cursor.Texture.width;
            followedCursor.style.height = cursor.Texture.height;
            followedCursor.style.transformOrigin = new TransformOrigin(0, 0);
            followedCursor.style.translate = new Translate(topLeft.x, topLeft.y);
            followedCursor.style.scale = new Scale(new Vector2(unitsPerPixel, unitsPerPixel));
            followedCursor.style.display = DisplayStyle.Flex;
            // The latest drag start without its end is a box in progress, on
            // the player's own view.
            // Its start is the ground it was pressed on, as the player's own box
            // keeps to: their screen's pixel is not this one's, at another
            // size, aspect or camera.
            for (int index = track?.Inputs.Count - 1 ?? -1; index >= 0; index--)
            {
                (ulong tick, C3RecordedPlayerInput edge) = track!.Inputs[index];
                C3PlayerInput input = edge.Input;
                if (input.Kind == C3PlayerInputKind.DragEnd) break;
                if (input.Kind != C3PlayerInputKind.DragStart) continue;
                Vector2 pressed = new(input.X, input.Y);
                if (followedBoxStart is not { } known || !ReferenceEquals(known.Track, track) || known.Tick != tick)
                    followedBoxStart = (track, tick, track.Camera is { } played &&
                        client.World.GetExistingSystemManaged<C3SelectionSystem>()?.Ground is { } ground &&
                        ground.TryIntersect(PlayerRay(played, viewport, pressed), beyondMap: true, out Vector3 pressedGround)
                            ? pressedGround : null);
                Vector2 start = Screen(pressed);
                if (followedBoxStart?.Ground is { } anchor && camera!.WorldToScreenPoint(anchor) is { z: > 0 } anchored)
                    start = anchored;
                followedBox ??= new C3SelectionRectangleOverlay(process.UiScale, view, camera!, FollowedOpacity);
                followedBox.Show(start, screen);
                followedBoxShown = true;
                break;
            }
        }

        // The ray through a pixel of the player's screen, from their camera.
        internal static Ray PlayerRay(C3PlayerCamera camera, Unity.Mathematics.int2 viewport, Vector2 pixel)
        {
            float x = 2 * pixel.x / viewport.x - 1, y = 2 * pixel.y / viewport.y - 1;
            float aspect = viewport.x / (float)viewport.y;
            Quaternion rotation = camera.Rotation;
            if (camera.Orthographic)
                return new Ray((Vector3)camera.Position +
                    rotation * new Vector3(x * camera.OrthographicSize * aspect, y * camera.OrthographicSize, 0),
                    rotation * Vector3.forward);
            float tangent = Mathf.Tan(camera.FieldOfView * .5f * Mathf.Deg2Rad);
            return new Ray(camera.Position, rotation * new Vector3(x * tangent * aspect, y * tangent, 1));
        }

        private Vector2 PanelPoint(Vector2 screen) =>
            C3UiPointer.PanelPoint(followedCursor.panel, screen, Camera.main);

        // The spectator menu's Replay and Players: each shows or hides its window.
        private void ToggleReplayWindow()
        {
            if (Window == null) return;
            C3Layers.SetWindowVisible(Window, Window.style.display == DisplayStyle.None);
        }

        private void TogglePlayers()
        {
            Players.Collapsed = false;
            C3Layers.SetWindowVisible(Players, Players.style.display == DisplayStyle.None);
        }

        // Holds the world as last drawn, rendered once more into a texture,
        // under the seeking mark; a seek during a seek keeps the first frame.
        // Without a camera only the mark shows.
        private void Freeze()
        {
            if (heldSince != null) return;
            heldSince = Time.realtimeSinceStartup;
            resumeAfterSeek = !replay!.IsPaused;
            replay.SetPaused(true);
            Camera? camera = Camera.main;
            if (camera != null)
            {
                RenderTexture? target = camera.targetTexture;
                int width = target != null ? target.width : Screen.width;
                int height = target != null ? target.height : Screen.height;
                if (frame == null || frame.width != width || frame.height != height)
                {
                    if (frame != null)
                    {
                        frame.Release();
                        UnityEngine.Object.Destroy(frame);
                    }

                    frame = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32)
                    {
                        name = "C3 Replay Seek Frame"
                    };
                }

                camera.targetTexture = frame;
                camera.Render();
                camera.targetTexture = target;
                seekFrame.style.backgroundImage = Background.FromRenderTexture(frame);
            }
            else
            {
                seekFrame.style.backgroundImage = StyleKeyword.None;
            }

            view.SetBackdrop(seekFrame);
        }

        private void Release()
        {
            if (heldSince == null) return;
            heldSince = null;
            view.SetBackdrop(null);
            if (resumeAfterSeek) replay!.SetPaused(false);
        }

        private void ShowSeekFailure(string message) => view.Notify(message, C3NotificationKind.Error);
        private void Preview(float fraction) => minimapPreview?.Request((ulong)(fraction * replay!.EndTick), replay.Watched.Value);
        private void ShowPreviewScores(IReadOnlyDictionary<uint, int>? scores)
        {
            var rows = new List<C3MinimapPlayer>();
            foreach (C3MatchFilePlayer player in replay!.Players)
                rows.Add(new C3MinimapPlayer(text.FilePlayerName(player, process.Settings.Current), player.color + 1,
                    score: scores != null && scores.TryGetValue((uint)player.slot, out int score) ? score : null,
                    team: player.team, slot: (uint)player.slot, bot: text.FileBotLabel(player)));
            Window!.SetPreviewPlayers(rows);
        }

        private void ShowTerrain(float _) => Window!.SetPreviewTerrain(minimapPreview!.Terrain);

        private void ShowPlaybackFailure(string message)
        {
            Release();
            view.Notify(message, C3NotificationKind.Error);
        }

    }
}
