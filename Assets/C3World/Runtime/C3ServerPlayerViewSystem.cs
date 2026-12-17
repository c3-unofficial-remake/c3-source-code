// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using C3Gameplay;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace C3World
{
    // The network boundary for private reports. Nothing here sends to peers.
    // Runs between ticks, including while paused, so saves capture the latest camera.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(InitializationSystemGroup))]
    [UpdateAfter(typeof(C3NetworkTransportSystem))]
    public partial class C3ServerPlayerViewSystem : SystemBase, IC3SnapshotSection
    {
        private EntityQuery packets;
        private EntityQuery clock;
        private C3MatchPlayersServer? players;
        private readonly Dictionary<int, C3RecordedPlayerView> tracks = new();
        private ulong receivedThrough;
        // Reports each player may still send now; refills at ReportsPerSecond,
        // so a hostile client cannot flood the recording.
        private const double ReportsPerSecond = 30;
        private readonly Dictionary<int, (double Time, double Left)> budgets = new();
        internal Func<double> Clock { get; set; } = () => UnityEngine.Time.realtimeSinceStartupAsDouble;
        private C3AuthorityCommandReceiverSystem receiver = null!;
        private C3NetworkOutboxSystem outbox = null!;
        internal event Action<C3PlayerViewSample>? Reported;
        internal void Configure(C3MatchPlayersServer matchPlayers)
        {
            players = matchPlayers;
            receiver = World.GetExistingSystemManaged<C3AuthorityCommandReceiverSystem>();
            receiver.CommandReported += RecordCommand;
        }
        public IReadOnlyDictionary<int, C3RecordedPlayerView> Tracks => tracks;
        // The match's recent chat, resent on join: each reader's last
        // ChatBacklogLines lines it may read.
        public const int ChatBacklogLines = 32;
        // Every reader's whole backlog: each roster seat and the observers.
        private const int MaximumChatLines = ChatBacklogLines * (C3RosterCodec.MaximumPlayers + 1);
        private readonly List<C3Chat> chat = new();
        public IReadOnlyList<C3Chat> Chat => chat;

        // Keeps every line some reader still has among its last
        // ChatBacklogLines, so one team's lines never push the public ones
        // or another team's out of a rejoining player's backlog.
        internal void RecordChat(C3Chat line, int readers, Func<int, C3Chat, bool> reads)
        {
            chat.Add(line);
            var kept = new int[readers];
            for (int index = chat.Count - 1; index >= 0; index--)
            {
                bool needed = false;
                for (int reader = 0; reader < readers; reader++)
                    if (reads(reader, chat[index]) && kept[reader]++ < ChatBacklogLines) needed = true;
                if (!needed) chat.RemoveAt(index);
            }
        }

        // A continued match seats its players anew, by its own roster order:
        // a restored line goes to the seat writerOf names from its writer's
        // saved countries, or is dropped, so a team's line never reaches a
        // seat that took over another team's index.
        internal void SeatChat(IReadOnlyList<C3ControlSet> saved, Func<C3ControlSet, bool, int?> writerOf)
        {
            for (int index = chat.Count - 1; index >= 0; index--)
            {
                C3Chat line = chat[index];
                if (line.Player < saved.Count && writerOf(saved[line.Player], line.AlliesOnly) is int seat)
                    chat[index] = new C3Chat(seat, line.Text, line.AlliesOnly);
                else
                    chat.RemoveAt(index);
            }
        }

        // A match's chat and per-player view state do not belong to a map
        // opened or restored in the editor.
        internal void ClearForEditing()
        {
            chat.Clear();
            tracks.Clear();
        }
        public string SnapshotSection => "player-cameras";

        protected override void OnCreate()
        {
            packets = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3InboundNetworkPacket, C3NetworkByte>().Build(this);
            clock = GetEntityQuery(typeof(C3SimulationClock));
            outbox = C3NetworkOutbox.Of(World);
            outbox.PeerEnqueued += RecordNotice;
        }

        protected override void OnUpdate() => ConsumeReceived();
        protected override void OnDestroy()
        {
            if (receiver != null) receiver.CommandReported -= RecordCommand;
            outbox.PeerEnqueued -= RecordNotice;
        }

        private void RecordCommand(Entity connection, C3NetworkPacketKind kind, byte[] payload)
        {
            if (!EntityManager.HasComponent<C3NetworkConnection>(connection)) return;
            int peer = EntityManager.GetComponentData<C3NetworkConnection>(connection).PeerId;
            if (players == null || !players.TryGetPlayer(peer, out int player)) return;
            C3PlayerViewSample sample = C3PlayerViewSample.Empty;
            sample.Fields = C3PlayerViewFields.Command;
            sample.CommandKind = kind switch
            {
                C3NetworkPacketKind.MoveFormationCommand => C3PlayerCommandKind.Move,
                C3NetworkPacketKind.AttackEntitiesCommand => C3PlayerCommandKind.Attack,
                C3NetworkPacketKind.GatherEntitiesCommand => C3PlayerCommandKind.Gather,
                C3NetworkPacketKind.CombatEntitiesCommand => C3PlayerCommandKind.Combat,
                C3NetworkPacketKind.DeleteEntitiesCommand => C3PlayerCommandKind.Delete,
                C3NetworkPacketKind.CreateSquadCommand => C3PlayerCommandKind.CreateSquad,
                C3NetworkPacketKind.ConstructBuildingCommand => C3PlayerCommandKind.Construct,
                C3NetworkPacketKind.CancelConstructionCommand => C3PlayerCommandKind.CancelConstruction,
                C3NetworkPacketKind.ProductionCommand => C3PlayerCommandKind.Production,
                C3NetworkPacketKind.ResearchCommand => C3PlayerCommandKind.Research,
                C3NetworkPacketKind.MarketTradeCommand => C3PlayerCommandKind.MarketTrade,
                C3NetworkPacketKind.ResourceTransferCommand => C3PlayerCommandKind.ResourceTransfer,
                _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a recorded command.")
            };
            sample.Command = payload;
            Accept(player, sample);
        }

        // A notice the authority sends one peer, kept on that player's track.
        private void RecordNotice(EntityManager entityManager, C3NetworkPacketKind kind, int peer, NativeArray<byte> payload)
        {
            if (C3PlayerViewSample.NoticeOf(kind) is not { } notice || players == null ||
                !players.TryGetPlayer(peer, out int player) ||
                payload.Length > C3NetworkBatch.MessagePacketBytes) return;
            C3PlayerViewSample sample = C3PlayerViewSample.Empty;
            sample.Fields = C3PlayerViewFields.Notice;
            sample.NoticeKind = notice;
            sample.Notice = payload.ToArray();
            Accept(player, sample);
        }

        private void Accept(int player, C3PlayerViewSample sample)
        {
            sample.Player = (uint)player;
            sample.Tick = clock.GetSingleton<C3SimulationClock>().Tick;
            C3PlayerViewCodec.Apply(tracks, sample);
            Reported?.Invoke(sample);
            if (players is { HasConnectedSpectator: true })
                players.SendToSpectators(LivePlayerViewPacket(sample));
        }

        internal void SendTracksTo(int peerId)
        {
            C3NetworkTransportSystem transport = World.GetExistingSystemManaged<C3NetworkTransportSystem>();
            foreach ((int player, C3RecordedPlayerView track) in tracks)
                foreach (C3PlayerViewSample sample in track.Checkpoint(player))
                    transport.SendOutOfBand(peerId, LivePlayerViewPacket(sample));
        }

        private static byte[] LivePlayerViewPacket(in C3PlayerViewSample sample) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.LivePlayerView, sample,
            static (in C3PlayerViewSample value, ref C3WireWriter writer) => value.Marshal(ref writer), 128);

        // A save request may arrive inside the transport's poll, before this
        // system's scheduled update. Consume already received reports first.
        internal void ConsumeReceived()
        {
            if (players == null) return;
            using NativeArray<C3OrderedNetworkPacket> ordered = C3NetworkPacketOrdering.Inbound(packets, Allocator.Temp);
            foreach (C3OrderedNetworkPacket packet in ordered)
            {
                C3InboundNetworkPacket envelope = EntityManager.GetComponentData<C3InboundNetworkPacket>(packet.Entity);
                if (envelope.Sequence <= receivedThrough) continue;
                receivedThrough = envelope.Sequence;
                if (envelope.Kind is not (C3NetworkPacketKind.CameraView or C3NetworkPacketKind.PlayerViewReport) ||
                    !EntityManager.HasComponent<C3NetworkConnection>(envelope.SourceConnection)) continue;
                int peer = EntityManager.GetComponentData<C3NetworkConnection>(envelope.SourceConnection).PeerId;
                // Resolve identity from the current credential binding, never from client bytes.
                if (!players.TryGetPlayer(peer, out int player) ||
                    !EntityManager.HasComponent<C3ConnectionPlayer>(envelope.SourceConnection)) continue;
                try
                {
                    C3WireReader reader = new(EntityManager.GetBuffer<C3NetworkByte>(packet.Entity));
                    C3PlayerViewSample sample;
                    if (envelope.Kind == C3NetworkPacketKind.CameraView)
                    {
                        C3CameraView.Unmarshal(ref reader);
                        if (reader.RemainingBytes == 0) continue;
                        sample = C3PlayerViewSample.Empty;
                        sample.Fields = C3PlayerViewFields.Camera;
                        sample.Camera = C3PlayerCamera.Read(ref reader);
                    }
                    else
                    {
                        // Only the authority adds cameras, commands and notices:
                        // refused unread, as is a report over the player's budget.
                        C3WireReader peek = reader;
                        if (peek.ReadVarUInt32() != 0 || peek.ReadVarUInt64() != 0 ||
                            ((C3PlayerViewFields)peek.ReadVarUInt32() & (C3PlayerViewFields.Camera |
                                C3PlayerViewFields.Command | C3PlayerViewFields.Notice)) != 0 || !Spend(player)) continue;
                        sample = C3PlayerViewSample.Unmarshal(ref reader);
                        RetainOwnedSelection(envelope.SourceConnection, ref sample);
                    }
                    reader.EnsureComplete();
                    Accept(player, sample);
                }
                catch (C3WireFormatException exception)
                {
                    // A malformed report leaves the previous private state intact.
                    UnityEngine.Debug.LogWarning($"Player view report from player {player} refused: {exception.Message}");
                }
            }
        }

        private bool Spend(int player)
        {
            double now = Clock();
            double left = budgets.TryGetValue(player, out var budget)
                ? Math.Min(ReportsPerSecond, budget.Left + (now - budget.Time) * ReportsPerSecond)
                : ReportsPerSecond;
            if (left < 1) return false;
            budgets[player] = (now, left - 1);
            return true;
        }

        private void RetainOwnedSelection(Entity connection, ref C3PlayerViewSample sample)
        {
            C3ControlSet controls = EntityManager.GetComponentData<C3ConnectionPlayer>(connection).Controls;
            C3AuthorityCommandExecutionSystem execution = World.GetExistingSystemManaged<C3AuthorityCommandExecutionSystem>();
            bool Retained(ulong id) => execution.TryGetIndexedEntity(id, out Entity entity) && (controls.IsEmpty ||
                EntityManager.HasComponent<WorldEntityOwner>(entity) &&
                controls.Contains(EntityManager.GetComponentData<WorldEntityOwner>(entity).SlotId));
            // Ownership or lifetime can change in transit. Keep the controlled
            // subset without discarding unrelated state and one-shot clicks.
            if (sample.Has(C3PlayerViewFields.Selection)) sample.Selection = sample.Selection.Where(Retained).ToArray();
            if (!sample.Has(C3PlayerViewFields.ControlGroups)) return;
            byte[] numbers = sample.GroupNumbers;
            ulong[] members = sample.GroupMembers;
            int[] kept = Enumerable.Range(0, members.Length).Where(at => Retained(members[at])).ToArray();
            sample.GroupNumbers = kept.Select(at => numbers[at]).ToArray();
            sample.GroupMembers = kept.Select(at => members[at]).ToArray();
        }

        public void WriteSnapshot(C3SnapshotWriter writer)
        {
            List<SavedCamera> cameras = new();
            foreach (var (player, track) in tracks)
            {
                if (track.Camera is { } camera)
                    cameras.Add(new SavedCamera { Player = player, Tick = track.CameraTick, Camera = camera });
            }

            // Stable ordering also makes snapshot comparisons independent of report arrival order.
            writer.SortedRows("cameras", cameras.ToArray());

            List<SavedChoices> choices = new();
            List<SavedMember> members = new();
            List<SavedPlan> plans = new();
            foreach (var (player, track) in tracks)
            {
                C3PlayerMarketView market = track.Market.GetValueOrDefault();
                C3PlayerFormationChoice formation = track.FormationChoice ?? new C3PlayerFormationChoice(-1, 0);
                choices.Add(new SavedChoices
                {
                    Player = player, HasMarket = track.Market.HasValue, MarketSell = (byte)market.Sell,
                    MarketBuy = (byte)market.Buy, MarketAmount = market.Amount,
                    FormationShape = formation.Shape, FormationDecrease = formation.Decrease
                });
                foreach (WorldEntityId id in track.Selection) members.Add(new SavedMember { Player = player, Group = -1, Id = id.Value });
                foreach (var (group, id) in track.ControlGroups)
                    members.Add(new SavedMember { Player = player, Group = group, Id = id.Value });
                for (int order = 0; order < track.Plans.Count; order++)
                {
                    C3PlayerPlanItem plan = track.Plans[order];
                    plans.Add(new SavedPlan
                    {
                        Player = player, Order = order, Kind = (byte)plan.Kind, Definition = plan.Definition,
                        Count = plan.Count, Pinned = plan.Pinned
                    });
                }
            }
            writer.SortedRows("choices", choices.ToArray());
            writer.SortedRows("members", members.ToArray());
            writer.SortedRows("plans", plans.ToArray());
            writer.Rows("chat", chat.Select(line => new SavedChat
            {
                Player = line.Player, Text = writer.Text(line.Text), AlliesOnly = line.AlliesOnly
            }).ToArray());
        }

        // Through the recorded view's codec, which checks it.
        public void ReadSnapshot(C3SnapshotReader reader)
        {
            tracks.Clear();
            chat.Clear();
            SavedCamera[] cameras = reader.Rows<SavedCamera>("cameras");
            if (cameras.Length > C3RosterCodec.MaximumPlayers) throw new InvalidDataException("Too many saved cameras.");
            foreach (SavedCamera saved in cameras) RestoreCamera(saved.Player, saved.Tick, saved.Camera);
            SavedChoices[] choices = reader.Rows<SavedChoices>("choices");
            if (choices.Length > C3RosterCodec.MaximumPlayers) throw new InvalidDataException("Too many saved player views.");
            ILookup<int, SavedMember> members = reader.Rows<SavedMember>("members").ToLookup(member => member.Player);
            ILookup<int, SavedPlan> plans = reader.Rows<SavedPlan>("plans").ToLookup(plan => plan.Player);
            foreach (SavedChoices saved in choices)
            {
                C3PlayerViewSample sample = C3PlayerViewSample.Empty;
                sample.Player = (uint)saved.Player;
                sample.Fields = C3PlayerViewFields.Selection;
                // Sorted rows order by their bytes, not by value.
                IOrderedEnumerable<SavedMember> own = members[saved.Player].OrderBy(member => member.Group).ThenBy(member => member.Id);
                sample.Selection = own.Where(member => member.Group < 0).Select(member => member.Id).ToArray();
                sample.SetControlGroups(own.Where(member => member.Group >= 0)
                    .Select(member => (member.Group, new WorldEntityId(member.Id))).ToArray());
                sample.SetFormationChoice(new C3PlayerFormationChoice(saved.FormationShape, saved.FormationDecrease));
                sample.SetPlans(plans[saved.Player].OrderBy(plan => plan.Order).Select(plan => new C3PlayerPlanItem
                {
                    Kind = (C3PlayerPlanKind)plan.Kind, Definition = plan.Definition, Count = plan.Count, Pinned = plan.Pinned
                }).ToArray());
                if (saved.HasMarket)
                    sample.SetMarket(new C3PlayerMarketView((C3ResourceKind)saved.MarketSell, (C3ResourceKind)saved.MarketBuy,
                        saved.MarketAmount, 0));
                // Checked as a report is.
                C3PlayerViewCodec.Apply(tracks, C3PlayerViewCodec.Recorded(sample));
            }
            // Only the running server can speak under the server identity.
            var lines = reader.Rows<SavedChat>("chat")
                .Where(line => (uint)line.Player < C3RosterCodec.MaximumPlayers).TakeLast(MaximumChatLines);
            foreach (SavedChat line in lines)
                chat.Add(new C3Chat(line.Player, reader.Text(line.Text), line.AlliesOnly));
        }

        internal void RestoreCamera(int player, ulong tick, C3PlayerCamera camera)
        {
            if (player < 0 || player >= C3RosterCodec.MaximumPlayers || !camera.Valid)
                throw new C3WireFormatException("The saved camera is invalid.");
            C3PlayerViewSample sample = C3PlayerViewSample.Empty;
            sample.Player = (uint)player;
            sample.Tick = tick;
            sample.Fields = C3PlayerViewFields.Camera;
            sample.Camera = camera;
            C3PlayerViewCodec.Apply(tracks, sample);
        }

        [C3SnapshotRow("player-camera")]
        private struct SavedCamera
        {
            public int Player;
            public ulong Tick;
            public C3PlayerCamera Camera;
        }

        [C3SnapshotRow("player-view-choices")]
        private struct SavedChoices
        {
            public int Player;
            public bool HasMarket;
            public byte MarketSell;
            public byte MarketBuy;
            public int MarketAmount;
            public int FormationShape;
            public int FormationDecrease;
        }

        // Group -1 is the selection.
        [C3SnapshotRow("player-view-member")]
        private struct SavedMember
        {
            public int Player;
            public int Group;
            public ulong Id;
        }

        // One plan queue item, at its place in the player's queue.
        [C3SnapshotRow("player-view-plan")]
        private struct SavedPlan
        {
            public int Player;
            public int Order;
            public byte Kind;
            public uint Definition;
            public int Count;
            public bool Pinned;
        }

        [C3SnapshotRow("player-view-chat")]
        private struct SavedChat
        {
            public int Player;
            public C3SnapshotText Text;
            public bool AlliesOnly;
        }
    }

    // An in-process client's transport hands its packets to the server as
    // it sends them, which may be after this frame's consume: the reports
    // are read here, before the ingress cleanup recycles every inbound
    // packet, or a player's control groups, selection and choices would be
    // lost until the next change.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(LateSimulationSystemGroup), OrderLast = true)]
    [UpdateBefore(typeof(C3NetworkIngressCleanupSystem))]
    public partial class C3ServerPlayerViewIngressSystem : SystemBase
    {
        protected override void OnUpdate() => World.GetExistingSystemManaged<C3ServerPlayerViewSystem>()?.ConsumeReceived();
    }
}
