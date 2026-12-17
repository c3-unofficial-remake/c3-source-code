// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Bot;
using C3Lobby;
using C3Runtime;
using C3UI.Localization;
using C3UI.Screens.CustomGame;
using C3UI.Screens.Lobby;
using C3UI.Screens.Settings;
using C3World;
using UnityEngine;
using C3Net;

namespace C3Presentation
{
    // The host's side of a room, bound to the room screen: the room state and
    // its lobby on the room, which lists it.
    internal sealed class C3HostRoom : IDisposable
    {
        private readonly C3Process process;
        private readonly C3UiText text;
        private readonly string gameRoot;
        private readonly C3LobbyState state;
        private IC3Room? room;
        // The room the started match took.
        private IC3Room? taken;
        // The host's latest pick, so an older one read later is dropped.
        private int savePick;

        // room: the entered room, which this room owns from now on; null
        // hosts one on the LAN.
        public C3HostRoom(C3Process process, C3UiText text, string gameRoot, string playerName, string gameName, string password,
            IC3Room? room)
        {
            this.process = process;
            this.text = text;
            this.gameRoot = gameRoot;
            this.room = room ??= new C3LanRoom();
            // The room resolves the saved settings so its first snapshot can report a failed generator.
            (C3LobbyMap map, C3MatchRules rules) = C3LastGameSettings.Saved(process, C3LobbyMap.Fresh(new System.Random()), 1,
                fitMap: false);
            state = new C3LobbyState(process.OfferedBots, process.Install, gameName, playerName, map, rules,
                password,
                (parameters, rules) => C3MapGeneration.StartPoints(process.Install, rules, parameters));
            state.ReadTerrainTypes(gameRoot);
            state.SetOwnColour(C3LobbyState.HostPlayer, process.Settings.Current.PlayerColor);
            state.SetAddonSharing(process.Settings.Current.AddonSharing);
            room.KeepFailed += OnKeepFailed;
            Lobby = room.HostLobby(state);
            state.Changed += Publish;
            Publish();

            Lobby.GenerateMap = (parameters, rules) => C3MapGeneration.Generate(process.Install, rules, parameters);
            Screen = new C3LobbyRoomScreen(process, text, gameRoot, isHost: true, map, rules, closesRoom: !room.HandsHost,
                handsHost: Lobby.CanHandOver, roomMap: Lobby.PreviewAsync);
            Bind();
            Debug.Log($"C3 room '{state.GameName}' ({room.Key ?? $"lobby port {Lobby.Port}"}).");
        }

        // A joiner the coordinator promoted when the host left or handed the
        // room over: lobby is the room it continues, room the one it joined.
        public C3HostRoom(C3Process process, C3UiText text, string gameRoot, C3LobbyHost lobby, IC3Room room)
        {
            this.process = process;
            this.text = text;
            this.gameRoot = gameRoot;
            this.room = room;
            Lobby = lobby;
            state = lobby.State;
            // A promoted host shares as its own setting says.
            state.SetAddonSharing(process.Settings.Current.AddonSharing);
            if (state.HasPassword) room.KeepPassword(state.Password);
            room.KeepFailed += OnKeepFailed;
            state.Changed += Publish;
            Publish();
            Screen = new C3LobbyRoomScreen(process, text, gameRoot, isHost: true, state.Map, state.Rules, closesRoom: false,
                handsHost: true, roomMap: Lobby.PreviewAsync);
            Bind();
            Debug.Log($"C3 room '{state.GameName}' ({room.Key}): this player hosts it now.");
        }

        private void Bind()
        {
            if (room is IC3RoomBlocks blocks) blocks.BindBlocks(Screen, Lobby);
            Screen.StartRequested += OnStart;
            Screen.SpectateRequested += spectate => Report(state.SetSpectator(C3LobbyState.HostPlayer, spectate));
            Screen.NationRequested += (seat, nation) => Report(state.SetSeatNation(seat, nation));
            Screen.ColourRequested += (seat, colour) => Report(state.SetColour(seat, colour));
            Screen.TeamRequested += (seat, team) => Report(state.SetSeatTeam(seat, team));
            Screen.SeatRequested += (seat, kind, bot) => Report(state.SetSeat(seat, kind, bot));
            Screen.KickRequested += Lobby.Kick;
            Screen.HostRequested += player =>
            {
                if (!Lobby.CanHandOver) return;
                // The save goes first; the hand-over follows once it arrived.
                if (Lobby.Save != null)
                    Screen.ShowStatus(text.Key("ui.lobby.sending_save", "Sending the saved game to %name%...")
                        .Replace("%name%", NameOf(player)));
                Lobby.HandOver(player);
            };
            Lobby.HandedOver += OnHandedOver;
            room!.HandOverRefused += Screen.ShowHandOverRefused;
            Screen.SettingsChanged += () => Report(state.SetSettings(state.GameName, Screen.Map, Screen.Rules));
            process.Settings.Changed += FollowAddons;
            Screen.AddonAnswered += (asked, send) => Lobby.AnswerAddon(asked.Sender, asked.Option, asked.Choice, send);
            Screen.AssignmentsChanged += assignments => Report(state.SetAssignments(C3LobbyState.HostPlayer, assignments));
            Screen.SaveRequested += (path, tick, asNewMatch) => _ = PickSaveAsync(path, tick, asNewMatch);
            Screen.TakeSeatRequested += seat => Report(state.TakeSeat(C3LobbyState.HostPlayer, seat));
            Screen.AssignRequested += (seat, player) => Report(state.AssignCountry(seat, player));
            Screen.ChatSubmitted += Lobby.SendChat;
            Screen.LeaveRequested += () => Closed?.Invoke(null);
            Lobby.ChatReceived += chat => Screen.AddChat(chat, chat.Sender != C3LobbyState.HostPlayer);
            Lobby.ProposalReceived += Screen.AddProposal;
            Screen.NudgeRequested += Lobby.Nudge;
            Screen.OptionPointed += Lobby.Point;
            Screen.Drawn += (stroke, sequence, offset, points) => Lobby.Draw(stroke, sequence, offset, C3RoomDrawPoints.Map(points));
            Screen.Pinged += point => Lobby.Ping(new Unity.Mathematics.float2(point.x, point.y));
            Lobby.DrawReceived += chunk => C3RoomDrawPoints.Show(Screen, chunk);
            Lobby.NudgeReceived += Screen.AddNudge;
            Lobby.ChatRateLimited += Screen.ChatRateLimited;
            state.Changed += Refresh;
            Refresh();
            Screen.SetChat(Lobby.ChatHistory);
        }

        public C3LobbyHost Lobby { get; }
        public C3LobbyRoomScreen Screen { get; }
        // The coordinator room it is; null for none.
        public string? RoomKey => room?.Key;
        public C3LobbySummary Summary => state.Summary;

        // The host's copy of the save the room continues; null without one.
        public string? SavePath => Lobby.Save?.Path;
        // The match goes on in a cut copy of the save, made when it starts.
        public bool SaveAsNewMatch { get; private set; }
        public IC3MatchServerPeers? Peers => room?.Peers;

        // The player shows in the room's lobby.
        public void InLobby() => room?.InLobby();

        // The started match takes the room over: online it carries the
        // players' ICE signals to the match server, and its listing says
        // started. A start tried again after its launch failed gets the room
        // the first one took.
        public IC3Room? TakeRoom()
        {
            if (room == null) return taken;
            taken = room;
            state.Changed -= Publish;
            taken.Publish(state.Summary, started: true);
            room = null;
            return taken;
        }

        // The room finalized; the menu runs the start sequence.
        public event Action<C3LobbyStart>? StartRequested;
        // With the reason when the room ended for this host, null when it left.
        public event Action<string?>? Closed;

        // Kicked, replaced, or gone past its grace: the coordinator room ended for this host.
        private void OnKeepFailed(string why)
        {
            if (room != null) Closed?.Invoke(why);
        }

        // The host handed the room to another player: it goes on in this
        // join room, which takes the coordinator room and which the owner
        // takes. This room is done.
        public event Action<C3JoinRoom>? HandedOver;

        public void Update()
        {
            room?.Update();
            Lobby.Update();
        }

        // The room's common addons are its host's enabled ones:
        // turned on or off in the settings while the room is open, they
        // change in the room, and every joiner is asked to be ready again.
        // The room shares addons as its host's setting says.
        private void FollowSharing() => state.SetAddonSharing(process.Settings.Current.AddonSharing);

        private void FollowAddons()
        {
            FollowSharing();
            C3AddonRegistry registry = process.Install.Addons;
            Report(state.UseLocalAddons(C3MatchRules.Fitting(
                C3MatchRules.EnabledAddons(registry, process.Settings.Current), registry)));
        }

        public void Dispose()
        {
            process.Settings.Changed -= FollowAddons;
            // A save still being read is dropped.
            savePick++;
            state.Changed -= Refresh;
            state.Changed -= Publish;
            if (room != null) room.HandOverRefused -= Screen.ShowHandOverRefused;
            // Until the match takes it, a room that outlives its host goes on without it.
            if (room is { HandsHost: true }) Lobby.Leave();
            else Lobby.Dispose();
            room?.Dispose();
            Screen.Dispose();
        }

        private void OnHandedOver(C3LobbyClient client)
        {
            state.Changed -= Publish;
            room!.HandOverRefused -= Screen.ShowHandOverRefused;
            IC3Room taken = room;
            room = null;
            HandedOver?.Invoke(new C3JoinRoom(process, text, gameRoot, client, taken));
        }

        // Lists the room, or updates it.
        private void Publish() => room!.Publish(state.Summary, started: false);

        // Reads the picked save off the main thread, then the room continues
        // it: the countries become its seats and joiners preview its terrain.
        internal async Task PickSaveAsync(string? path, ulong? tick = null, bool asNewMatch = false)
        {
            int pick = ++savePick;
            try
            {
                if (path == null)
                {
                    if (state.SetSave(null, () => Lobby.ServeSave(null)) is { } refusal)
                    {
                        Screen.ResetSavePick();
                        Report(refusal);
                        return;
                    }
                    SaveAsNewMatch = false;
                    return;
                }

                var prepared = await PrepareSaveAsync(process.Install, path, tick);
                if (pick != savePick) return;
                // A refused save leaves the room as it was, still served.
                if (ContinueSave(Lobby, prepared) is { } rejected)
                {
                    Screen.ResetSavePick();
                    Report(rejected);
                    return;
                }

                SaveAsNewMatch = asNewMatch;
            }
            catch (Exception exception) when (exception is System.IO.IOException or System.IO.InvalidDataException
                                                   or UnauthorizedAccessException)
            {
                if (pick != savePick) return;
                Screen.ResetSavePick();
                Screen.ShowStatus(exception.Message);
                state.SetSave(null, () => Lobby.ServeSave(null));
            }
        }

        // A save a room continues, read off the main thread: what the room
        // shows of it, the file itself, which the match goes on from, its
        // minimap terrain and its latest minimap sample.
        internal static Task<(C3SavedGame Room, C3SaveFile File, C3SaveTerrain? Terrain,
            (C3MatchMinimap.Marker[] Markers, C3MatchMinimap.Fog Fog, float Size)? Sample)> PrepareSaveAsync(
            C3GameInstallation install, string path, ulong? tick) => Task.Run(() =>
        {
            var steps = new C3StepTimes();
            (C3SavedGame room, C3SaveFile file, C3SaveTerrain? terrain) = C3SavedGame.Prepare(path, install, tick, steps);
            var sample = C3LobbyClient.Sample(path);
            steps.Mark("minimap sample");
            Debug.Log(FormattableString.Invariant(
                $"C3 room: prepared {file.Size / 1e6:0.00} MB save in {steps}."));
            return (room, file, terrain, sample);
        });

        // A refused save leaves the room and the file it serves as they were.
        internal static bool Continues(C3LobbyHost lobby, (C3SavedGame Room, C3SaveFile File, C3SaveTerrain? Terrain,
            (C3MatchMinimap.Marker[] Markers, C3MatchMinimap.Fog Fog, float Size)? Sample) prepared) =>
            ContinueSave(lobby, prepared) == null;

        internal static C3LobbyRequestRejectReason? ContinueSave(C3LobbyHost lobby,
            (C3SavedGame Room, C3SaveFile File, C3SaveTerrain? Terrain,
                (C3MatchMinimap.Marker[] Markers, C3MatchMinimap.Fog Fog, float Size)? Sample) prepared)
        {
            // The file's preview JPEG (C3MatchContainer.PreviewEntry) fits a
            // lobby packet; one that would not is left out.
            C3SaveTerrain? terrain = prepared.Terrain?.Image.Length <= C3LobbyProtocol.MaximumPayloadBytes / 2
                ? prepared.Terrain
                : null;
            C3LobbyRequestRejectReason? rejection = lobby.State.SetSave(prepared.Room,
                () => lobby.ServeSave(prepared.File, terrain, prepared.Sample));
            if (rejection == null) lobby.State.SetSavePending(false);
            return rejection;
        }

        private void OnStart()
        {
            if (state.StartBlock == C3LobbyStartBlock.None) StartRequested?.Invoke(state.Finalize(new System.Random()));
            else if (state.StartBlock == C3LobbyStartBlock.NotReady) Lobby.TellNotReady();
        }

        // The room state changed.
        public event Action? RoomChanged;

        // The room's game speed as Settings shows and edits it.
        public C3MatchSpeedSetting SpeedSetting()
        {
            return new C3MatchSpeedSetting(() => state.Presets.Speeds.Rows,
                () => state.Presets.Speeds.IndexOf(state.Rules.GameSpeed),
                () => state.Snapshot().Options.Find("game-speed")?.Editable == true,
                preset =>
                {
                    var speeds = state.Presets.Speeds.Rows;
                    if (preset >= 0 && preset < speeds.Count)
                        Report(state.SetSettings(state.GameName, state.Map, state.Rules.WithGameSpeed(speeds[preset].Id)));
                });
        }

        private void Refresh()
        {
            C3LobbySnapshot snapshot = state.Snapshot();
            Screen.Show(snapshot, C3LobbyState.HostPlayer, snapshot.StartBlock,
                SavePreview(state.Save, Lobby.Terrain, Lobby.Preview(C3LobbyState.HostPlayer)), state.PresetFailure);
            RoomChanged?.Invoke();
        }

        internal static C3SaveView? SavePreview(C3SavedGame? save, C3SaveTerrain? terrain, C3SavePreview? seen) =>
            save != null && terrain is { } shown ? new C3SaveView(shown, save.Countries, seen) : null;

        private void Report(C3LobbyRequestRejectReason? reason)
        {
            if (reason is not { } rejected) return;
            Screen.Refused();
            Refresh();
            Screen.ShowStatus(C3RoomText.Rejection(text, rejected));
        }

        private string NameOf(int player) =>
            text.StreamerNames.Display(state.Snapshot().Player(player)?.Name, process.Settings.Current) ?? "?";
    }

    // A joiner's side of a room: the lobby connection over the room bound to
    // the room screen, which appears once the host sends the room.
    internal sealed class C3JoinRoom : IDisposable
    {
        private readonly C3Process process;
        private readonly C3UiText text;
        private readonly string gameRoot;
        private readonly C3LobbyClient client;
        private IC3Room? room;
        private C3LobbyRoomScreen? screen;
        private C3LoadProgressReport progress;
        private bool started;
        // A newcomer takes the Settings colour; a host that handed the room
        // over keeps the one its seat has.
        private readonly bool takesColour;
        // The local seat played in the last room shown.
        private bool playing;
        // The controller's latest save pick, so an older one read later is
        // dropped, and whether the screen says it is being sent.
        private int savePick;
        private string? sendingStatus;
        // The room's addons the prompt last asked for, and its wait.
        private string addonsAsked = string.Empty;
        private CancellationTokenSource? addonsPrompt;
        // The addons the controller's last apply turned, until the room
        // shows them turned or its server refuses them (TurnAddonsAsync).
        private (IReadOnlyList<(string Id, bool On)> Turned, TaskCompletionSource<bool> Done)? addonsTurning;

        // A room straight at its host's lobby address.
        public C3JoinRoom(C3Process process, C3UiText text, string gameRoot, string address, ushort port, string playerName,
            string password)
            : this(process, text, gameRoot, new C3LanRoom(address, port), playerName, password)
        {
        }

        // room: the entered room, which this room owns from now on.
        public C3JoinRoom(C3Process process, C3UiText text, string gameRoot, IC3Room room, string playerName, string password)
            : this(process, text, gameRoot, room.JoinLobby(playerName, password, process.Install, process.OfferedBots), room,
                true)
        {
            Password = password;
        }

        // A host that handed its room over: client is its lobby connection to
        // the new host.
        public C3JoinRoom(C3Process process, C3UiText text, string gameRoot, C3LobbyClient client, IC3Room room)
            : this(process, text, gameRoot, client, room, false)
        {
        }

        private C3JoinRoom(C3Process process, C3UiText text, string gameRoot, C3LobbyClient client, IC3Room room,
            bool takesColour)
        {
            this.process = process;
            this.text = text;
            this.gameRoot = gameRoot;
            this.takesColour = takesColour;
            this.client = client;
            this.room = room;
            client.RoomChanged += OnRoom;
            client.HostStateChanged += current =>
            {
                if (screen == null || this.room is not IC3RoomBlocks blocks) return;
                if (current) blocks.BindBlocks(screen);
                else screen.ClearPlayerBlocks();
            };
            client.ChatReceived += chat => screen?.AddChat(chat, chat.Sender != client.Player);
            client.ChatHistoryReceived += ShowChat;
            client.MotdReceived += () => screen?.AddMotd(client.Motd);
            client.ProposalReceived += proposal => screen?.AddProposal(proposal);
            client.NudgeReceived += nudge => screen?.AddNudge(nudge);
            client.RequestRejected += reason =>
            {
                // The addon prompt says it for the addon it asked for.
                if (reason == C3LobbyRequestRejectReason.AddonUnavailable) return;
                if (reason == C3LobbyRequestRejectReason.RateLimited)
                {
                    screen?.ChatRateLimited();
                    return;
                }
                screen?.Refused();
                if (screen != null && client.Room != null) Show(client.Room);
                RoomShown?.Invoke();
                // Which addon keeps the player from being ready is said by
                // name, a Workshop mod linked to its page.
                if (reason == C3LobbyRequestRejectReason.MissingAddon && client.Room != null &&
                    C3RoomAddon.Differing(client.Room.Addons, process.Install.Addons) is { } addon)
                    screen?.ShowLinkedStatus(C3RoomText.MissingAddon(text, process.Install.Addons, addon,
                        (screen.PresetsPending ? Array.Empty<C3GeneratorAddon>() : screen.Presets.Generators
                            .SelectMany(generator => generator.MoreStarts).ToArray())),
                        () => C3UI.Controls.C3WorkshopLinks.FromSteam(gameRoot));
                else screen?.ShowStatus(C3RoomText.Rejection(text, reason));
            };
            client.AddonsRejected += reason => SettleAddons(C3RoomText.Rejection(text, reason));
            RoomShown += () => SettleAddons(null);
            client.Started += start =>
            {
                started = true;
                Started?.Invoke(start);
            };
            client.Rejected += reason => Ended?.Invoke(reason switch
            {
                C3LobbyRejectReason.Full => text.Key("ui.lobby.rejected.full", "The room is full."),
                C3LobbyRejectReason.WrongPassword => text.Key("internet.invalid.pass", "Invalid password"),
                _ => text.Key("ui.lobby.rejected.version", "This room runs a different game version.")
            });
            client.Kicked += reason => Ended?.Invoke(reason == C3LobbyKickReason.Kicked
                ? text.Key("internet.kicked", "You were kicked from the room")
                : text.Key("ui.lobby.closed", "The host closed the room."));
            client.Disconnected += reason =>
            {
                // A coordinator room that dropped is entered again (Dropped).
                if (this.room is { IsClosed: true, Removal: C3RoomRemoval.None, Key: { } key })
                {
                    Dropped?.Invoke(key);
                    return;
                }

                // Kicked or replaced: the kept room said why (KeepFailed).
                if (this.room is { IsClosed: true }) return;
                Ended?.Invoke(text.Key("leDisconnect", "Your connection is lost") + $" ({reason})");
            };
            client.Promoted += (host, handedOver) => Promoted?.Invoke(host, handedOver);
            room.StatusChanged += ShowHostAway;
            room.KeepFailed += why =>
            {
                if (this.room == null) return;
                Ended?.Invoke(this.room.Removal != C3RoomRemoval.None
                    ? why
                    : text.Key("leDisconnect", "Your connection is lost") + $" ({why})");
            };
            // A dropped coordinator socket: the room waits, calmly, until it is back.
            room.Closed += _ =>
            {
                if (this.room != null) screen?.ShowProgress(text.Key("internet.connecting", "Connecting..."));
            };
            room.JoinedRoom += ShowHostAway;
        }

        // Null until the host sends the room.
        public C3LobbyRoomScreen? Screen => screen;

        internal C3LobbyClient Client => client;

        public event Action? Joined;

        // The host left before the start and the coordinator promoted this
        // player, or the host handed the room to it (true): the owner hosts
        // the room from now on, with this host and the coordinator room
        // (TakeRoom).
        public event Action<C3LobbyHost, bool>? Promoted;

        // The host started: load now, then connect to MatchServer.
        public event Action<C3LobbyStartMessage>? Started;

        public Task<NetworkConnectEndpoint> MatchServer => client.MatchServer;

        // The room ended for this joiner with a reason, or null when it left.
        public event Action<string?>? Ended;

        // Instead of Ended: the coordinator room's socket dropped before the
        // start, and the host let this joiner go; entering the room again
        // (its key) joins it anew.
        public event Action<string>? Dropped;

        // What this joiner entered the room with, to enter it again.
        public string Password { get; } = string.Empty;

        // The coordinator room it is; null for none.
        public string? RoomKey => room?.Key;

        // The player shows in the room's lobby.
        public void InLobby() => room?.InLobby();

        // The started match takes the room over: online it carries this
        // player's ICE signals to the host's match server.
        public IC3Room? TakeRoom()
        {
            IC3Room? taken = room;
            if (taken != null && screen != null) taken.HandOverRefused -= screen.ShowHandOverRefused;
            if (taken != null) taken.StatusChanged -= ShowHostAway;
            if (taken != null) taken.JoinedRoom -= ShowHostAway;
            room = null;
            return taken;
        }

        // The load whose progress goes to the host after Start: the session
        // that shows the room's (C3UIHost sets it). Without one none goes.
        internal C3LoadProgress? Load { get; set; }

        // After Start this joiner's loading progress goes to the host, which
        // forwards it to its match server's start hold.
        public void Update()
        {
            room?.Update();
            client.Update();
            UpdateSending();
            if (started && Load is { } load && progress.Due(load, Time.realtimeSinceStartupAsDouble))
                client.SendLoadProgress(progress.Reported);
        }


        // The prompt over the room while it asks for the room's addons; null otherwise.
        internal C3AddonPrompt? AddonPrompt { get; private set; }

        // The room's addons as its server holds them; one the server lacks
        // stops the room anyway (C3LobbyStartBlock.MissingAddon).
        private static C3AddonNeed[] Needs(C3LobbySnapshot room) => room.Addons.Where(addon => addon.Version.Length != 0)
            .Select(addon => new C3AddonNeed(addon.Id, addon.Version)).ToArray();

        // A joiner holds the room's addons before it may be ready: any it
        // lacks, the prompt gets from the room's server. Leaving the prompt
        // leaves the room; the addons load in the server's versions while
        // the player is in it.
        private void RequireAddons(C3LobbySnapshot room)
        {
            C3AddonNeed[] needs = Needs(room);
            string asked = room.AddonSharing + ";" +
                string.Join(";", needs.Select(need => need.Id + " " + need.Version));
            if (asked == addonsAsked) return;
            addonsAsked = asked;
            addonsPrompt?.Cancel();
            _ = RequireAddonsAsync(needs, room.AddonSharing, addonsPrompt = new CancellationTokenSource());
        }

        // A room that does not share addons leaves the joiner the Workshop
        // page or the addon's own source.
        private async Task RequireAddonsAsync(C3AddonNeed[] needs, C3AddonSharing sharing, CancellationTokenSource asking)
        {
            if (screen == null) return;
            bool met = await C3AddonPrompt.RequireAsync(process, text, screen, needs,
                sharing == C3AddonSharing.Off ? null : FetchAddonAsync, asking.Token, prompt => AddonPrompt = prompt,
                sharing switch
                {
                    C3AddonSharing.Off => text.Key("ui.addons.needed.not_shared", "The host does not share addons."),
                    _ => null
                }, folder: false);
            AddonPrompt = null;
            if (asking.IsCancellationRequested) return;
            if (!met)
            {
                Ended?.Invoke(null);
                return;
            }

            C3AddonNeeds.Pin(process.Install, needs);
            // Their nations and names show now that they load here.
            if (screen != null && client.Room != null) Show(client.Room);
        }

        // An addon from the room's server, installed among the downloaded
        // ones once it checks.
        private async Task FetchAddonAsync(C3AddonNeed need, CancellationToken cancellationToken)
        {
            string zip;
            try
            {
                zip = await client.FetchAddonAsync(new C3RoomAddon(need.Id, need.Version));
            }
            catch (C3AddonFetchException failure)
            {
                throw new System.IO.IOException(failure.Reason switch
                {
                    C3LobbyRequestRejectReason.AddonRefused => text.Key("ui.addons.needed.refused", "the host refused to send it"),
                    C3LobbyRequestRejectReason.AddonNotShared => text.Key("ui.addons.needed.not_shared_short", "the host does not share addons"),
                    C3LobbyRequestRejectReason reason => C3RoomText.Rejection(text, reason).TrimEnd('.'),
                    null when failure.HostLeft => text.Key("ui.addons.needed.host_left", "the host left"),
                    null => text.Key("ui.addons.needed.not_arrived", "it did not arrive")
                }, failure);
            }
            cancellationToken.ThrowIfCancellationRequested();
            C3GameInstallation install = process.Install;
            try
            {
                await Task.Run(() => C3AddonNeeds.Install(install, zip, need, C3MatchFiles.MaximumTransferBytes), cancellationToken);
            }
            finally
            {
                System.IO.File.Delete(zip);
            }
        }

        public void Dispose()
        {
            addonsPrompt?.Cancel();
            SettleAddons(text.Key("ui.addons.room_ended", "The room ended before it took the addons."));
            savePick++;
            if (room != null) room.StatusChanged -= ShowHostAway;
            client.Dispose();
            room?.Dispose();
            screen?.Dispose();
        }

        private bool HostedRoom => room is { Hosted: true };

        // The coordinator waits for the host's lost socket: the room stays,
        // under a notice, until the host is back or another member hosts.
        private void ShowHostAway()
        {
            if (screen == null || room == null) return;
            if (room.HostAway)
                screen.ShowProgress(C3RoomText.HostReconnecting(text));
            else screen.HideProgress();
        }

        // The Settings colour, when no other seat has it. A save fixes each
        // country's.
        private void TakePreferredColour(C3LobbySnapshot room)
        {
            if (room.Save != null) return;
            int preferred = process.Settings.Current.PlayerColor;
            foreach (C3LobbySeat seat in room.Seats)
            {
                if (seat.Occupied && seat.Color == preferred) return;
            }

            client.SetColour(preferred);
        }

        private void OnRoom()
        {
            C3LobbySnapshot room = client.Room!;
            if (screen == null)
            {
                // A hosted room's controller hands control over; nobody else
                // sees Make Host (C3LobbyRoomScreen.Controls).
                screen = new C3LobbyRoomScreen(process, text, gameRoot, isHost: false, room.Map, room.Rules,
                    handsHost: this.room?.HandsHost == true, roomMap: client.PreviewAsync);
                C3LobbyRoomScreen shown = screen;
                if (this.room is IC3RoomBlocks blocks) blocks.BindBlocks(shown);
                shown.PresetsChanged += () => RoomShown?.Invoke();
                screen.ReadyRequested += (ready, fully) => client.SetReady(ready, fully);
                screen.SpectateRequested += client.SetSpectator;
                screen.NationRequested += (seat, nation) =>
                {
                    if (shown.Controls) client.ControlNation(seat, nation);
                    else client.SetNation(nation);
                };
                screen.ColourRequested += (seat, colour) =>
                {
                    if (shown.Controls) client.ControlColour(seat, colour);
                    else client.SetColour(colour);
                };
                // A hosted room's controller changes the room through its server.
                screen.TeamRequested += (seat, team) =>
                {
                    if (shown.Controls) client.ControlTeam(seat, team);
                    else client.SetTeam(team);
                };
                screen.SeatRequested += client.ControlSeat;
                screen.SettingsChanged += () => client.ControlSettings(shown.Map, shown.Rules);
                screen.MapRestoreRequested += client.ControlSettings;
                screen.AssignmentsChanged += client.ControlAssignments;
                screen.StartRequested += client.ControlStart;
                screen.KickRequested += client.ControlKick;
                screen.Proposed += client.Propose;
                screen.OptionProposed += client.ProposeOption;
                screen.ContentProposed += client.ProposeContent;
                screen.NationPoolProposed += client.ProposeNationPool;
                screen.NudgeRequested += client.Nudge;
                screen.OptionPointed += client.Point;
                screen.Drawn += (stroke, sequence, offset, points) => client.SendDraw(stroke, sequence, offset, C3RoomDrawPoints.Map(points));
                screen.Pinged += point => client.SendPing(new Unity.Mathematics.float2(point.x, point.y));
                client.DrawReceived += chunk => C3RoomDrawPoints.Show(screen, chunk);
                screen.HostRequested += client.HandOverControl;
                screen.TakeSeatRequested += client.TakeSeat;
                screen.AssignRequested += client.ControlAssign;
                // A hosted room's controller has its server continue a save.
                screen.SaveRequested += (path, tick, asNewMatch) =>
                {
                    if (shown.Controls) _ = SendSaveAsync(path, tick);
                };
                screen.RoomMatchRequested += (name, tick) =>
                {
                    if (shown.Controls) client.ControlRoomMatch(name, tick);
                };
                if (this.room != null) this.room.HandOverRefused += screen.ShowHandOverRefused;
                screen.ChatSubmitted += client.SendChat;
                screen.LeaveRequested += () => Ended?.Invoke(null);
                Show(room);
                ShowChat();
                TakeColourOnceSeated(room);
                ShowHostAway();
                Joined?.Invoke();
                RequireAddons(room);
                RoomShown?.Invoke();
                return;
            }

            Show(room);
            TakeColourOnceSeated(room);
            RequireAddons(room);
            RoomShown?.Invoke();
        }

        // Raised after each room state is shown.
        internal event Action? RoomShown;

        // The joined room's game speed as Settings shows it: editable only
        // while this player controls the room (a hosted room's controller).
        internal C3MatchSpeedSetting? SpeedSetting()
        {
            if (client.Room is not { } initial || screen is not { } shown) return null;
            C3PresetList<C3SpeedPreset> Speeds() => (shown.PresetsPending ? C3MatchPresets.None : shown.Presets).Speeds;
            return new C3MatchSpeedSetting(() => Speeds().Rows,
                () => Speeds().IndexOf((client.Room ?? initial).Rules.GameSpeed),
                () => client.Room is { } current && current.Player(client.Player)?.IsHost == true &&
                    current.Options.Find("game-speed")?.Editable == true,
                preset =>
                {
                    var speeds = Speeds().Rows;
                    if (client.Room is not { } current || current.Player(client.Player)?.IsHost != true ||
                        preset < 0 || preset >= speeds.Count) return;
                    shown.SetGameSpeed(speeds[preset].Id);
                },
                () => client.Room is { } current && current.Player(client.Player)?.IsHost != true
                    ? "@ui.match.speed_not_host"
                    : null);
        }

        // A hosted room's addons as the Addons window shows them: its
        // controller turns the optional ones through the room's server.
        internal C3RoomAddonsView? AddonsView => client.Room is { } room && HostedRoom
            ? new C3RoomAddonsView(room.Addons, room.Players.Any(player => player.Id == client.Player && player.IsHost),
                TurnAddonsAsync)
            : null;

        // The room's server turns these addons in one change. Done once this
        // member shows the room with them turned, its content reloaded;
        // failed with why when the server refuses them or the room ends.
        internal Task TurnAddonsAsync(IReadOnlyList<(string Id, bool On)> turned)
        {
            addonsTurning?.Done.TrySetCanceled();
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            addonsTurning = (turned, done);
            client.ControlAddons(turned);
            return done.Task;
        }

        // why: the room refused or ended; null once a room is shown, which
        // settles the apply only when it has every addon turned.
        private void SettleAddons(string? why)
        {
            if (addonsTurning is not { } turning) return;
            if (why == null && (client.Room is not { } room || !turning.Turned.All(turned =>
                    room.Addons.Any(addon => addon.Id == turned.Id && addon.State != C3RoomAddonState.Off) == turned.On)))
                return;
            addonsTurning = null;
            if (why == null) turning.Done.TrySetResult(true);
            else turning.Done.TrySetException(new InvalidOperationException(why));
        }

        // A hosted room's controller picked a save: its digest is read off
        // the main thread, then the server asks for it on the save lane
        // (C3LobbyClient.ControlSave). A null path goes back to a generated map.
        private async Task SendSaveAsync(string? path, ulong? tick)
        {
            int pick = ++savePick;
            if (path == null)
            {
                client.ControlSave(null, null);
                return;
            }

            try
            {
                C3SaveFile file = await Task.Run(() => C3SaveFile.Of(path));
                if (pick != savePick) return;
                client.ControlSave(file, tick);
                sendingStatus = SendingStatus(client.SendProgress ?? 0);
                screen?.ShowTransfer(sendingStatus);
            }
            catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException)
            {
                if (pick != savePick) return;
                screen?.ResetSavePick();
                screen?.ShowStatus(exception.Message);
            }
        }

        // A newcomer asks for its colour whenever its seat starts playing.
        // A transcript replaces the chat; the room's message of the day
        // stays its last line.
        private void ShowChat()
        {
            if (screen == null) return;
            screen.SetChat(client.ChatHistory);
            if (client.Motd.Length > 0) screen.AddMotd(client.Motd);
        }

        private void TakeColourOnceSeated(C3LobbySnapshot room)
        {
            bool plays = room.Player(client.Player) is { } self && room.Seats[self.Seat].Plays;
            if (plays && !playing && takesColour) TakePreferredColour(room);
            playing = plays;
        }

        private void Show(C3LobbySnapshot room)
        {
            bool controls = room.Player(client.Player)?.IsHost == true;
            screen!.Controls = controls;
            screen.SetRoomMatches(controls ? client.RoomMatches : Array.Empty<C3MatchListing>());
            screen.Show(room, client.Player, controls ? room.StartBlock : C3LobbyStartBlock.None,
                C3HostRoom.SavePreview(room.Save, client.SaveTerrain, client.SavePreview));
        }

        private string SendingStatus(double fraction) =>
            text.Key("ui.lobby.block.save_pending", "The server is still receiving the saved game.") +
            // A no-break space: the percent never wraps away from the text.
            $"\u00A0{Math.Floor(fraction * 100):0}%";

        private void UpdateSending()
        {
            if (sendingStatus == null) return;
            if (client.SendProgress is { } fraction)
            {
                string next = SendingStatus(fraction);
                if (next != sendingStatus) screen?.ShowTransfer(next);
                sendingStatus = next;
            }
            else
            {
                screen?.ShowTransfer(null);
                sendingStatus = null;
            }
        }
    }

    internal static class C3RoomText
    {
        // A network's refusal of a join, by its code; its own English
        // message goes to the log only.
        public static string Refusal(C3UiText text, string code) => code switch
        {
            "no_room" => text.Key("ui.multiplayer.room_gone", "The room is gone."),
            "player_room_limit" => PlayerRoomLimit(text),
            "rejected" => text.Key("ui.multiplayer.refused.not_admitting", "This room is not admitting players right now."),
            "unavailable" => text.Key("ui.multiplayer.refused.unavailable", "The online service is unavailable. Try again shortly."),
            "auth_required" => text.Key("ui.multiplayer.sign_in_required", "This server requires signing in."),
            "wrong_password" => text.Key("internet.invalid.pass", "Invalid password"),
            "rate_limited" => text.Key("ui.multiplayer.refused.rate_limited",
                "Too many attempts. Wait a moment and try again."),
            BroadcastUnavailable => text.Key("ui.spectator.rejected.unavailable", "The match broadcast is not available."),
            "spectating_unavailable" => text.Key("ui.multiplayer.refused.spectating_unavailable",
                "Spectating is not available for this room."),
            "spectating_disabled" => text.Key("ui.multiplayer.refused.spectating_disabled",
                "This match does not allow external spectators."),
            "spectating_full" => text.Key("ui.multiplayer.refused.spectating_full",
                "This match has reached its spectator limit."),
            "spectator_approval_required" => text.Key("ui.multiplayer.refused.spectator_approval_required",
                "The host has not approved your request to watch."),
            "spectator_denied" => text.Key("ui.multiplayer.refused.spectator_denied",
                "The host declined your request to watch."),
            "spectator_request_expired" => text.Key("ui.spectator.request.expired",
                "Your request to watch expired."),
            "spectator_request_pending" => text.Key("ui.spectator.request.waiting",
                "Waiting for the host to approve your request..."),
            "spectator_requests_full" => text.Key("ui.multiplayer.refused.spectator_requests_full",
                "Too many people are waiting to watch this match. Try again later."),
            // The refusal of a join into the room this identity hosts.
            "own_room" => text.Key("ui.multiplayer.refused.own_room",
                "You already host this room: another of your connections cannot join it."),
            _ => text.Key("ui.multiplayer.refused.generic", "The online service did not let you join this room.")
        };

        // A started LAN room whose announcement names no match server.
        public const string BroadcastUnavailable = "broadcast_unavailable";

        public static string PlayerRoomLimit(C3UiText text) => text.Key("ui.multiplayer.player_room_limit",
            "Your account is already in another room. Leave that room before joining or creating another.");

        public static string HostReconnecting(C3UiText text) => text.Key("ui.lobby.host_reconnecting", "Host reconnecting...");

        // The room's addon as its server holds it, and what this player
        // holds of it: rich text, a Workshop mod by its name where this
        // install knows it, linked to its page (C3WorkshopLinks), in a
        // paper's link colour.
        // known: names of addons this install lacks, as the generators that
        // recommend them give them (C3Generator.MoreStarts).
        public static string MissingAddon(C3UiText text, C3AddonRegistry registry, C3RoomAddon addon,
            IReadOnlyList<C3GeneratorAddon>? known = null)
        {
            C3Runtime.C3Addon? held = registry.Find(addon.Id);
            string Escape(string value) => C3UI.Controls.C3TextMarkup.Escape(value);
            string Format(string key, string fallback, params string[] values) =>
                string.Format(Escape(text.Key(key, fallback)), values);
            return held == null
                ? C3LegacyAddons.Item(addon.Id) is { } item
                    ? Format("ui.lobby.reject.workshop_needed", "This room needs the Steam Workshop mod {0}: subscribe to it on its Workshop page.",
                        C3UI.Controls.C3WorkshopLinks.Name(addon.Id, registry.Versions(addon.Id).FirstOrDefault()?.Name ??
                            known?.FirstOrDefault(each => each.Id == addon.Id)?.Name ?? item.ToString(System.Globalization.CultureInfo.InvariantCulture), C3UI.Controls.C3TextColors.InkLink))
                    : C3LegacyAddons.Folder(addon.Id) is { } folder
                    ? Format("ui.lobby.reject.legacy_addon_absent",
                        "This room needs the legacy addon in a folder named {0}, which you do not have.", Escape(folder))
                    : Format("ui.lobby.reject.addon_absent", "This room needs the addon {0} {1}, which you do not have.",
                        Escape(addon.Id), Escape(addon.Version))
                : held.Manifest.Version != addon.Version
                    ? Format("ui.lobby.reject.addon_version", "This room needs the addon {0} in version {1}; you have {2}.",
                        C3UI.Controls.C3WorkshopLinks.Name(addon.Id, held.Name, C3UI.Controls.C3TextColors.InkLink),
                        Escape(addon.Version), Escape(held.Manifest.Version))
                    : Format("ui.lobby.reject.addon_content", "Your copy of the addon {0} {1} differs from the room's.",
                        C3UI.Controls.C3WorkshopLinks.Name(addon.Id, held.Name, C3UI.Controls.C3TextColors.InkLink), Escape(addon.Version));
        }

        public static string Rejection(C3UiText text, C3LobbyRequestRejectReason reason) => reason switch
        {
            C3LobbyRequestRejectReason.NoSuchSeat => text.Key("ui.lobby.reject.no_such_seat", "There is no such seat."),
            C3LobbyRequestRejectReason.SeatUnavailable => text.Key("ui.lobby.reject.seat_unavailable",
                "That seat has a player."),
            C3LobbyRequestRejectReason.PlayingSeatsFull => text.Translate("@ui.spawn.full"),
            C3LobbyRequestRejectReason.NotPlaying => text.Key("ui.lobby.reject.not_playing",
                "A spectator has no nation."),
            C3LobbyRequestRejectReason.ColourTaken => text.Key("ui.lobby.reject.colour_taken",
                "Another player has that colour."),
            C3LobbyRequestRejectReason.NotController => text.Key("ui.lobby.reject.not_controller",
                "Another player controls the room."),
            C3LobbyRequestRejectReason.CannotStart => text.Key("ui.lobby.block.not_ready",
                "Waiting for players to get ready."),
            C3LobbyRequestRejectReason.CannotKick => text.Key("ui.lobby.kick_refused",
                "The player could not be kicked."),
            C3LobbyRequestRejectReason.InvalidAssignment => text.Translate("@ui.spawn.invalid_assignment"),
            C3LobbyRequestRejectReason.InvalidPlayerCount => text.Translate("@ui.spawn.invalid_count"),
            C3LobbyRequestRejectReason.FixedBySave => text.Key("ui.lobby.reject.fixed_by_save",
                "The saved game fixes that."),
            C3LobbyRequestRejectReason.MissingSave => text.Key("ui.lobby.reject.missing_save",
                "The saved game has not arrived yet."),
            C3LobbyRequestRejectReason.MissingAddon => text.Key("ui.lobby.reject.missing_addon",
                "You do not have the room's addons in the same version."),
            C3LobbyRequestRejectReason.SaveTooLarge => text.Key("ui.lobby.reject.save_too_large",
                "The saved game is too large to send."),
            C3LobbyRequestRejectReason.SaveFailed => text.Key("ui.lobby.reject.save_failed",
                "The server could not continue the saved game."),
            C3LobbyRequestRejectReason.OptionUnavailable => text.Key("ui.lobby.reject.option_unavailable",
                "The room does not offer that option now."),
            C3LobbyRequestRejectReason.AddonUnavailable => text.Key("ui.lobby.reject.addon_unavailable",
                "The room's server cannot send that addon."),
            C3LobbyRequestRejectReason.RateLimited => text.Key("ui.chat.rate_limited",
                "Wait before sending another chat message."),
            _ => reason.ToString()
        };
    }

    // A drawing's points between the room screen and the lobby link, 0..1
    // of the map from its bottom left.
    internal static class C3RoomDrawPoints
    {
        public static Unity.Mathematics.float2[] Map(UnityEngine.Vector2[] points) =>
            System.Array.ConvertAll(points, point => new Unity.Mathematics.float2(point.x, point.y));

        public static UnityEngine.Vector2[] Screen(Unity.Mathematics.float2[] points) =>
            System.Array.ConvertAll(points, point => new UnityEngine.Vector2(point.x, point.y));

        public static void Show(C3UI.Screens.Lobby.C3LobbyRoomScreen screen, C3Lobby.C3LobbyDraw chunk)
        {
            if (chunk.Ping) screen.ShowPing(chunk.Sender, chunk.Team, new UnityEngine.Vector2(chunk.Points[0].x, chunk.Points[0].y));
            else screen.ShowDraw(chunk.Sender, chunk.Team, chunk.StrokeId, chunk.Offset, Screen(chunk.Points));
        }
    }
}
