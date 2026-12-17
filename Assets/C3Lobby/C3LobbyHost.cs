// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using C3MapGenerator;
using C3Runtime;
using C3World;
using C3Net;
using Debug = UnityEngine.Debug;

namespace C3Lobby
{
    // The host endpoint of a LAN room: its own network link and port, never
    // the match transport. It checks each joiner's Hello, applies its
    // requests to the room state, broadcasts every change, relays chat and
    // sends Kick, Start and MatchServer. The owner calls Update every frame.
    public sealed class C3LobbyHost : IDisposable
    {
        private readonly C3LobbyState state;
        private readonly int protocol;
        private readonly IC3NetworkLink link;
        // Joined connections by lobby player id, and connections still waiting for Hello.
        private readonly Dictionary<int, uint> peersByPlayer = new();
        private readonly Dictionary<uint, int> playersByPeer = new();
        private readonly Dictionary<uint, long> pending = new();
        private readonly List<C3LinkEvent> events = new();
        private readonly List<C3LinkMessage> messages = new();
        internal C3ChatHistory<C3LobbyChat> History { get; set; } = new(message => message.At);
        public IReadOnlyList<C3LobbyChat> ChatHistory => History.Messages;
        // A hosted room's message of the day: each joiner gets it once, on
        // arrival after the transcript; empty sends none.
        public string Motd { get; set; } = string.Empty;
        // Started: the room takes no joiners or requests. Its connections
        // stay open until the room is disposed, after the match started:
        // they carry the joiners' loading progress and their departures.
        private bool started;
        // Set before StartRequested, including the asynchronous preparation
        // before Start sends the finalized roster.
        private bool starting;
        private bool closed;
        // Handed over: the link belongs to the C3LobbyClient now.
        private bool handedOver;
        // What ServeMatch sent, sent again after a rejoin (OnRejoined).
        private byte[]? matchServer;
        private bool rejoined;
        private readonly Dictionary<int, long> progressByPlayer = new();
        private readonly HashSet<int> pendingKicks = new();
        // The room's save on this machine (ServeSave): its minimap terrain,
        // which each joiner gets once, and the players that have it; the save
        // itself, which only the player a hand-over waits on asks for; its
        // latest minimap sample for the Full preview; the file going to the
        // player that asked, on the save lane.
        private C3SaveTerrain? terrain;
        private readonly HashSet<int> terrainSent = new();
        // A generated room's preview (C3RoomPreview): the latest map this
        // server generated or generates, by key and revision, with its input;
        // the joiners it went to (null: told there is none); the room's revision
        // and since when it holds; whether a failed one goes again, and the
        // host's own screen's wait.
        private (string Key, uint Revision, Task<(GeneratedMap Map, byte[] Input)> Done)? preview;
        private readonly Dictionary<uint, C3TransferSender?> previewSent = new();
        private long previewSince;
        private uint previewRevision;
        private uint lastPreviewTransfer;
        private string? previewKey;
        private bool previewRetry, previewReported;
        private readonly C3RoomPreviewWait previewWait = new();
        private FileStream? full;
        private C3SaveFile? saveFile;
        private (C3MatchMinimap.Marker[] Markers, C3MatchMinimap.Fog Fog, float Size)? sample;
        private readonly Dictionary<uint, C3TransferSender> senders = new();
        private int handingTo = -1;
        // A hosted room: the save its controller sends (ControlSave), from
        // that connection, and the checkpoint it continues; the server's own
        // matches the controller may pick, and the player they went to last.
        private C3TransferReceiver? upload;
        private uint uploader;
        private ulong? uploadTick;
        private byte[]? roomMatches;
        private int roomMatchesSentTo = -1;
        // Each seat's preview and its packet, and the seat each joiner's
        // last showed.
        private readonly Dictionary<(uint Slot, bool Objects), (C3SavePreview Seen, byte[] Packet)> previews = new();
        private readonly Dictionary<int, (uint Slot, bool Objects)> previewed = new();
        // The room options each joiner got last (StatePacket).
        private readonly Dictionary<int, C3RoomOptions> sentOptions = new();
        private string? stateSendFailure;
        // The room's addons packed for joiners that lack them, by id and
        // version, each packed once; and what goes to each joiner, packed
        // or still packing (AddonWanted).
        private readonly Dictionary<(string Id, string Version), Task<string>> packed = new();
        private readonly Dictionary<uint, (Task<string> Packing, uint Transfer, FileStream? File, C3TransferSender? Sender)>
            addonSent = new();
        // Joiners' asks the host has yet to answer (C3AddonSharing.Request).
        private readonly Dictionary<uint, (string Id, string Version, uint Transfer)> addonAsked = new();
        // What the host sent once: a joiner asking again for an addon that
        // stalled on its way gets it without a second ask.
        private readonly HashSet<(uint Peer, string Id, string Version)> addonSentOnce = new();
        // Announces a LAN room while it is open.
        private C3LobbyAnnouncer? announcer;

        // announces: the room is announced on the local network until it
        // closes (C3LobbyAnnouncer).
        public C3LobbyHost(C3LobbyState state, int protocol = C3NetworkProtocol.Version, string listenAddress = "0.0.0.0", ushort port = 0,
            bool announces = false)
            : this(state, protocol, C3LobbyProtocol.CreateLink(), new NetworkListenEndpoint(listenAddress, port))
        {
            if (!announces) return;
            try
            {
                announcer = new C3LobbyAnnouncer(() => Announcement);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        // An online room: the joiners are the room's members. A promoted
        // joiner's room goes on over the link it joined with.
        internal C3LobbyHost(C3LobbyState state, int protocol, IC3RoomLink link)
            : this(state, protocol, link, new NetworkListenEndpoint("0.0.0.0", 0))
        {
        }

        private C3LobbyHost(C3LobbyState state, int protocol, IC3NetworkLink link, NetworkListenEndpoint endpoint)
        {
            this.state = state ?? throw new ArgumentNullException(nameof(state));
            this.protocol = protocol;
            this.link = link;
            try
            {
                Port = link.Listen(endpoint);
            }
            catch
            {
                link.Dispose();
                throw;
            }

            state.Changed += Broadcast;
            if (link is IC3RoomLink room)
            {
                room.HostChanged += OnHostChanged;
                room.JoinedRoom += OnRejoined;
            }
        }

        public ushort Port { get; }
        public C3LobbyState State => state;

        // A connection that has not said Hello by then is dropped, like an
        // unjoined match connection.
        internal TimeSpan HelloTimeout { get; set; } = C3UnjoinedConnectionTimeoutSystem.DefaultTimeout;
        internal bool StrictProtocol { get; set; } = C3Build.Strict;

        // What C3LobbyAnnouncer broadcasts for this room.
        public C3LobbyAnnounce Announcement => new(protocol, state.Summary, Port, started: false, version: C3Build.Version);

        // A chat line, from the host or relayed from a joiner: sender id and text.
        public event Action<C3LobbyChat>? ChatReceived;

        // A joiner's proposal, relayed to every joiner.
        public event Action<C3LobbyProposal>? ProposalReceived;

        // After Start, by lobby player id: a joiner reported higher loading
        // progress than before (a repeat is not relayed), or its connection
        // closed.
        public event Action<int, long>? JoinerProgressed;
        public event Action<int>? JoinerLeft;

        // A hosted room's controller asked to start, and nothing blocks it.
        public event Action? StartRequested;

        // A hosted room's controller picked what the room continues: the
        // checked copy of the save it sent, from a checkpoint (null: the last
        // saved), or nothing (a null path) for the generated map.
        public event Action<string?, ulong?>? SaveSent;

        // A hosted room's controller picked one of the server's own matches
        // (OfferRoomMatches) by file name, from a checkpoint.
        public event Action<string, ulong?>? RoomMatchPicked;

        // The host handed an online room over (HandOver): it goes on as a
        // joiner of the new host, through this client, which the owner takes.
        // The host is done.
        public event Action<C3LobbyClient>? HandedOver;

        // An online room the host plays in, not started yet: HandOver may
        // make another player its host.
        public bool CanHandOver => Central && !state.Hosted && !started && !closed;

        private bool Central => link is IC3RoomLink;

        // A joined player's connection as the link sees it.
        internal bool TryGetJoinerStats(int player, out C3LinkStats stats)
        {
            stats = default;
            return peersByPlayer.TryGetValue(player, out uint peer) && link.TryGetStats(peer, out stats);
        }

        // A game coordinator member's lobby player, once it said Hello.
        public int? PlayerOf(string member) =>
            link is IC3RoomLink room && room.TryGetConnection(member, out uint connection) &&
            playersByPeer.TryGetValue(connection, out int player)
                ? player
                : null;

        public void Update()
        {
            if (!started && !closed && !handedOver) state.UpdatePresets();
            announcer?.Update();
            if (handedOver) return;
            events.Clear();
            link.Poll(events);
            foreach (C3LinkEvent linkEvent in events)
            {
                if (linkEvent.Kind != C3LinkEventKind.Connected) continue;
                if (closed || started) link.Close(linkEvent.Connection, false);
                else pending[linkEvent.Connection] = Stopwatch.GetTimestamp();
            }

            messages.Clear();
            link.Receive(messages);
            foreach (C3LinkMessage message in messages)
            {
                if (!pending.ContainsKey(message.Connection) && !playersByPeer.ContainsKey(message.Connection)) continue;
                try
                {
                    if (message.Lane == C3SaveLane.Lane) ReceiveSaveLane(message.Connection, link.Bytes(message));
                    else Receive(message.Connection, link.Bytes(message));
                }
                catch (MalformedRequest exception)
                {
                    Debug.LogWarning($"C3 lobby dropped a joiner that sent a malformed packet: {exception.Message}");
                    Drop(message.Connection, null);
                }
            }

            foreach (C3LinkEvent linkEvent in events)
            {
                if (linkEvent.Kind != C3LinkEventKind.Closed) continue;
                link.Close(linkEvent.Connection, false);
                Left(linkEvent.Connection);
            }

            if (rejoined) SendMissed();
            SendRoomPreview();
            SendPreviews();
            SendTerrain();
            SendRoomMatches();
            CheckUpload();
            try
            {
                foreach (C3TransferSender sender in senders.Values) sender.Update();
                foreach (C3TransferSender? sender in previewSent.Values) sender?.Update();
            }
            catch (IOException exception)
            {
                // Joiners go without it; a pick of another save serves anew.
                Debug.LogError($"C3 lobby cannot read the room's save: {exception.Message}");
                ServeSave(null);
            }

            SendAddons();

            long now = Stopwatch.GetTimestamp();
            List<uint>? expired = null;
            foreach (KeyValuePair<uint, long> waiting in pending)
            {
                if (now - waiting.Value >= HelloTimeout.TotalSeconds * Stopwatch.Frequency)
                    (expired ??= new List<uint>()).Add(waiting.Key);
            }

            if (expired == null) return;
            foreach (uint connection in expired) Drop(connection, null);
        }

        // The room continues a save (C3LobbyState.SetSave): each joiner gets
        // its minimap terrain; the save goes to the player the room is handed
        // to; with the Full preview each joiner gets what its seat sees of
        // the sample. Nothing serves nothing.
        internal void ServeSave(C3SaveFile? save, C3SaveTerrain? minimapTerrain = null,
            (C3MatchMinimap.Marker[] Markers, C3MatchMinimap.Fog Fog, float Size)? latest = null)
        {
            full?.Dispose();
            full = null;
            terrain = minimapTerrain;
            terrainSent.Clear();
            saveFile = save;
            sample = latest;
            StopSending();
            previews.Clear();
            previewed.Clear();
            handingTo = -1;
            // Delete sharing lets the match's quick save or autosave replace
            // the file while the room still serves it.
            if (save != null) full = Open(save.Path);

            static FileStream Open(string path) =>
                new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }

        // The save the room continues, on this machine, or null.
        public C3SaveFile? Save => saveFile;

        // Its minimap terrain, which the room previews it on, or null.
        public C3SaveTerrain? Terrain => terrain;

        // Generates the room's parameters-only map; none, no previews.
        public Func<MapParameters, C3MatchRules, GeneratedMap>? GenerateMap { get; set; }

        // The room's map as its joiners get it, for the host's own screen. A
        // failed one is generated again for the next request.
        public Task<GeneratedMap> PreviewAsync(MapParameters parameters)
        {
            FollowPreview(state.PreviewSelection);
            bool failed = preview is { Done: { IsFaulted: true } } latest && latest.Revision == previewRevision &&
                latest.Key == C3RoomPreview.Key(parameters);
            previewRetry |= failed;
            return previewWait.Wait(parameters, failed);
        }

        private void FollowPreview((uint Revision, string? Key) selection)
        {
            if (previewRevision == selection.Revision) return;
            previewWait.Invalidate(previewKey == selection.Key ? null : selection.Key);
            previewKey = selection.Key;
            previewRevision = selection.Revision;
            previewSince = Stopwatch.GetTimestamp();
            previewRetry = false;
            StopPreviews();
        }

        // Once the room's map settings held a moment, one generation at a
        // time, the latest going next; each joiner gets each map once. A
        // room on a save shows its stored minimap: a wait for the map ends
        // once the save goes.
        private void SendRoomPreview()
        {
            if (GenerateMap is not { } generate || started || closed) return;
            uint revision = state.PreviewSelection.Revision;
            if (previewRevision != revision) Broadcast();
            if (state.PresetsPending || state.PresetFailure != null) return;
            if (state.Save != null)
            {
                state.SetMapFailed(false);
                return;
            }

            MapParameters parameters = C3RoomPreview.Parameters(state.Map, state.StartPoints);
            string key = C3RoomPreview.Key(parameters);
            previewWait.RoomAt(key);
            if (Stopwatch.GetTimestamp() - previewSince >= PreviewSettle.TotalSeconds * Stopwatch.Frequency &&
                (preview?.Revision != revision || previewRetry) && preview?.Done.IsCompleted != false)
            {
                previewRetry = previewReported = false;
                state.SetMapFailed(false);
                StopPreviews();
                C3MatchRules rules = state.Rules;
                if (preview is { Done: { IsFaulted: true } old }) _ = old.Exception;
                preview = (key, revision, Task.Run(() =>
                {
                    GeneratedMap map = generate(parameters, rules);
                    byte[] input = C3RoomPreview.Encode(map, revision);
                    return input.Length <= C3RoomPreview.MaximumBytes ? (map, input)
                        : throw new InvalidDataException($"The map's preview takes {input.Length} bytes.");
                }));
            }

            if (preview is not { Done: { IsCompleted: true } done } shown || shown.Revision != revision) return;
            byte[] sent = Array.Empty<byte>();
            // What the generator told the players, where it refused the settings.
            GeneratorRefusal? refusal = null;
            if (done.IsCompletedSuccessfully)
            {
                previewWait.Arrived(shown.Key, done.Result.Map);
                sent = done.Result.Input;
            }
            else
            {
                refusal = done.Exception!.GetBaseException() as GeneratorRefusal;
                if (!previewReported)
                {
                    previewReported = true;
                    if (refusal != null) Debug.Log($"C3 room's map settings are refused: {refusal.Message}");
                    else Debug.LogError($"C3 room cannot preview its map: {done.Exception.GetBaseException()}");
                    previewWait.Failed(shown.Key, done.Exception.GetBaseException());
                    state.SetMapFailed(true);
                }
            }

            // The input goes whole on the save lane (C3Transfer), as a save does.
            foreach (uint peer in peersByPlayer.Values)
            {
                if (previewSent.ContainsKey(peer)) continue;
                if (sent.Length == 0) Send(peer, C3LobbyNoPreviewCodec.Packet(refusal));
                previewSent[peer] = sent.Length == 0 ? null : C3TransferSender.OnLink(link, peer, C3SaveLane.Lane,
                    ++lastPreviewTransfer, C3TransferKind.RoomPreview, new MemoryStream(sent, false), sent.Length);
            }
        }

        private void StopPreviews()
        {
            foreach (C3TransferSender? sender in previewSent.Values) sender?.Stop();
            previewSent.Clear();
        }

        private static readonly TimeSpan PreviewSettle = TimeSpan.FromMilliseconds(300);

        private void SendTerrain()
        {
            if (terrain is not { } shown || state.Save is not { } save || started || closed) return;
            foreach (KeyValuePair<int, uint> joined in peersByPlayer)
                if (terrainSent.Add(joined.Key)) Send(joined.Value, C3LobbySaveTerrainCodec.Packet(save.Digest, shown));
        }

        // A hosted room's own matches its controller may continue, newest
        // first; the controller, and each one after it, gets them.
        internal void OfferRoomMatches(IReadOnlyList<C3MatchListing> listings)
        {
            roomMatches = C3LobbyRoomMatchesCodec.Packet(listings);
            roomMatchesSentTo = -1;
        }

        private void SendRoomMatches()
        {
            if (roomMatches == null || started || closed) return;
            foreach (KeyValuePair<int, uint> joined in peersByPlayer)
            {
                if (!state.Controls(joined.Key) || roomMatchesSentTo == joined.Key) continue;
                Send(joined.Value, roomMatches);
                roomMatchesSentTo = joined.Key;
            }
        }

        // A controller that left or handed control on takes its save along;
        // one that stops coming or does not check is refused, the controller
        // told.
        private void CheckUpload()
        {
            if (upload == null) return;
            if (started || closed || !playersByPeer.TryGetValue(uploader, out int player) || !state.Controls(player))
            {
                CancelUpload();
                state.SetSavePending(false);
                return;
            }

            upload.Update();
            if (upload.Failure is { } why) FailUpload(why);
        }

        // The controller's save, on the save lane, within the size it named;
        // once whole and checked it is the room's pick.
        private void ReceiveSaveLane(uint peer, ReadOnlySpan<byte> message)
        {
            if (senders.TryGetValue(peer, out C3TransferSender? sender)) sender.Acknowledge(message);
            if (previewSent.TryGetValue(peer, out C3TransferSender? previewing)) previewing?.Acknowledge(message);
            if (addonSent.TryGetValue(peer, out var addon)) addon.Sender?.Acknowledge(message);
            if (upload == null || peer != uploader) return;
            C3TransferArrival? arrived;
            try
            {
                arrived = upload.Receive(message);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                FailUpload(exception.Message);
                return;
            }

            if (upload.Failure is { } why)
            {
                FailUpload(why);
                return;
            }

            if (arrived is not { } copy) return;

            ulong? tick = uploadTick;
            CancelUpload();
            SaveSent?.Invoke(copy.Path!, tick);
        }

        private void FailUpload(string why)
        {
            Debug.LogWarning($"C3 lobby: the controller's save is refused: {why}");
            uint peer = uploader;
            CancelUpload();
            state.SetSavePending(false);
            Send(peer, C3LobbyRequestRejectedCodec.Packet(new C3LobbyRequestRejected(C3LobbyPacketKind.ControlSave,
                C3LobbyRequestRejectReason.SaveFailed)));
        }

        private void CancelUpload()
        {
            upload?.Dispose();
            upload = null;
        }

        private void StopSending()
        {
            foreach (C3TransferSender sender in senders.Values) sender.Stop();
            senders.Clear();
        }

        // A hosted room's server could not continue its controller's pick:
        // the room stays as it was, and the controller is told why.
        internal void RejectSave(C3LobbyRequestRejectReason reason)
        {
            state.SetSavePending(false);
            foreach (KeyValuePair<int, uint> joined in peersByPlayer)
                if (state.Controls(joined.Key))
                    Send(joined.Value, C3LobbyRequestRejectedCodec.Packet(
                        new C3LobbyRequestRejected(C3LobbyPacketKind.ControlSave, reason)));
        }

        // What the player's seat sees of the save with the map preview; null
        // without a save, its sample, or with the Hidden preview.
        internal C3SavePreview? Preview(int player)
        {
            if (state.Save == null || state.Map.Preview == C3MapPreview.Hidden ||
                state.Snapshot().Player(player) is not { } seated) return null;
            return Seen(PreviewKey(seated.Seat))?.Seen;
        }

        private (C3SavePreview Seen, byte[] Packet)? Seen((uint Slot, bool Objects) key)
        {
            if (sample is not { } latest || state.Save is not { } save) return null;
            if (!previews.TryGetValue(key, out var seen))
            {
                C3SavePreview preview = C3SavePreview.For(latest, key.Slot, key.Objects);
                previews[key] = seen = (preview, C3LobbySavePreviewCodec.Packet(save.Digest, preview));
            }

            return seen;
        }

        public void SendChat(string text) => Chat(C3LobbyState.HostPlayer, text);

        internal void SendServerChat(string text) => PublishChat(C3LobbyChat.ServerSender, string.Empty, text);

        // The host waits for this player to get ready.
        public void Nudge(int player) => Nudge(C3LobbyState.HostPlayer, false, new[] { player });

        // The host tried to start: who holds it up.
        public void TellNotReady() => Nudge(C3LobbyState.HostPlayer, true, NotReady());

        // A nudge or a start held up, to every member and the host itself.
        public event Action<C3LobbyNudge>? NudgeReceived;

        // How often a member may nudge one player, or say its start is held
        // up: anyone may nudge, so one nudger never floods the chat.
        internal TimeSpan NudgeInterval { get; set; } = TimeSpan.FromSeconds(20);

        private readonly Dictionary<(int Sender, int Player), long> nudged = new();

        // The key a held-up start is limited under, beside the players.
        private const int StartNudge = -1;

        // A member's chat lines and pointers share one allowance, a burst and
        // a sustained window as in the match chat: a few pointers in a row
        // go out, a flood does not.
        internal const int ChatBurstCount = 5;
        internal const int ChatSustainedCount = 20;
        internal TimeSpan ChatBurstWindow { get; set; } = TimeSpan.FromSeconds(5);
        internal TimeSpan ChatSustainedWindow { get; set; } = TimeSpan.FromSeconds(30);

        private sealed class ChatAllowance
        {
            public readonly Queue<long> Accepted = new(ChatSustainedCount);
            public bool Warned;
        }

        private readonly Dictionary<int, ChatAllowance> chatLimits = new();

        // The host's own chat line or pointer went over its allowance.
        public event Action? ChatRateLimited;

        // A drawing on the room's map streams a chunk at a time, under its own
        // far larger allowance, as in the match (C3MatchControlServer).
        internal const int DrawBurstCount = 80;
        internal const int DrawSustainedCount = 600;
        internal TimeSpan DrawBurstWindow { get; set; } = TimeSpan.FromSeconds(3);
        internal TimeSpan DrawSustainedWindow { get; set; } = TimeSpan.FromSeconds(60);
        private readonly Dictionary<int, Queue<long>> drawLimits = new();
        // A ping on it counts against the match's ping allowance.
        internal const int PingBurstCount = 6;
        internal const int PingSustainedCount = 20;
        internal TimeSpan PingBurstWindow { get; set; } = TimeSpan.FromSeconds(3);
        internal TimeSpan PingSustainedWindow { get; set; } = TimeSpan.FromSeconds(20);
        private readonly Dictionary<int, Queue<long>> pingLimits = new();

        // A chunk of a drawing or a ping the host's own player sees: its own
        // or its team's.
        public event Action<C3LobbyDraw>? DrawReceived;

        // The host draws on the room's map, or the loading screen's.
        public void Draw(uint strokeId, uint sequence, uint offset, Unity.Mathematics.float2[] points) =>
            Draw(C3LobbyState.HostPlayer, new C3LobbyDraw(C3LobbyState.HostPlayer, 0, strokeId, sequence, offset, points));

        // The host pings a point of the room's map, or the loading screen's.
        public void Ping(Unity.Mathematics.float2 point) =>
            Draw(C3LobbyState.HostPlayer, C3LobbyDraw.PingAt(C3LobbyState.HostPlayer, 0, point));

        // A drawing goes to the drawer's team as its seats stand now, and
        // carries that team, so it stays with it whatever seat anyone takes
        // later. A spectator draws nothing, as in the match; with the map
        // hidden there is nothing to draw on. It touches no room state, so
        // it unreadies nobody. A ping goes the same way, but a pinger with no
        // team pings the whole room, as nobody is its enemy yet.
        private void Draw(int sender, in C3LobbyDraw chunk)
        {
            if (chunk.Ping
                    ? chunk.Points.Length != 1 || !Admit(pingLimits, sender, PingBurstCount, PingBurstWindow, PingSustainedCount,
                        PingSustainedWindow)
                    : !Admit(drawLimits, sender, DrawBurstCount, DrawBurstWindow, DrawSustainedCount, DrawSustainedWindow))
                return;
            C3LobbySnapshot room = state.Snapshot();
            if (room.Map.Preview == C3MapPreview.Hidden || room.Player(sender) is not { } drawer) return;
            C3LobbySeat seat = room.Seats[drawer.Seat];
            Unity.Mathematics.float2[] points = chunk.Points;
            if (!seat.Plays || points.Length == 0 || points.Length > C3PingSend.MaximumChunkPoints ||
                chunk.Offset > C3PingSend.MaximumStrokePoints - points.Length) return;
            var kept = new Unity.Mathematics.float2[points.Length];
            for (int index = 0; index < points.Length; index++)
            {
                if (!C3PingStrokes.Known(points[index])) return;
                kept[index] = Unity.Mathematics.math.saturate(points[index]);
            }
            var shown = new C3LobbyDraw(sender, seat.Team, chunk.StrokeId, chunk.Sequence, chunk.Offset, kept, chunk.Ping);
            byte[] packet = C3LobbyDrawCodec.Packet(shown);
            bool everyone = chunk.Ping && seat.Team == 0;
            foreach (C3LobbyPlayer player in room.Players)
            {
                C3LobbySeat theirs = room.Seats[player.Seat];
                if (player.Id != sender && !everyone && (seat.Team == 0 || !theirs.Plays || theirs.Team != seat.Team)) continue;
                // A joiner by its link; the host's own player, where it has
                // one, here.
                if (peersByPlayer.TryGetValue(player.Id, out uint peer)) Send(peer, packet);
                else if (player.Id == C3LobbyState.HostPlayer) DrawReceived?.Invoke(shown);
            }
        }

        private static bool Admit(Dictionary<int, Queue<long>> limits, int sender, int burstCount, TimeSpan burstWindow,
            int sustainedCount, TimeSpan sustainedWindow)
        {
            long now = Stopwatch.GetTimestamp();
            if (!limits.TryGetValue(sender, out Queue<long> accepted)) limits.Add(sender, accepted = new Queue<long>());
            while (accepted.TryPeek(out long oldest) && now - oldest >= sustainedWindow.TotalSeconds * Stopwatch.Frequency)
                accepted.Dequeue();
            int burst = accepted.Count(at => now - at < burstWindow.TotalSeconds * Stopwatch.Frequency);
            if (burst >= burstCount || accepted.Count >= sustainedCount) return false;
            accepted.Enqueue(now);
            return true;
        }

        // The host points the room at an option and the value it holds.
        public void Point(string option, string choice) =>
            Point(C3LobbyProposal.Pointing(C3LobbyState.HostPlayer, option, choice));

        private void Point(C3LobbyProposal pointer)
        {
            if (AdmitChat(pointer.Sender, C3LobbyPacketKind.Propose)) Relay(pointer);
        }

        // Whether the sender's line fits its allowance. The first line over
        // it tells the sender once, so a held key does not flood its own chat
        // with warnings either.
        private bool AdmitChat(int sender, C3LobbyPacketKind request)
        {
            long now = Stopwatch.GetTimestamp();
            if (!chatLimits.TryGetValue(sender, out ChatAllowance limit))
                chatLimits.Add(sender, limit = new ChatAllowance());
            while (limit.Accepted.TryPeek(out long oldest) &&
                   now - oldest >= ChatSustainedWindow.TotalSeconds * Stopwatch.Frequency)
                limit.Accepted.Dequeue();
            int burst = limit.Accepted.Count(accepted => now - accepted < ChatBurstWindow.TotalSeconds * Stopwatch.Frequency);
            if (burst < ChatBurstCount && limit.Accepted.Count < ChatSustainedCount)
            {
                limit.Accepted.Enqueue(now);
                limit.Warned = false;
                return true;
            }

            if (limit.Warned) return false;
            limit.Warned = true;
            if (sender == C3LobbyState.HostPlayer) ChatRateLimited?.Invoke();
            else if (peersByPlayer.TryGetValue(sender, out uint peer))
                Send(peer, C3LobbyRequestRejectedCodec.Packet(
                    new C3LobbyRequestRejected(request, C3LobbyRequestRejectReason.RateLimited)));
            return false;
        }

        private IReadOnlyList<int> NotReady()
        {
            C3LobbySnapshot room = state.Snapshot();
            return room.Players.Where(player => !player.Ready && room.Seats[player.Seat].Plays)
                .Select(player => player.Id).ToArray();
        }

        // Of the players, those playing and not ready, each at most once an
        // interval per sender; nothing goes out when none is left.
        private void Nudge(int sender, bool start, IReadOnlyList<int> players)
        {
            C3LobbySnapshot room = state.Snapshot();
            long now = Stopwatch.GetTimestamp();
            bool Due(int key) => !nudged.TryGetValue((sender, key), out long last) ||
                                 now - last >= NudgeInterval.TotalSeconds * Stopwatch.Frequency;
            int[] waited = players.Distinct().Where(player => player != sender &&
                room.Player(player) is { Ready: false } waiting && room.Seats[waiting.Seat].Plays &&
                (start || Due(player))).ToArray();
            if (waited.Length == 0 || start && !Due(StartNudge)) return;
            foreach (int player in start ? new[] { StartNudge } : waited) nudged[(sender, player)] = now;
            var nudge = new C3LobbyNudge(sender, start, waited);
            byte[] packet = C3LobbyNudgeCodec.Packet(nudge);
            foreach (uint peer in peersByPlayer.Values) Send(peer, packet);
            NudgeReceived?.Invoke(nudge);
        }

        public void Kick(int player, bool closeSeat = false)
        {
            int? seat = state.Snapshot().Player(player)?.Seat;
            if (!peersByPlayer.Remove(player, out uint peer)) return;
            playersByPeer.Remove(peer);
            // In a hosted room the coordinator already notified and detached
            // the target; relaying another packet would get no_member.
            byte[]? notification = state.Hosted ? null :
                C3LobbyKickCodec.Packet(new C3LobbyKick(C3LobbyKickReason.Kicked));
            Drop(peer, notification);
            state.Leave(player);
            if (closeSeat && seat is { } index) state.SetSeat(index, C3LobbySeatKind.Closed);
        }

        // Asks the coordinator to make a joined player the room's host; the
        // room's HostChanged or HandOverRefused answers. A room continuing a
        // save first sends the player the save, and asks once its copy checks.
        public void HandOver(int player)
        {
            if (!CanHandOver) throw new InvalidOperationException("Only an open online room changes its host.");
            if (!peersByPlayer.TryGetValue(player, out uint peer)) return;
            if (saveFile != null)
            {
                handingTo = player;
                Send(peer, C3LobbySaveOfferCodec.Packet(saveFile.Digest, saveFile.Size));
                return;
            }

            HandOverTo(peer);
        }

        private void HandOverTo(uint peer)
        {
            IC3RoomLink room = (IC3RoomLink)link;
            if (room.TryGetMember(peer, out string member)) room.HandOver(member);
        }

        // Sends every joiner Start with only its own credential, the moment
        // the host starts: everyone loads together. The room freezes; its
        // connections stay open for ServeMatch.
        public void Start(C3LobbyStart start)
        {
            if (started || closed) throw new InvalidOperationException("The room has already started.");
            if (pendingKicks.Count != 0) throw new InvalidOperationException("A pending kick must finish before Start.");
            started = true;
            CancelUpload();
            // Every joiner has the save once it may start: the match outlives
            // the room, and its saves may replace the file.
            ServeSave(null);
            state.Changed -= Broadcast;
            foreach (uint connection in pending.Keys) link.Close(connection, false);
            pending.Clear();
            foreach (KeyValuePair<int, uint> joined in peersByPlayer)
            {
                C3JoinCredential credential = start.Credentials[joined.Key];
                Send(joined.Value, C3LobbyStartCodec.Packet(start.Save is { } save
                    ? new C3LobbyStartMessage(save.Digest, start.Rules, credential)
                    : new C3LobbyStartMessage(start.Setup!, credential)));
            }
        }

        // Tells every started joiner where the match runs.
        public void ServeMatch(string serverAddress, ushort port)
        {
            if (!started || closed) throw new InvalidOperationException("The room has not started.");
            matchServer = C3LobbyMatchServerCodec.Packet(new C3LobbyMatchServer(serverAddress, port));
            foreach (uint peer in peersByPlayer.Values) Send(peer, matchServer);
        }

        private void StopWork()
        {
            Unsubscribe();
            CancelUpload();
            StopSending();
            StopPreviews();
            previewWait.Invalidate();
            if (preview is { } discarded)
                _ = discarded.Done.ContinueWith(task => task.Exception, TaskContinuationOptions.OnlyOnFaulted);
            preview = null;
            foreach (uint peer in addonSent.Keys.ToArray()) StopAddon(peer);
            full?.Dispose();
            full = null;
        }

        // Closes the room if no match server was served: every joiner is
        // told why, a started one too.
        public void Dispose()
        {
            announcer?.Dispose();
            StopWork();
            if (handedOver) return;
            if (!closed)
            {
                byte[] packet = C3LobbyKickCodec.Packet(new C3LobbyKick(C3LobbyKickReason.RoomClosed));
                foreach (uint peer in new List<uint>(peersByPlayer.Values)) Drop(peer, packet);
                Close();
            }

            link.Dispose();
        }

        // An online host leaves its open room instead of closing it: the
        // coordinator promotes a joiner, which goes on hosting it, so nobody
        // is told the room closed. Instead of Dispose; a started room closes
        // as Dispose closes it.
        public void Leave()
        {
            announcer?.Dispose();
            if (started || handedOver)
            {
                Dispose();
                return;
            }

            StopWork();
            if (!closed) Close();
            link.Dispose();
        }

        private void Unsubscribe()
        {
            if (link is not IC3RoomLink room) return;
            room.HostChanged -= OnHostChanged;
            room.JoinedRoom -= OnRejoined;
        }

        // A hosted room's server back in its room (IC3RoomLink.JoinedRoom):
        // what its joiners may have missed while its socket was down goes
        // again, on the next Update, once the members that left meanwhile are
        // gone.
        private void OnRejoined() => rejoined = true;

        private void SendMissed()
        {
            rejoined = false;
            if (closed) return;
            if (!started) Broadcast();
            else if (matchServer != null) foreach (uint peer in peersByPlayer.Values) Send(peer, matchServer);
        }

        // After the link turned into a member's (IC3RoomLink).
        private void OnHostChanged(string host)
        {
            IC3RoomLink room = (IC3RoomLink)link;
            if (closed || started || host == room.You) return;
            string name = state.Snapshot().Host?.Name ?? string.Empty;
            Close();
            handedOver = true;
            Unsubscribe();
            HandedOver?.Invoke(new C3LobbyClient(room, name, state.Password, protocol, state.Install, state.BotTypes)
                { History = History });
        }

        private void Close()
        {
            closed = true;
            state.CancelPresets();
            if (!started) state.Changed -= Broadcast;
            peersByPlayer.Clear();
            playersByPeer.Clear();
            foreach (uint connection in pending.Keys) link.Close(connection, false);
            pending.Clear();
        }

        // Closes a connection, after a final packet if any.
        private void Drop(uint connection, byte[]? final)
        {
            pending.Remove(connection);
            if (final != null) Send(connection, final);
            link.Close(connection, true);
            Left(connection);
        }

        private void Left(uint connection)
        {
            pending.Remove(connection);
            if (!closed && playersByPeer.Remove(connection, out int player))
            {
                peersByPlayer.Remove(player);
                if (senders.Remove(connection, out C3TransferSender? sender)) sender.Stop();
                if (previewSent.Remove(connection, out C3TransferSender? previewing)) previewing?.Stop();
                StopAddon(connection);
                addonAsked.Remove(connection);
                addonSentOnce.RemoveWhere(sent => sent.Peer == connection);
                // Ids are reused: whoever comes next gets its preview anew.
                previewed.Remove(player);
                if (started) JoinerLeft?.Invoke(player);
                else state.Leave(player);
            }
        }

        private void Send(uint connection, byte[] packet) => link.Send(connection, 0, true, packet, packet.Length);

        private void Broadcast()
        {
            if (peersByPlayer.Count == 0)
            {
                FollowPreview(state.PreviewSelection);
                return;
            }
            C3LobbySnapshot snapshot = state.Snapshot();
            FollowPreview((snapshot.PreviewRevision, snapshot.Save == null
                ? C3RoomPreview.Key(C3RoomPreview.Parameters(snapshot)) : null));
            bool sent = true;
            foreach (KeyValuePair<int, uint> joined in peersByPlayer)
                sent &= SendState(joined.Value, snapshot, joined.Key);
            if (sent) ReportStateFailure(state.PresetFailure?.InnerException as C3WireFormatException);
        }

        private void SendCurrentState(uint peer, int player)
        {
            C3LobbySnapshot snapshot = state.Snapshot();
            if (SendState(peer, snapshot, player))
                ReportStateFailure(state.PresetFailure?.InnerException as C3WireFormatException);
        }

        private void ReportStateFailure(Exception? failure)
        {
            if (failure?.Message == stateSendFailure) return;
            stateSendFailure = failure?.Message;
            if (failure != null) Debug.LogWarning($"C3 lobby cannot publish the full room state: {failure.Message}");
        }

        // The options go to a joiner only when they are not the ones it got
        // last (C3LobbyState keeps them while nothing they depend on changes).
        // The preview revision in every state supersedes a joiner's preview.
        private bool SendState(uint peer, C3LobbySnapshot snapshot, int player)
        {
            bool withOptions = !sentOptions.TryGetValue(player, out C3RoomOptions? sent) || sent != snapshot.Options;
            byte[] packet;
            try { packet = C3LobbyStateCodec.Packet(new C3LobbyStateMessage(snapshot, player, withOptions)); }
            catch (Exception exception) when (exception is C3WireFormatException or ArgumentException or OverflowException)
            {
                ReportStateFailure(exception);
                return false;
            }
            if (link.Send(peer, 0, true, packet, packet.Length)) sentOptions[player] = snapshot.Options;
            return true;
        }

        // A save's country seat sees as its country; any other as a spectator.
        // Terrain only shows no objects.
        private (uint Slot, bool Objects) PreviewKey(int seat) => (state.Snapshot().SaveSlot(seat),
            state.Map.Preview == C3MapPreview.Full);

        // Each joiner whose seat changed gets what it sees now, after the
        // state that seated it.
        private void SendPreviews()
        {
            if (sample == null || state.Save == null || state.Map.Preview == C3MapPreview.Hidden || started)
            {
                previewed.Clear();
                return;
            }

            C3LobbySnapshot snapshot = state.Snapshot();
            foreach (KeyValuePair<int, uint> joined in peersByPlayer)
            {
                if (snapshot.Player(joined.Key) is not { } player) continue;
                (uint Slot, bool Objects) key = PreviewKey(player.Seat);
                if (previewed.TryGetValue(joined.Key, out var shown) && shown == key) continue;
                Send(joined.Value, Seen(key)!.Value.Packet);
                previewed[joined.Key] = key;
            }
        }

        private void Chat(int sender, string text)
        {
            if (string.IsNullOrWhiteSpace(text) || !AdmitChat(sender, C3LobbyPacketKind.Chat)) return;
            PublishChat(sender, state.Snapshot().Player(sender)?.Name ?? string.Empty, text);
        }

        private void PublishChat(int sender, string name, string text)
        {
            C3LobbyChat chat = new(sender, C3WireText.Clip(text.Trim(), C3LobbyProtocol.MaximumChatBytes), name,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            History.Add(chat);
            byte[] packet = C3LobbyChatCodec.Packet(chat);
            foreach (uint peer in peersByPlayer.Values) Send(peer, packet);
            ChatReceived?.Invoke(chat);
        }

        private sealed class MalformedRequest : Exception
        {
            public MalformedRequest(string message) : base(message) { }
            public MalformedRequest(C3WireFormatException inner) : base(inner.Message, inner) { }
        }

        private static T Read<T>(ref C3WireReader reader, C3WireUnmarshaller<T> decode)
        {
            try { return decode(ref reader); }
            catch (C3WireFormatException exception) { throw new MalformedRequest(exception); }
        }

        private void Receive(uint peer, ReadOnlySpan<byte> packet)
        {
            C3WireReader reader;
            C3LobbyPacketKind kind;
            try { kind = C3LobbyProtocol.ReadHeader(packet, out reader); }
            catch (C3WireFormatException exception) { throw new MalformedRequest(exception); }
            // The coordinator relays to whoever hosts on arrival: a promoted
            // host gets what its joiners sent the old host before their Hello.
            if (kind != C3LobbyPacketKind.Hello && pending.ContainsKey(peer) && Central) return;
            if (pending.Remove(peer))
            {
                if (kind != C3LobbyPacketKind.Hello) throw new MalformedRequest("The joiner did not say Hello.");
                // Every Hello names its protocol first. A strict build plays no
                // other; the others warn and let it in.
                int joining = Read(ref reader, static (ref C3WireReader body) => C3LobbyHelloCodec.ReadProtocol(body));
                if (joining != protocol)
                {
                    Debug.LogWarning($"C3 lobby: a joiner on protocol {joining} enters this room on protocol {protocol}.");
                    if (C3JoinCheck.Refuses(joining, protocol, StrictProtocol))
                    {
                        Drop(peer, C3LobbyRejectedCodec.Packet(new C3LobbyRejected(C3LobbyRejectReason.BuildMismatch)));
                        return;
                    }
                }

                C3LobbyHello hello = Read(ref reader, C3LobbyHelloCodec.Unmarshal);
                if (state.Join(hello.Name, hello.Password, out int player) is { } refusal)
                {
                    Drop(peer, C3LobbyRejectedCodec.Packet(new C3LobbyRejected(refusal)));
                }
                else
                {
                    peersByPlayer.Add(player, peer);
                    previewed.Remove(player);
                    playersByPeer.Add(peer, player);
                    // Join broadcast before the peer was known; this one is its first state.
                    sentOptions.Remove(player);
                    SendCurrentState(peer, player);
                    Send(peer, C3LobbyChatHistoryCodec.Packet(ChatHistory));
                    if (!string.IsNullOrWhiteSpace(Motd)) Send(peer, C3LobbyMotdCodec.Packet(Motd));
                }

                return;
            }

            if (!playersByPeer.TryGetValue(peer, out int id)) return;
            // A joiner whose host the coordinator room waited for says Hello
            // again once the host is back (IC3RoomLink): it is in.
            if (kind == C3LobbyPacketKind.Hello && Central)
            {
                if (!started)
                {
                    sentOptions.Remove(id);
                    SendCurrentState(peer, id);
                    Send(peer, C3LobbyChatHistoryCodec.Packet(ChatHistory));
                }
                return;
            }

            if (started)
            {
                // The loading screen's map takes drawings until the match
                // starts.
                if (kind == C3LobbyPacketKind.Draw)
                {
                    Draw(id, Read(ref reader, C3LobbyDrawCodec.Unmarshal));
                    return;
                }
                if (kind != C3LobbyPacketKind.LoadProgress) return;
                long progress = Read(ref reader, C3LobbyLoadProgressCodec.Unmarshal).Progress;
                if (progressByPlayer.TryGetValue(id, out long last) && progress <= last) return;
                progressByPlayer[id] = progress;
                JoinerProgressed?.Invoke(id, progress);
                return;
            }

            C3LobbyRequestRejectReason? rejected = kind switch
            {
                C3LobbyPacketKind.SetSpectator => state.SetSpectator(id,
                    Read(ref reader, C3LobbySetSpectatorCodec.Unmarshal).Spectating),
                C3LobbyPacketKind.SetReady => SetReady(id, Read(ref reader, C3LobbySetReadyCodec.Unmarshal)),
                C3LobbyPacketKind.SetNation => SetNation(id, Read(ref reader, C3LobbySetNationCodec.Unmarshal).Nation),
                C3LobbyPacketKind.SetColour => state.SetOwnColour(id, Read(ref reader, C3LobbySetColourCodec.Unmarshal).Colour),
                C3LobbyPacketKind.SetTeam => state.SetOwnTeam(id, Read(ref reader, C3LobbySetTeamCodec.Unmarshal).Team),
                C3LobbyPacketKind.Chat => Chat(id, ref reader),
                C3LobbyPacketKind.Draw => DrawRequest(id, ref reader),
                C3LobbyPacketKind.Propose => Propose(id, ref reader),
                C3LobbyPacketKind.Nudge => Nudged(id, ref reader),
                C3LobbyPacketKind.ControlSeat or C3LobbyPacketKind.ControlNation or C3LobbyPacketKind.ControlTeam
                    or C3LobbyPacketKind.ControlColour => ControlSeat(id, kind, ref reader),
                C3LobbyPacketKind.ControlSettings => ControlSettings(id, ref reader),
                C3LobbyPacketKind.ControlAddons => ControlAddons(id, ref reader),
                C3LobbyPacketKind.ControlAssignments => ControlAssignments(id, ref reader),
                C3LobbyPacketKind.ControlStart => ControlStart(id, ref reader),
                C3LobbyPacketKind.ControlKick => ControlKick(id, ref reader),
                C3LobbyPacketKind.ControlAssign => ControlAssign(id, ref reader),
                C3LobbyPacketKind.TakeSeat => state.TakeSeat(id, Read(ref reader, C3LobbyTakeSeatCodec.Unmarshal)),
                C3LobbyPacketKind.SetDownload => SetDownload(id, ref reader),
                C3LobbyPacketKind.SaveWanted => SaveWanted(peer, ref reader),
                C3LobbyPacketKind.AddonWanted => AddonWanted(peer, ref reader),
                C3LobbyPacketKind.SaveReceived => SaveReceived(id, peer, ref reader),
                C3LobbyPacketKind.ControlSave => ControlSave(id, peer, ref reader),
                _ => throw new MalformedRequest($"A joiner sent {kind}.")
            };
            if (rejected is { } reason)
            {
                Send(peer, C3LobbyRequestRejectedCodec.Packet(new C3LobbyRequestRejected(kind, reason)));
            }
        }

        private C3LobbyRequestRejectReason? SetDownload(int id, ref C3WireReader reader)
        {
            (C3LobbyDownload kind, int percent) = Read(ref reader, C3LobbySetDownloadCodec.Unmarshal);
            state.SetDownload(id, kind, percent);
            return null;
        }

        // A joiner's proposal goes to everyone under its own id; the state is
        // untouched until the host changes it by hand.
        private C3LobbyRequestRejectReason? Propose(int id, ref C3WireReader reader)
        {
            C3LobbyProposal proposal = Read(ref reader, C3LobbyProposalCodec.Unmarshal).From(id);
            // Only the server proposes an addon, for an ask it holds (AddonWanted).
            if (proposal.Setting == C3LobbySetting.Addon) throw new MalformedRequest("A joiner proposed an addon.");
            if (proposal.Setting == C3LobbySetting.Point) Point(proposal);
            // A whole restrictions or pool goes to every member: the chat's
            // allowance holds it, as it does a pointer.
            else if (proposal.Setting is C3LobbySetting.Content or C3LobbySetting.NationPool)
            {
                // A save fixes both.
                if (state.Save != null) return C3LobbyRequestRejectReason.FixedBySave;
                if (AdmitChat(proposal.Sender, C3LobbyPacketKind.Propose)) Relay(proposal);
            }
            else Relay(proposal);
            return null;
        }

        // A member's start goes through ControlStart, which says who holds it up.
        private C3LobbyRequestRejectReason? Nudged(int id, ref C3WireReader reader)
        {
            C3LobbyNudge nudge = Read(ref reader, C3LobbyNudgeCodec.Unmarshal);
            if (nudge.Start) throw new MalformedRequest("A joiner sent a held-up start.");
            Nudge(id, false, nudge.Players);
            return null;
        }

        private void Relay(C3LobbyProposal proposal)
        {
            byte[] packet = C3LobbyProposalCodec.Packet(proposal);
            foreach (uint joined in peersByPlayer.Values) Send(joined, packet);
            ProposalReceived?.Invoke(proposal);
        }

        private static bool Playable(C3LobbyState state, C3Nation? nation) =>
            nation is not { } requested || state.Nations.Contains(requested);

        private C3LobbyRequestRejectReason? SetNation(int id, C3Nation? nation)
        {
            if (!Playable(state, nation)) throw new MalformedRequest("The nation is unknown.");
            return state.SetNation(id, nation);
        }

        // A hosted room's controller changes a seat as a host does by hand.
        private C3LobbyRequestRejectReason? ControlSeat(int id, C3LobbyPacketKind kind, ref C3WireReader reader)
        {
            C3LobbyControlSeat control = Read(ref reader, C3LobbyControlSeatCodec.Unmarshal);
            if (!state.Controls(id)) return C3LobbyRequestRejectReason.NotController;
            if (InvalidControl(state, kind, control) is { } reason) throw new MalformedRequest(reason);
            return ApplySeatControl(state, kind, control);
        }

        // What a controller's seat packet changes; a value the room cannot
        // hold is a malformed packet. A bot type the room does not offer is
        // refused: the controller may have turned its addon off meanwhile.
        internal static C3LobbyRequestRejectReason? ApplyControl(C3LobbyState state, C3LobbyPacketKind kind,
            C3LobbyControlSeat control)
        {
            if (InvalidControl(state, kind, control) is { } reason) throw new C3WireFormatException(reason);
            return ApplySeatControl(state, kind, control);
        }

        private static string? InvalidControl(C3LobbyState state, C3LobbyPacketKind kind, C3LobbyControlSeat control)
        {
            var seatKind = (C3LobbySeatKind)control.Value;
            return kind switch
            {
                C3LobbyPacketKind.ControlSeat when !Enum.IsDefined(typeof(C3LobbySeatKind), seatKind) ||
                    (seatKind == C3LobbySeatKind.Ai) != (control.Bot != null) => "The seat kind is invalid.",
                C3LobbyPacketKind.ControlNation when !Playable(state, control.Nation) => "The nation is unknown.",
                C3LobbyPacketKind.ControlTeam when control.Value > C3LobbySeat.MaximumTeam => "The team is out of range.",
                C3LobbyPacketKind.ControlColour when control.Value >= C3LobbyState.Colours => "The colour is out of range.",
                _ => null
            };
        }

        private static C3LobbyRequestRejectReason? ApplySeatControl(C3LobbyState state, C3LobbyPacketKind kind,
            C3LobbyControlSeat control) => kind switch
        {
            C3LobbyPacketKind.ControlSeat when control.Bot is { } bot && state.BotType(bot) == null =>
                C3LobbyRequestRejectReason.OptionUnavailable,
            C3LobbyPacketKind.ControlSeat => state.SetSeat(control.Seat, (C3LobbySeatKind)control.Value, control.Bot),
            C3LobbyPacketKind.ControlNation => state.SetSeatNation(control.Seat, control.Nation),
            C3LobbyPacketKind.ControlTeam => state.SetSeatTeam(control.Seat, control.Value),
            _ => state.SetColour(control.Seat, control.Value)
        };

        // A hosted room's controller gives a save's country to a room player.
        private C3LobbyRequestRejectReason? ControlAssign(int id, ref C3WireReader reader)
        {
            (int seat, int player) = Read(ref reader, C3LobbyControlAssignCodec.Unmarshal);
            if (!state.Controls(id)) return C3LobbyRequestRejectReason.NotController;
            // The player may have left since the controller saw it.
            if (state.Snapshot().Player(player) == null) return C3LobbyRequestRejectReason.SeatUnavailable;
            return state.AssignCountry(seat, player);
        }

        private C3LobbyRequestRejectReason? ControlKick(int id, ref C3WireReader reader)
        {
            C3LobbyControlKick request = Read(ref reader, C3LobbyControlKickCodec.Unmarshal);
            if (!state.Controls(id)) return C3LobbyRequestRejectReason.NotController;
            if (starting) return C3LobbyRequestRejectReason.CannotKick;
            if (link is not IC3RoomLink room || !state.Hosted ||
                !peersByPlayer.TryGetValue(id, out uint requester) ||
                !room.TryGetMember(requester, out string controller) || room.Controller != controller)
                return C3LobbyRequestRejectReason.NotController;
            if (request.Player == id || !peersByPlayer.TryGetValue(request.Player, out uint target) ||
                !room.TryGetMember(target, out string member)) return C3LobbyRequestRejectReason.CannotKick;
            if (!pendingKicks.Add(request.Player)) return C3LobbyRequestRejectReason.CannotKick;
            room.Kick(member, controller, refusal =>
            {
                pendingKicks.Remove(request.Player);
                if (closed) return;
                if (refusal == null)
                {
                    if (starting || started)
                        throw new InvalidOperationException("A successful kick must finish before Start is requested.");
                    if (peersByPlayer.TryGetValue(request.Player, out uint current) && current == target)
                        Kick(request.Player, request.CloseSeat);
                }
                else if (peersByPlayer.TryGetValue(id, out uint peer) && peer == requester)
                    Send(peer, C3LobbyRequestRejectedCodec.Packet(new C3LobbyRequestRejected(
                        C3LobbyPacketKind.ControlKick, C3LobbyRequestRejectReason.CannotKick)));
            });
            return null;
        }

        private C3LobbyRequestRejectReason? ControlSettings(int id, ref C3WireReader reader)
        {
            C3LobbyControlSettings control = Read(ref reader, C3LobbyControlSettingsCodec.Unmarshal);
            if (!state.Controls(id)) return C3LobbyRequestRejectReason.NotController;
            return state.SetSettings(state.GameName, control.Map, control.Rules);
        }

        private C3LobbyRequestRejectReason? ControlAddons(int id, ref C3WireReader reader) =>
            state.SetAddons(id, Read(ref reader, C3LobbyControlAddonsCodec.Unmarshal));

        private C3LobbyRequestRejectReason? ControlAssignments(int id, ref C3WireReader reader)
        {
            int[] assignments = Read(ref reader, static (ref C3WireReader body) =>
                body.ReadComplete(C3LobbyAssignmentsCodec.Unmarshal));
            return state.SetAssignments(id, assignments);
        }

        private C3LobbyRequestRejectReason? ControlStart(int id, ref C3WireReader reader)
        {
            // The controller's own addons: its Start is its ready.
            byte[]? addons = Read(ref reader, static (ref C3WireReader body) =>
                body.ReadComplete(static (ref C3WireReader payload) =>
                    payload.ReadBoolean() ? payload.ReadBytes(C3RoomAddon.HeldBytes) : null));
            if (!state.Controls(id)) return C3LobbyRequestRejectReason.NotController;
            if (!state.HoldsAddons(addons)) return C3LobbyRequestRejectReason.MissingAddon;
            if (starting || state.StartBlock != C3LobbyStartBlock.None || pendingKicks.Count != 0)
            {
                // The room's chat says who holds the start up.
                if (!starting && state.StartBlock == C3LobbyStartBlock.NotReady) Nudge(id, true, NotReady());
                return C3LobbyRequestRejectReason.CannotStart;
            }
            starting = true;
            StartRequested?.Invoke();
            return null;
        }

        private C3LobbyRequestRejectReason? SetReady(int id, in C3LobbySetReady request) =>
            state.SetReady(id, request.Ready, request.SaveDigest, request.Fully, request.Addons);

        // The save goes only to the player a hand-over waits on, whole on
        // the save lane; anything else is stale and dropped.
        private C3LobbyRequestRejectReason? SaveWanted(uint peer, ref C3WireReader reader)
        {
            (byte[] digest, uint transfer) = Read(ref reader, C3LobbySaveWantedCodec.Unmarshal);
            if (senders.Remove(peer, out C3TransferSender? earlier)) earlier.Stop();
            if (full != null && saveFile is { } save && digest.AsSpan().SequenceEqual(save.Digest) &&
                     peersByPlayer.TryGetValue(handingTo, out uint target) && target == peer)
                senders[peer] = C3TransferSender.OnLink(link, peer, C3SaveLane.Lane, transfer, C3TransferKind.Save, full,
                    save.Size);
            return null;
        }

        // A joiner lacks one of the room's addons in the version this server
        // holds: as the room shares addons (C3AddonSharing), its folder goes
        // packed on the save lane, as a save does, within a match file's
        // size limit, at once or once the host sends it (AnswerAddon).
        private C3LobbyRequestRejectReason? AddonWanted(uint peer, ref C3WireReader reader)
        {
            (string id, string version, uint transfer) = Read(ref reader, C3LobbyAddonWantedCodec.Unmarshal);
            StopAddon(peer);
            addonAsked.Remove(peer);
            if (Shared(id, version) == null) return C3LobbyRequestRejectReason.AddonUnavailable;
            switch (state.AddonSharing)
            {
                case C3AddonSharing.Off:
                    return C3LobbyRequestRejectReason.AddonNotShared;
                case C3AddonSharing.Request when !addonSentOnce.Contains((peer, id, version)):
                    if (!playersByPeer.TryGetValue(peer, out int player)) return null;
                    addonAsked[peer] = (id, version, transfer);
                    // The room's chat carries the ask, as a change request,
                    // and the host answers it there (AnswerAddon).
                    Relay(C3LobbyProposal.ForAddon(player, id, version));
                    return null;
                default:
                    ServeAddon(peer, id, version, transfer);
                    return null;
            }
        }

        // The host's answer to a joiner's ask (an Addon proposal): send sends
        // it, otherwise the joiner is told the host refused. An ask the
        // joiner gave up, or a player who left, is answered by nothing.
        public void AnswerAddon(int player, string id, string version, bool send)
        {
            if (!peersByPlayer.TryGetValue(player, out uint peer) || !addonAsked.TryGetValue(peer, out var asked) ||
                asked.Id != id || asked.Version != version) return;
            addonAsked.Remove(peer);
            if (send && Shared(id, version) != null)
            {
                addonSentOnce.Add((peer, id, version));
                ServeAddon(peer, id, version, asked.Transfer);
            }
            else
                Send(peer, C3LobbyRequestRejectedCodec.Packet(new C3LobbyRequestRejected(C3LobbyPacketKind.AddonWanted,
                    send ? C3LobbyRequestRejectReason.AddonUnavailable : C3LobbyRequestRejectReason.AddonRefused)));
        }

        // The room's common addon in this version as this server holds it, or null.
        private C3Addon? Shared(string id, string version) =>
            state.Snapshot().Addons.Any(addon => addon.Compared && addon.Id == id && addon.Version == version &&
                addon.Version.Length != 0) &&
            state.Install.Addons.Find(id) is { Refused: null, Manifest: { Common: true } } held && held.Manifest.Version == version
                ? held
                : null;

        // Packing runs off the main thread, once per version.
        private void ServeAddon(uint peer, string id, string version, uint transfer)
        {
            C3Addon held = Shared(id, version)!;
            if (!packed.TryGetValue((id, version), out Task<string>? packing))
            {
                string zip = Path.Combine(state.Install.Config.Paths.UserData.Working, $"addon-{Guid.NewGuid():N}.zip");
                packed[(id, version)] = packing = Task.Run(() =>
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(zip)!);
                    C3AddonNeeds.Pack(held, zip);
                    return zip;
                });
            }

            addonSent[peer] = (packing, transfer, null, null);
        }

        // Starts each packed addon on its way and moves the ones going.
        private void SendAddons()
        {
            foreach (uint peer in addonSent.Keys.ToArray())
            {
                var (packing, transfer, file, sender) = addonSent[peer];
                try
                {
                    if (sender == null)
                    {
                        if (!packing.IsCompleted) continue;
                        string zip = packing.Result;
                        file = new FileStream(zip, FileMode.Open, FileAccess.Read, FileShare.Read);
                        if (file.Length > C3MatchFiles.MaximumTransferBytes)
                            throw new IOException($"{zip} is larger than a match file may be.");
                        sender = C3TransferSender.OnLink(link, peer, C3SaveLane.Lane, transfer, C3TransferKind.Addon, file,
                            file.Length);
                        addonSent[peer] = (packing, transfer, file, sender);
                    }

                    sender.Update();
                    if (sender.Delivered) StopAddon(peer);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or AggregateException)
                {
                    Debug.LogError($"C3 lobby cannot send a room addon: {exception.Message}");
                    file?.Dispose();
                    StopAddon(peer);
                    Send(peer, C3LobbyRequestRejectedCodec.Packet(new C3LobbyRequestRejected(C3LobbyPacketKind.AddonWanted,
                        C3LobbyRequestRejectReason.AddonUnavailable)));
                }
            }
        }

        private void StopAddon(uint peer)
        {
            if (!addonSent.Remove(peer, out var going)) return;
            going.Sender?.Stop();
            going.File?.Dispose();
        }

        // A hosted room's controller picks what the room continues. A save it
        // sends is asked for, as a joiner asks for the room's.
        private C3LobbyRequestRejectReason? ControlSave(int id, uint peer, ref C3WireReader reader)
        {
            C3LobbyControlSave pick = Read(ref reader, C3LobbyControlSaveCodec.Unmarshal);
            if (!state.Hosted || !state.Controls(id)) return C3LobbyRequestRejectReason.NotController;
            if (starting) return C3LobbyRequestRejectReason.CannotStart;
            CancelUpload();
            state.SetSavePending(false);
            if (pick.Digest is { } digest)
            {
                if (pick.Size > C3MatchFiles.MaximumTransferBytes) return C3LobbyRequestRejectReason.SaveTooLarge;
                uploader = peer;
                uploadTick = pick.Tick;
                // A transfer id of its own: what is left of an earlier pick
                // on the save lane is ignored.
                upload = C3MatchFiles.SaveReceiver(state.Install.Config.Paths.UserData.Working, asks: 1,
                    (message, length) => link.Send(peer, C3SaveLane.Lane, true, message, length));
                upload.Want(transfer => Send(peer, C3LobbySaveWantedCodec.Packet(digest, transfer)), pick.Size);
                // The room does not start until the server continues it or gives it up.
                state.SetSavePending(true);
            }
            else if (pick.RoomMatch is { } name)
            {
                state.SetSavePending(true);
                RoomMatchPicked?.Invoke(name, pick.Tick);
            }
            else SaveSent?.Invoke(null, null);
            return null;
        }

        // The player the room is handed to holds the save: the hand-over goes on.
        private C3LobbyRequestRejectReason? SaveReceived(int id, uint peer, ref C3WireReader reader)
        {
            byte[] digest = Read(ref reader, C3LobbySaveOfferCodec.UnmarshalReceived);
            if (id != handingTo || saveFile == null || !digest.AsSpan().SequenceEqual(saveFile.Digest) || !CanHandOver)
                return null;
            handingTo = -1;
            HandOverTo(peer);
            return null;
        }

        private C3LobbyRequestRejectReason? DrawRequest(int id, ref C3WireReader reader)
        {
            Draw(id, Read(ref reader, C3LobbyDrawCodec.Unmarshal));
            return null;
        }

        private C3LobbyRequestRejectReason? Chat(int id, ref C3WireReader reader)
        {
            C3LobbyChat line = Read(ref reader, C3LobbyChatCodec.Unmarshal);
            if (line.Sender == C3LobbyChat.ServerSender)
                throw new MalformedRequest("A joiner sent a server chat line.");
            Chat(id, line.Text);
            return null;
        }
    }
}
