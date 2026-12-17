// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using C3Bot;
using C3MapGenerator;
using C3World;
using C3Net;
using Debug = UnityEngine.Debug;

namespace C3Lobby
{
    // The joiner endpoint of a LAN room: connects to the host's lobby port,
    // says Hello, keeps the last room state and sends requests. The owner
    // calls Update every frame.
    public sealed class C3LobbyClient : IDisposable
    {
        private readonly IC3NetworkLink link;
        private readonly int protocol;
        private readonly string name;
        private readonly string password;
        private readonly C3Runtime.C3GameInstallation install;
        private readonly IReadOnlyList<C3BotType> offeredBots;
        private readonly List<C3LinkEvent> events = new();
        private readonly List<C3LinkMessage> messages = new();
        private readonly uint host;
        private readonly TaskCompletionSource<NetworkConnectEndpoint> matchServer =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly IC3RoomLink? room;
        // An online room's host member, to tell a host that left from one
        // that handed the room over.
        private string hostMember = string.Empty;
        private bool awaitingHostState;
        private bool connected;
        private bool started;
        private bool ended;
        // Promoted: the link belongs to the C3LobbyHost now.
        private bool handedOver;
        private bool disposed;
        // A join that has no room from the host this long after it began
        // fails: nothing else ends it while an online room relays it.
        public static readonly TimeSpan JoinTimeout = TimeSpan.FromSeconds(30);
        private readonly Stopwatch joining = Stopwatch.StartNew();
        // What arrives from the host on the save lane: the save itself when
        // the host hands the room to this player, asked for a few times.
        private const int SaveAsks = 3;
        private readonly C3TransferReceiver handOver;
        private C3SavedGame? wanted;
        private (byte[] Digest, long Size)? offered;
        // A hosted room's controller: the save it sends its server
        // (ControlSave), once the server asks for it.
        private FileStream? sending;
        private C3SaveFile? sent;
        private C3TransferSender? sender;
        // The server took the pick up (the room said it was pending): once it
        // is no more, the server has continued it or given it up.
        private bool pickTaken;
        // The last loading progress sent: a host the room waited for missed
        // what went meanwhile, so it goes again once the host is back.
        private long? progress;

        // install: the installation this player runs from, which holds its
        // addons and the game it hosts with once promoted; offeredBots: the
        // bot types it offers then (C3Process.OfferedBots).
        public C3LobbyClient(string address, ushort port, string name, string password, int protocol,
            C3Runtime.C3GameInstallation install, IReadOnlyList<C3BotType> offeredBots)
            : this(C3LobbyProtocol.CreateLink(), link => link.Connect(new NetworkConnectEndpoint(address, port)), name,
                password, protocol, install, offeredBots)
        {
            HostAddress = address;
        }

        // An online room: the host is the room's host. When it leaves or
        // hands the room over before the start, the joiner says Hello to the
        // new host, or becomes the host itself (Promoted). An old host that
        // handed its room over goes on over the link it hosted with.
        internal C3LobbyClient(IC3RoomLink link, string name, string password, int protocol,
            C3Runtime.C3GameInstallation install, IReadOnlyList<C3BotType> offeredBots)
            : this((IC3NetworkLink)link, link => ((IC3RoomLink)link).ConnectHost(), name, password, protocol, install,
                offeredBots)
        {
            room = link;
            hostMember = room.Host;
            room.HostChanged += OnHostChanged;
            room.Kicked += OnKicked;
            room.Closed += OnRoomClosed;
        }

        private C3LobbyClient(IC3NetworkLink link, Func<IC3NetworkLink, uint> connect, string name, string password,
            int protocol, C3Runtime.C3GameInstallation install, IReadOnlyList<C3BotType> offeredBots)
        {
            this.name = name;
            this.password = password;
            this.protocol = protocol;
            this.install = install;
            this.offeredBots = offeredBots;
            this.link = link;
            handOver = C3MatchFiles.SaveReceiver(install.Config.Paths.UserData.Working, SaveAsks,
                (message, length) => this.link.Send(host, C3SaveLane.Lane, true, message, length));
            previewInput = new C3TransferReceiver(C3TransferKind.RoomPreview, C3RoomPreview.MaximumBytes, 1,
                (message, length) => this.link.Send(host, C3SaveLane.Lane, true, message, length));
            previewInput.Want(null);
            try
            {
                host = connect(link);
            }
            catch
            {
                link.Dispose();
                throw;
            }
        }

        // The last room state and this joiner's player id in it.
        public C3LobbySnapshot? Room { get; private set; }
        public int Player { get; private set; } = -1;
        public C3LobbyPlayer? Self => Room?.Player(Player);

        // The address the joiner reached the host at: where a Start without
        // a server address points. Empty in an online room.
        public string HostAddress { get; } = string.Empty;

        // The room's save's minimap terrain once the host sent it.
        public C3SaveTerrain? SaveTerrain { get; private set; }

        // The generated room's preview (C3RoomPreview): the input arriving
        // whole on the save lane and decoding, and the room's screen's wait
        // for its map.
        private readonly C3TransferReceiver previewInput;
        private uint previewTransfer;
        private (uint Revision, Task<GeneratedMap> Map)? previewDecoding;
        private readonly C3RoomPreviewWait previewWait = new();

        // One of the room's addons this joiner asked its server for
        // (FetchAddonAsync), packed, arriving whole on the save lane.
        private C3TransferReceiver? addonInput;
        private TaskCompletionSource<string>? addonFetch;

        // The packed addon's file once the room's server sent it; one at a
        // time, a new ask gives up the last. Fails when the server cannot
        // send it, it stops coming or the room ends.
        public Task<string> FetchAddonAsync(C3RoomAddon addon)
        {
            FailAddon("Another addon was asked for.");
            var fetch = addonFetch = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            addonInput = new C3TransferReceiver(C3TransferKind.Addon, C3MatchFiles.MaximumTransferBytes, 3,
                (message, length) => link.Send(host, C3SaveLane.Lane, true, message, length), install.Config.Paths.UserData.Working,
                ".zip");
            addonInput.Want(id => Send(C3LobbyAddonWantedCodec.Packet(addon.Id, addon.Version, id)));
            return fetch.Task;
        }

        private void FailAddon(string why, C3LobbyRequestRejectReason? reason = null, bool hostLeft = false)
        {
            addonInput?.Dispose();
            addonInput = null;
            addonFetch?.TrySetException(new C3AddonFetchException(why, reason, hostLeft));
            addonFetch = null;
        }

        // The room's map for these parameters, once its host sent it.
        public Task<GeneratedMap> PreviewAsync(MapParameters parameters) => previewWait.Wait(parameters);

        // Takes each input the host offers; a newer map's replaces one still
        // arriving.
        private void ReceivePreview(ReadOnlySpan<byte> message)
        {
            if (!C3Transfer.TryReadHeader(message, out byte type, out uint id)) return;
            if (type == C3Transfer.Start)
            {
                if (id <= previewTransfer || message.Length != C3Transfer.StartBytes ||
                    message[C3Transfer.HeaderBytes] != (byte)C3TransferKind.RoomPreview)
                    return;
                previewTransfer = id;
                previewInput.Want(null);
            }
            else if (id != previewTransfer || previewInput.Size == 0) return;
            if (previewInput.Receive(message) is { Bytes: { } input })
            {
                DropPreviewDecode();
                // An input too short to name its revision fails the room's current wait.
                previewDecoding = (C3RoomPreview.Revision(input) ?? Room?.PreviewRevision ?? 0,
                    Task.Run(() => C3RoomPreview.Decode(input)));
                previewInput.Want(null);
            }
            else if (previewInput.Failure != null) previewInput.Want(null);
        }

        // What the host last heard this joiner downloads.
        private (C3LobbyDownload Kind, int Percent) reportedDownload;

        // The room's map arriving is the only download a joiner makes for
        // the room: it never receives the save, and addons do not travel.
        private void ReportDownload()
        {
            (C3LobbyDownload, int) download = previewInput.Size > 0 && previewInput.Received < previewInput.Size
                ? (C3LobbyDownload.Map, (int)(previewInput.Received * 100 / previewInput.Size))
                : default;
            if (download == reportedDownload) return;
            reportedDownload = download;
            Send(C3LobbySetDownloadCodec.Packet(download.Item1, download.Item2));
        }

        // Update takes a decoded preview on the main thread, unless the room
        // moved on meanwhile.
        private void TakePreview()
        {
            if (Room == null || Room.MapFailed || previewDecoding is not { Map: { IsCompleted: true } } taken) return;
            (uint revision, Task<GeneratedMap> decoding) = taken;
            // A preview of the next revision waits for its room state; one the
            // room moved past goes.
            if (revision > Room.PreviewRevision) return;
            previewDecoding = null;
            if (revision < Room.PreviewRevision)
            {
                _ = decoding.Exception;
                return;
            }
            string current = C3RoomPreview.Key(C3RoomPreview.Parameters(Room));
            if (!decoding.IsCompletedSuccessfully) previewWait.Failed(current, decoding.Exception!.GetBaseException());
            // A map nobody waits for, as the host's retry after a failure,
            // goes to the screen with the room.
            else if (C3RoomPreview.Key(decoding.Result.Parameters) == current &&
                     !previewWait.Arrived(current, decoding.Result))
                RoomChanged?.Invoke();
        }

        private void DropPreviewDecode()
        {
            if (previewDecoding is { Map: var discarded })
                _ = discarded.ContinueWith(task => task.Exception, TaskContinuationOptions.OnlyOnFaulted);
            previewDecoding = null;
        }

        // What this player's seat sees of the room's save, with the Full
        // preview; null until the host sent it.
        internal C3SavePreview? SavePreview { get; private set; }

        // The save itself, once the host handing the room to this player
        // sent it whole.
        public C3SaveFile? HandedSave { get; private set; }

        // A hosted room's controller: the confirmed fraction of its save,
        // 0 to 1; null while it sends none.
        public double? SendProgress => sent == null ? null : (double)(sender?.Confirmed ?? 0) / sent.Size;

        // The server's own matches this player may continue while it
        // controls a hosted room; each path is a file name on the server.
        public IReadOnlyList<C3MatchListing> RoomMatches { get; private set; } = Array.Empty<C3MatchListing>();

        public event Action? RoomChanged;
        // Room remains visible while the next host takes over. Its player IDs
        // belong to the previous host until a replacement state is applied.
        internal event Action<bool>? HostStateChanged;
        public event Action<C3LobbyChat>? ChatReceived;
        public event Action? ChatHistoryReceived;
        // The room's message of the day, empty until one came.
        public string Motd { get; private set; } = string.Empty;
        public event Action? MotdReceived;
        internal C3ChatHistory<C3LobbyChat> History { get; set; } = new(message => message.At);
        public IReadOnlyList<C3LobbyChat> ChatHistory => History.Messages;
        public event Action<C3LobbyProposal>? ProposalReceived;
        public event Action<C3LobbyNudge>? NudgeReceived;
        public event Action<C3LobbyRequestRejectReason>? RequestRejected;
        // The room's server refused ControlAddons: none of them turned.
        public event Action<C3LobbyRequestRejectReason>? AddonsRejected;

        // The host started: the joiner loads the match while it waits for
        // MatchServer.
        public event Action<C3LobbyStartMessage>? Started;

        // Where the match runs, once the room started and the host's match
        // server is up. Fails when the room ends before that.
        public Task<NetworkConnectEndpoint> MatchServer => matchServer.Task;

        // The room ended for this joiner before it started: exactly one of
        // these is raised. A started room ends through MatchServer instead.
        public event Action<C3LobbyRejectReason>? Rejected;
        public event Action<C3LobbyKickReason>? Kicked;
        public event Action<string>? Disconnected;

        // This joiner hosts the room now: the coordinator promoted it, or the
        // old host handed the room to it (true) and stays in it. The room
        // continues from the last state it received, in this host, which the
        // owner takes. The client is done.
        public event Action<C3LobbyHost, bool>? Promoted;

        public void Update()
        {
            if (handedOver) return;
            events.Clear();
            link.Poll(events);
            foreach (C3LinkEvent linkEvent in events)
            {
                if (linkEvent.Kind != C3LinkEventKind.Connected || linkEvent.Connection != host) continue;
                connected = true;
                Send(C3LobbyHelloCodec.Packet(new C3LobbyHello(protocol, C3Runtime.C3Build.Version, name, password)));
                if (started && progress is { } reported)
                    Send(C3LobbyLoadProgressCodec.Packet(new C3LobbyLoadProgress(reported)));
            }

            messages.Clear();
            link.Receive(messages);
            foreach (C3LinkMessage message in messages)
            {
                if (ended || message.Connection != host) continue;
                try
                {
                    if (message.Lane == C3SaveLane.Lane) ReceiveSave(link.Bytes(message));
                    else Receive(link.Bytes(message));
                }
                catch (C3WireFormatException exception)
                {
                    // Joined, a stray packet costs nothing; one the join cannot use ends it.
                    if (Room != null)
                        Debug.LogWarning($"C3 lobby: ignored a malformed packet from the host: {exception.Message}");
                    else FailJoin($"the host sent what this game cannot read: {exception.Message}");
                }
            }

            if (!ended) TakePreview();
            if (Room == null && joining.Elapsed >= JoinTimeout) FailJoin("the host did not answer");

            if (!started) handOver.Update();
            // Its server may wait for its host before it starts, as long as
            // the host takes; once on its way, a stalled addon is asked again.
            if (addonInput is { Size: > 0 }) addonInput.Update();
            if (addonInput?.Failure is { } addonFailure) FailAddon(addonFailure);
            previewInput.Update();
            if (previewInput.Failure != null) previewInput.Want(null);
            if (!started && connected && Room != null) ReportDownload();

            if (!started && sender != null)
            {
                try
                {
                    sender.Update();
                }
                catch (IOException exception)
                {
                    // The server gives it up in time and says so.
                    Debug.LogError($"C3 lobby cannot read the save it sends: {exception.Message}");
                    StopSending();
                }
            }

            foreach (C3LinkEvent linkEvent in events)
            {
                if (linkEvent.Kind != C3LinkEventKind.Closed || linkEvent.Connection != host) continue;
                link.Close(host, false);
                connected = false;
                FailAddon("The host left.", hostLeft: true);
                if (ended) continue;
                ended = true;
                if (started) FailMatchServer($"The connection to the host was lost ({linkEvent.Reason}).");
                else Disconnected?.Invoke(linkEvent.Reason);
            }
        }

        public void SetSpectator(bool spectating) =>
            Send(C3LobbySetSpectatorCodec.Packet(new C3LobbySetSpectator(spectating)));

        // Ready for the save the room continues, as this joiner saw it.
        public void SetReady(bool ready, bool fully = false) =>
            Send(C3LobbySetReadyCodec.Packet(new C3LobbySetReady(ready, ready ? wanted?.Digest : null, fully,
                ready && Room is { Addons: { Count: > 0 } addons } ? C3RoomAddon.Held(addons, install.Addons) : null)));

        // Plays this empty seat of the room's save instead of its own.
        public void TakeSeat(int seat) => Send(C3LobbyTakeSeatCodec.Packet(seat));

        public void SetNation(C3Nation? nation) => Send(C3LobbySetNationCodec.Packet(new C3LobbySetNation(nation)));

        public void SetColour(int colour) => Send(C3LobbySetColourCodec.Packet(new C3LobbySetColour(colour)));
        public void SetTeam(int team) => Send(C3LobbySetTeamCodec.Packet(new C3LobbySetTeam(team)));

        // The host fills in the sender.
        public void Propose(C3LobbySetting setting, int argument, int value) =>
            Send(C3LobbyProposalCodec.Packet(new C3LobbyProposal(Math.Max(Player, 0), setting, argument, value)));

        public void ProposeOption(string option, string choice) =>
            Send(C3LobbyProposalCodec.Packet(new C3LobbyProposal(Math.Max(Player, 0), option, choice)));

        // The whole restrictions or nation pool as drafted, in one proposal.
        public void ProposeContent(C3MatchContentRules content) =>
            Send(C3LobbyProposalCodec.Packet(C3LobbyProposal.ForContent(Math.Max(Player, 0), content)));

        public void ProposeNationPool(C3NationPool pool) =>
            Send(C3LobbyProposalCodec.Packet(C3LobbyProposal.ForNationPool(Math.Max(Player, 0), pool)));

        // Points the room at an option and the value it holds here; the host
        // fills in the sender and drops a pointer too soon after the last.
        public void Point(string option, string choice) =>
            Send(C3LobbyProposalCodec.Packet(C3LobbyProposal.Pointing(Math.Max(Player, 0), option, choice)));

        // This player waits for that one to get ready; the host fills in the
        // sender and drops a nudge too soon after the last.
        public void Nudge(int player) =>
            Send(C3LobbyNudgeCodec.Packet(new C3LobbyNudge(Math.Max(Player, 0), false, new[] { player })));

        // A hosted room's controller: what a host changes by hand. The server
        // refuses them from anyone else (NotController).
        public void ControlSeat(int seat, C3LobbySeatKind kind, string? bot) => Send(C3LobbyControlSeatCodec.Packet(
            C3LobbyPacketKind.ControlSeat, new C3LobbyControlSeat(seat, (int)kind, bot)));

        public void ControlNation(int seat, C3Nation? nation) => Send(C3LobbyControlSeatCodec.Packet(
            C3LobbyPacketKind.ControlNation, new C3LobbyControlSeat(seat, 0, nation: nation)));

        public void ControlTeam(int seat, int team) => Send(C3LobbyControlSeatCodec.Packet(
            C3LobbyPacketKind.ControlTeam, new C3LobbyControlSeat(seat, team)));

        public void ControlColour(int seat, int colour) => Send(C3LobbyControlSeatCodec.Packet(
            C3LobbyPacketKind.ControlColour, new C3LobbyControlSeat(seat, colour)));

        // A pool or restrictions past what the settings carry cannot be sent:
        // refused here, as the room would.
        public void ControlSettings(C3LobbyMap map, C3MatchRules rules)
        {
            if (!map.NationPool.FitsRoomSettings || !C3LobbyProposal.FitsContent(rules.Content))
            {
                RequestRejected?.Invoke(C3LobbyRequestRejectReason.OptionUnavailable);
                return;
            }
            Send(C3LobbyControlSettingsCodec.Packet(new C3LobbyControlSettings(map, rules)));
        }

        // A hosted room's controller turns optional addons of its server's
        // policy, all in one change of the room (AddonsRejected when refused).
        public void ControlAddons(IReadOnlyList<(string Id, bool On)> turned) =>
            Send(C3LobbyControlAddonsCodec.Packet(turned));

        public void ControlAssignments(IReadOnlyList<int> assignments) => Send(C3LobbyAssignmentsCodec.Packet(assignments));

        // With what this controller holds of the room's addons (C3RoomAddon.Held).
        public void ControlStart() => Send(C3LobbyProtocol.Packet(C3LobbyPacketKind.ControlStart,
            Room is { Addons: { Count: > 0 } addons } ? C3RoomAddon.Held(addons, install.Addons) : null,
            (in byte[]? held, ref C3WireWriter writer) =>
            {
                writer.WriteBoolean(held != null);
                if (held != null) writer.WriteBytes(held);
            }));

        // A hosted room's controller: the room continues this save from a
        // checkpoint (null: the last saved), which the server asks this
        // player for; a null save goes back to the generated map.
        public void ControlSave(C3SaveFile? save, ulong? tick)
        {
            StopSending();
            if (save != null)
            {
                sending = new FileStream(save.Path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                sent = save;
            }

            Send(C3LobbyControlSaveCodec.Packet(save != null
                ? new C3LobbyControlSave(save.Digest, save.Size, null, tick)
                : C3LobbyControlSave.None));
        }

        // A hosted room's controller: the room continues one of the server's
        // own matches (RoomMatches), by file name.
        public void ControlRoomMatch(string name, ulong? tick)
        {
            StopSending();
            Send(C3LobbyControlSaveCodec.Packet(new C3LobbyControlSave(null, 0, name, tick)));
        }

        private void StopSending()
        {
            sender?.Stop();
            sender = null;
            sending?.Dispose();
            sending = null;
            sent = null;
            pickTaken = false;
        }

        public void ControlKick(int player, bool closeSeat) =>
            Send(C3LobbyControlKickCodec.Packet(new C3LobbyControlKick(player, closeSeat)));

        public void ControlAssign(int seat, int player) => Send(C3LobbyControlAssignCodec.Packet(seat, player));

        // The room's socket is gone: the coordinator told the host this joiner
        // left, so the host serves it no more. Before the start the joiner is
        // disconnected; after it, a match server it was not told of yet fails.
        private void OnRoomClosed(string reason)
        {
            // A broken socket of a kept room: its owner joins it again.
            if (ended || room!.Rejoins) return;
            ended = true;
            if (!started) Disconnected?.Invoke($"the connection to the room was lost ({reason})");
            else if (!matchServer.Task.IsCompleted)
                FailMatchServer($"The connection to the room was lost before the match started ({reason}).");
        }

        private void OnKicked()
        {
            if (ended) return;
            ended = true;
            if (started) FailMatchServer("You were kicked from the room.");
            else Kicked?.Invoke(C3LobbyKickReason.Kicked);
        }

        // A hosted room's controller: player controls the room from now on.
        // The room's ControllerChanged or HandOverRefused answers.
        public void HandOverControl(int player)
        {
            if (room == null || Room?.Player(player) is not { } target) return;
            // Online lobby names are the coordinator nicknames.
            if (room.MemberNamed(target.Name) is { } member) room.HandOver(member);
        }

        // After Start, while loading; the host forwards it to its match
        // server's start hold.
        public void SendLoadProgress(long progress)
        {
            if (!started) return;
            this.progress = progress;
            Send(C3LobbyLoadProgressCodec.Packet(new C3LobbyLoadProgress(progress)));
        }

        // A chunk of a line this member draws on the room's map or the
        // loading screen's; the host routes it to the member's team.
        public void SendDraw(uint strokeId, uint sequence, uint offset, Unity.Mathematics.float2[] points) =>
            Send(C3LobbyDrawCodec.Packet(new C3LobbyDraw(Math.Max(Player, 0), 0, strokeId, sequence, offset, points)));

        // A point this member pings on the same maps, routed as a drawing is.
        public void SendPing(Unity.Mathematics.float2 point) =>
            Send(C3LobbyDrawCodec.Packet(C3LobbyDraw.PingAt(Math.Max(Player, 0), 0, point)));

        // A chunk of a drawing, or a ping, of this member's team, its own
        // included.
        public event Action<C3LobbyDraw>? DrawReceived;

        public void SendChat(string text)
        {
            if (!string.IsNullOrWhiteSpace(text))
                Send(C3LobbyChatCodec.Packet(new C3LobbyChat(Math.Max(Player, 0), text.Trim())));
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            ended = true;
            handOver.Dispose();
            previewInput.Dispose();
            previewWait.Invalidate();
            DropPreviewDecode();
            FailAddon("The room ended.", hostLeft: true);
            StopSending();
            matchServer.TrySetCanceled();
            if (room != null)
            {
                room.HostChanged -= OnHostChanged;
                room.Kicked -= OnKicked;
                room.Closed -= OnRoomClosed;
            }
            if (!handedOver) link.Dispose();
        }

        // After the link moved the host connection (IC3RoomLink).
        private void OnHostChanged(string host)
        {
            // A host that left is gone from the room; one that handed it over stays.
            bool oldHostStays = room!.HasMember(hostMember);
            hostMember = host;
            awaitingHostState = true;
            HostStateChanged?.Invoke(false);
            // What the old host was to send or confirm goes with it.
            FailAddon("The host left.", hostLeft: true);
            // The screen still waits for this map. The next state ends the wait if the map changed.
            previewWait.Invalidate(host != room.You && Room is { Save: null } current
                ? C3RoomPreview.Key(C3RoomPreview.Parameters(current)) : null);
            previewInput.Want(null);
            previewTransfer = 0;
            DropPreviewDecode();
            if (ended) return;
            if (started)
            {
                // No host migration once the room started: the match ran on the old host.
                ended = true;
                FailMatchServer("The host left before the match started.");
                return;
            }

            if (host != room.You)
            {
                // The new host says Connected; Hello goes to it then, and the
                // save goes on from it.
                connected = false;
                return;
            }

            ended = true;
            if (Room == null)
            {
                Disconnected?.Invoke("the host left");
                return;
            }

            handedOver = true;
            // A host handing the room over sent the save first; one that left
            // took it along.
            bool keepSave = oldHostStays && HandedSave != null;
            string gameRoot = install.ResolveGameRoot();
            var state = new C3LobbyState(offeredBots, install, Room, Player, password, oldHostStays,
                (parameters, rules) => C3MapGeneration.StartPoints(install, rules, parameters), keepSave);
            state.ReadTerrainTypes(gameRoot);
            var promoted = new C3LobbyHost(state, protocol, room)
                { GenerateMap = (parameters, rules) => C3MapGeneration.Generate(install, rules, parameters), History = History };
            if (keepSave) promoted.ServeSave(HandedSave, SaveTerrain, Sample(HandedSave!.Path));
            Promoted?.Invoke(promoted, oldHostStays);
        }

        private void Send(byte[] packet)
        {
            if (connected) link.Send(host, 0, true, packet, packet.Length);
        }

        private void Receive(ReadOnlySpan<byte> packet)
        {
            C3LobbyPacketKind kind = C3LobbyProtocol.ReadHeader(packet, out C3WireReader reader);
            switch (kind)
            {
                case C3LobbyPacketKind.State:
                    C3LobbyStateMessage state = C3LobbyStateCodec.Unmarshal(ref reader, Room?.Options);
                    string key = C3RoomPreview.Key(C3RoomPreview.Parameters(state.Snapshot));
                    // Only the host's preview revision supersedes a preview: new
                    // options or rules leave the map as it was. A preview of
                    // this revision that came first stays for TakePreview.
                    if (Room is { } previous && previous.PreviewRevision != state.Snapshot.PreviewRevision)
                    {
                        string previousKey = C3RoomPreview.Key(C3RoomPreview.Parameters(previous));
                        previewWait.Invalidate(state.Snapshot.Save == null && previousKey != key ? key : null);
                        if (previewDecoding is { } decoding && decoding.Revision < state.Snapshot.PreviewRevision)
                            DropPreviewDecode();
                    }
                    Room = state.Snapshot;
                    Player = state.Recipient;
                    // An addon change asks nobody again on the host: a ready
                    // joiner that no longer holds the room's addons as its
                    // server does takes its own ready back, to download them.
                    if (Self is { IsHost: false, Ready: true } && C3RoomAddon.Held(Room.Addons, install.Addons) == null)
                        SetReady(false);
                    // A controller that lost control takes its save along; one
                    // whose server has it all and continues it is done sending.
                    pickTaken |= sent != null && Room.SavePending;
                    if (sent != null && (Self?.IsHost != true || pickTaken && !Room.SavePending)) StopSending();
                    if (Room.Save is not { } save || wanted == null || !save.Digest.AsSpan().SequenceEqual(wanted.Digest))
                    {
                        wanted = Room.Save;
                        SaveTerrain = null;
                        SavePreview = null;
                    }

                    previewWait.RoomAt(key);
                    RoomChanged?.Invoke();
                    if (awaitingHostState)
                    {
                        awaitingHostState = false;
                        HostStateChanged?.Invoke(true);
                    }
                    break;
                case C3LobbyPacketKind.NoRoomPreview:
                    GeneratorRefusal? refusal = C3LobbyNoPreviewCodec.Unmarshal(ref reader);
                    if (Room != null)
                        previewWait.Failed(C3RoomPreview.Key(C3RoomPreview.Parameters(Room)),
                            refusal ?? (Exception)new InvalidOperationException("The room cannot preview its map."));
                    break;
                case C3LobbyPacketKind.SaveTerrain:
                    (byte[] pick, C3SaveTerrain terrain) = C3LobbySaveTerrainCodec.Unmarshal(ref reader);
                    if (Room?.Save is { } picked && pick.AsSpan().SequenceEqual(picked.Digest))
                    {
                        SaveTerrain = terrain;
                        RoomChanged?.Invoke();
                    }

                    break;
                case C3LobbyPacketKind.SavePreview:
                    (byte[] digest, C3SavePreview preview) = C3LobbySavePreviewCodec.Unmarshal(ref reader);
                    if (Room?.Save is { } shown && digest.AsSpan().SequenceEqual(shown.Digest))
                    {
                        SavePreview = preview;
                        RoomChanged?.Invoke();
                    }

                    break;
                case C3LobbyPacketKind.SaveOffer:
                    offered = C3LobbySaveOfferCodec.Unmarshal(ref reader);
                    HandedSave = null;
                    byte[] offeredDigest = offered.Value.Digest;
                    handOver.Want(id => Send(C3LobbySaveWantedCodec.Packet(offeredDigest, id)), offered.Value.Size);
                    break;
                case C3LobbyPacketKind.SaveWanted:
                    (byte[] asked, uint transfer) = C3LobbySaveWantedCodec.Unmarshal(ref reader);
                    if (sending != null && sent != null && asked.AsSpan().SequenceEqual(sent.Digest))
                    {
                        sender?.Stop();
                        sender = C3TransferSender.OnLink(link, host, C3SaveLane.Lane, transfer, C3TransferKind.Save, sending,
                            sent.Size);
                    }

                    break;
                case C3LobbyPacketKind.RoomMatches:
                    RoomMatches = C3LobbyRoomMatchesCodec.Unmarshal(ref reader);
                    RoomChanged?.Invoke();
                    break;
                case C3LobbyPacketKind.Draw:
                    DrawReceived?.Invoke(C3LobbyDrawCodec.Unmarshal(ref reader));
                    break;
                case C3LobbyPacketKind.Chat:
                    C3LobbyChat chat = C3LobbyChatCodec.Unmarshal(ref reader);
                    History.Add(chat);
                    ChatReceived?.Invoke(chat);
                    break;
                case C3LobbyPacketKind.ChatHistory:
                    History.Replace(C3LobbyChatHistoryCodec.Unmarshal(ref reader));
                    ChatHistoryReceived?.Invoke();
                    break;
                case C3LobbyPacketKind.Motd:
                    Motd = C3LobbyMotdCodec.Unmarshal(ref reader);
                    MotdReceived?.Invoke();
                    break;
                case C3LobbyPacketKind.Propose:
                    ProposalReceived?.Invoke(C3LobbyProposalCodec.Unmarshal(ref reader));
                    break;
                case C3LobbyPacketKind.Nudge:
                    NudgeReceived?.Invoke(C3LobbyNudgeCodec.Unmarshal(ref reader));
                    break;
                case C3LobbyPacketKind.RequestRejected:
                    C3LobbyRequestRejected rejected = C3LobbyRequestRejectedCodec.Unmarshal(ref reader);
                    // The server gave up the save this controller sends.
                    if (rejected.Request == C3LobbyPacketKind.ControlSave) StopSending();
                    if (rejected.Request == C3LobbyPacketKind.ControlAddons)
                    {
                        AddonsRejected?.Invoke(rejected.Reason);
                        break;
                    }
                    if (rejected.Request == C3LobbyPacketKind.AddonWanted)
                    {
                        FailAddon($"The room's server did not send the addon: {rejected.Reason}.", rejected.Reason);
                        break;
                    }
                    RequestRejected?.Invoke(rejected.Reason);
                    break;
                default:
                    End(kind, ref reader);
                    break;
            }
        }

        // The final message of the room: the host closes the connection
        // after it.
        private void End(C3LobbyPacketKind kind, ref C3WireReader reader)
        {
            switch (kind)
            {
                case C3LobbyPacketKind.Start:
                    started = true;
                    StopSending();
                    Started?.Invoke(C3LobbyStartCodec.Unmarshal(ref reader));
                    return;
                case C3LobbyPacketKind.MatchServer:
                    C3LobbyMatchServer server = C3LobbyMatchServerCodec.Unmarshal(ref reader);
                    if (!started) throw new C3WireFormatException("The host sent MatchServer before Start.");
                    matchServer.TrySetResult(new NetworkConnectEndpoint(
                        string.IsNullOrEmpty(server.ServerAddress) ? HostAddress : server.ServerAddress, server.Port));
                    // The connection stays open for loading progress.
                    return;
                case C3LobbyPacketKind.MatchServerStopped:
                    // The menu reads it off the room.
                    return;
                case C3LobbyPacketKind.Rejected:
                    Rejected?.Invoke(C3LobbyRejectedCodec.Unmarshal(ref reader).Reason);
                    break;
                case C3LobbyPacketKind.Kick:
                    C3LobbyKickReason reason = C3LobbyKickCodec.Unmarshal(ref reader).Reason;
                    if (started) FailMatchServer("The host closed the room before the match started.");
                    else Kicked?.Invoke(reason);
                    break;
                default:
                    throw new C3WireFormatException($"The host sent {kind}.");
            }

            ended = true;
        }

        // A file from the host on the save lane; whole, it is the room's save
        // or the one handed over with the room.
        private void ReceiveSave(ReadOnlySpan<byte> message)
        {
            sender?.Acknowledge(message);
            ReceivePreview(message);
            try
            {
                if (addonInput?.Receive(message) is { Path: { } zip })
                {
                    TaskCompletionSource<string>? fetch = addonFetch;
                    addonInput.Dispose();
                    addonInput = null;
                    addonFetch = null;
                    fetch?.TrySetResult(zip);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                FailAddon(exception.Message);
            }
            try
            {
                if (handOver.Receive(message) is { } handed) Arrived(handed.Path!);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // This joiner cannot keep it (a full disk): it goes without it.
                Debug.LogError($"C3 lobby cannot receive the room's save: {exception.Message}");
            }
        }

        // The receiver asked for the offered save alone (SaveOffer wants anew).
        private void Arrived(string path)
        {
            if (offered is { } offer && HandedSave == null)
            {
                HandedSave = new C3SaveFile(path, offer.Size, offer.Digest);
                Send(C3LobbySaveOfferCodec.Received(offer.Digest));
            }
        }

        // The save's latest minimap sample for the Full preview; a save that
        // cannot give one previews nothing.
        internal static (C3MatchMinimap.Marker[] Markers, C3MatchMinimap.Fog Fog, float Size)? Sample(string path)
        {
            try
            {
                return C3SavePreview.ReadLatest(path);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                Debug.LogWarning($"C3 lobby cannot preview the saved game: {exception.Message}");
                return null;
            }
        }

        // Before the host sent the room: the join ends with the reason.
        private void FailJoin(string reason)
        {
            if (ended) return;
            ended = true;
            Debug.LogWarning($"C3 lobby: the join failed: {reason}.");
            Disconnected?.Invoke(reason);
        }

        // Only a started joiner awaits MatchServer.
        private void FailMatchServer(string reason) =>
            matchServer.TrySetException(new InvalidOperationException(reason));
    }

    // Why a room addon did not come (C3LobbyClient.FetchAddonAsync): the
    // server's refusal, or null when it stopped coming or the host left.
    public sealed class C3AddonFetchException : IOException
    {
        public C3AddonFetchException(string message, C3LobbyRequestRejectReason? reason, bool hostLeft) : base(message)
        {
            Reason = reason;
            HostLeft = hostLeft;
        }

        public C3LobbyRequestRejectReason? Reason { get; }
        // The host left or the room ended before the addon came.
        public bool HostLeft { get; }
    }
}
