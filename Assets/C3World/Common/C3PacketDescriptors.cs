// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Runtime;

namespace C3World
{
    [Flags]
    internal enum C3PacketDirection : byte
    {
        ToServer = 1,
        ToClient = 2
    }

    // The states of a client's connection on the server that may send a
    // kind. A client's connection is unjoined until its join or spectator
    // join is accepted; a connection that leaves its seat is disconnected.
    [Flags]
    internal enum C3PacketSenders : byte
    {
        None = 0,
        Unjoined = 1,
        // Joined to the match: a seat or a spectator seat. Observers are
        // joined too; today the only one is the recorder, which has no link
        // and sends nothing.
        Player = 2,
        // An external spectator watching the delayed broadcast.
        Spectator = 4
    }

    internal enum C3PacketAdmission : byte
    {
        // Admitted as it arrives, counted against the peer's packets per
        // message.
        Free,
        // Counted against the peer's per-poll budget; the excess waits for
        // the next poll.
        Budgeted,
        // A gameplay command: budgeted, and read by the command ingress.
        Command
    }

    // What a packet kind is: who sends it, how it travels and who may send
    // it. Every kind has exactly one; the transport, the admission, the
    // command ingress and the recorder read it.
    internal sealed class C3PacketDescriptor
    {
        public C3PacketDescriptor(
            C3NetworkPacketKind kind,
            C3PacketDirection direction,
            bool outOfBand,
            byte lane,
            C3NetworkDelivery delivery,
            C3PacketSenders senders,
            C3PacketAdmission admission,
            bool recorded)
        {
            Kind = kind;
            Direction = direction;
            OutOfBand = outOfBand;
            Lane = lane;
            Delivery = delivery;
            Senders = senders;
            Admission = admission;
            Recorded = recorded;
        }

        public C3NetworkPacketKind Kind { get; }
        public C3PacketDirection Direction { get; }
        // Sent alone, decoded and handled on arrival; otherwise batched with
        // its tick's packets and read from the inbound queue.
        public bool OutOfBand { get; }
        public byte Lane { get; }
        public C3NetworkDelivery Delivery { get; }
        // Who the server accepts it from; None for a kind only the server
        // sends.
        public C3PacketSenders Senders { get; }
        public C3PacketAdmission Admission { get; }
        // A recording peer takes it.
        public bool Recorded { get; }

        public bool IsBudgeted => Admission != C3PacketAdmission.Free;
    }

    internal static class C3PacketDescriptors
    {
        private const C3PacketDirection ToServer = C3PacketDirection.ToServer;
        private const C3PacketDirection ToClient = C3PacketDirection.ToClient;
        private const C3PacketSenders Unjoined = C3PacketSenders.Unjoined;
        private const C3PacketSenders Player = C3PacketSenders.Player;
        private const C3PacketSenders Spectator = C3PacketSenders.Spectator;
        // A client may send it before its join is accepted: the join is in
        // flight, or the client sent it before it knew it was not joined.
        private const C3PacketSenders Joining = C3PacketSenders.Unjoined | C3PacketSenders.Player;

        [C3ProcessShared("constant table")]
        private static readonly C3PacketDescriptor?[] ByKind = new C3PacketDescriptor?[256];

        [C3ProcessShared("constant table")]
        private static readonly List<C3PacketDescriptor> Declared = new();

        static C3PacketDescriptors()
        {
            // Commands and reports, batched. A command from a connection
            // that is not joined is answered NotJoined, not refused here.
            Command(C3NetworkPacketKind.MoveFormationCommand);
            Command(C3NetworkPacketKind.AttackEntitiesCommand);
            Command(C3NetworkPacketKind.GatherEntitiesCommand);
            Command(C3NetworkPacketKind.CombatEntitiesCommand);
            Command(C3NetworkPacketKind.DeleteEntitiesCommand);
            Command(C3NetworkPacketKind.CreateSquadCommand);
            Command(C3NetworkPacketKind.ConstructBuildingCommand);
            Command(C3NetworkPacketKind.CancelConstructionCommand);
            Command(C3NetworkPacketKind.ProductionCommand);
            Command(C3NetworkPacketKind.ResearchCommand);
            Command(C3NetworkPacketKind.MarketTradeCommand);
            Command(C3NetworkPacketKind.ResourceTransferCommand);
            Batched(C3NetworkPacketKind.CameraView, ToServer, C3NetworkChannels.Commands, Joining);
            Batched(C3NetworkPacketKind.PlayerViewReport, ToServer, C3NetworkChannels.Commands, Joining);
            Batched(C3NetworkPacketKind.ReplicaBootstrapReady, ToServer, C3NetworkChannels.Content, Player);
            Batched(C3NetworkPacketKind.StateAck, ToServer, C3NetworkChannels.Commands, Player,
                C3NetworkDelivery.Unreliable);
            Batched(C3NetworkPacketKind.ReplicaResync, ToServer, C3NetworkChannels.Commands, Player,
                admission: C3PacketAdmission.Budgeted);

            // The match session.
            OutOfBand(C3NetworkPacketKind.MatchJoinAccepted, ToClient);
            OutOfBand(C3NetworkPacketKind.MatchRosterChanged, ToClient, recorded: true);
            OutOfBand(C3NetworkPacketKind.MatchLoading, ToServer, Joining);
            OutOfBand(C3NetworkPacketKind.MatchLoaded, ToServer, Joining);
            OutOfBand(C3NetworkPacketKind.MatchEndsIn, ToClient);
            OutOfBand(C3NetworkPacketKind.MatchEnded, ToClient);
            // Sent with the disconnect, which may come before the join.
            OutOfBand(C3NetworkPacketKind.MatchShutdown, ToServer, Joining);
            OutOfBand(C3NetworkPacketKind.MatchStopServer, ToServer, Joining);
            OutOfBand(C3NetworkPacketKind.MatchServerHello, ToClient);
            OutOfBand(C3NetworkPacketKind.MatchProbe, ToServer, Unjoined);
            OutOfBand(C3NetworkPacketKind.MatchStatus, ToClient);
            OutOfBand(C3NetworkPacketKind.MatchLeave, ToServer, Joining);
            OutOfBand(C3NetworkPacketKind.MatchWorldRequest, ToServer, Unjoined);
            OutOfBand(C3NetworkPacketKind.MatchTickStatistics, ToClient);
            // A joined player's own join again is ignored; another seat's
            // ends the connection.
            OutOfBand(C3NetworkPacketKind.MatchJoin, ToServer, Joining);
            OutOfBand(C3NetworkPacketKind.MatchCommandReply, ToClient);

            // Match control.
            OutOfBand(C3NetworkPacketKind.MatchJoinRejected, ToClient);
            // A player's request, and the server's pause state.
            OutOfBand(C3NetworkPacketKind.MatchSetPaused, ToServer | ToClient, Player);
            OutOfBand(C3NetworkPacketKind.MatchSetPausedRejected, ToClient);
            OutOfBand(C3NetworkPacketKind.MatchSetSpeed, ToServer, Player);
            OutOfBand(C3NetworkPacketKind.MatchSpeedChanged, ToClient);
            OutOfBand(C3NetworkPacketKind.MatchSetSpeedRejected, ToClient);
            OutOfBand(C3NetworkPacketKind.MatchChatSend, ToServer, Player);
            OutOfBand(C3NetworkPacketKind.MatchChat, ToClient, recorded: true);
            OutOfBand(C3NetworkPacketKind.MatchPingSend, ToServer, Player);
            OutOfBand(C3NetworkPacketKind.MatchPing, ToClient, recorded: true);
            OutOfBand(C3NetworkPacketKind.MatchSurrender, ToServer, Player);
            OutOfBand(C3NetworkPacketKind.MatchResults, ToClient, recorded: true);
            OutOfBand(C3NetworkPacketKind.MatchFlushRecording, ToServer, Player, C3PacketAdmission.Budgeted);
            OutOfBand(C3NetworkPacketKind.MatchRecordingFlushed, ToClient);
            OutOfBand(C3NetworkPacketKind.MatchSaveRequest, ToServer, Player);
            OutOfBand(C3NetworkPacketKind.MatchSaveReady, ToClient);
            OutOfBand(C3NetworkPacketKind.MatchSaveWanted, ToServer, Player);
            OutOfBand(C3NetworkPacketKind.MatchCommand, ToServer, Player);

            // Tools.
            OutOfBand(C3NetworkPacketKind.ControlSide, ToServer, Player);
            Batched(C3NetworkPacketKind.SideControlled, ToClient, C3NetworkChannels.State);
            OutOfBand(C3NetworkPacketKind.PlaceObject, ToServer, Player, C3PacketAdmission.Budgeted);
            OutOfBand(C3NetworkPacketKind.ObjectPlaced, ToClient);
            OutOfBand(C3NetworkPacketKind.PlaceWall, ToServer, Player, C3PacketAdmission.Budgeted);
#if !C3_BUILD_PRODUCTION
            OutOfBand(C3NetworkPacketKind.DebugPoseQuery, ToServer, Player, C3PacketAdmission.Budgeted,
                lane: C3NetworkChannels.Debug);
            OutOfBand(C3NetworkPacketKind.DebugPoseReply, ToClient, lane: C3NetworkChannels.Debug);
#endif
            OutOfBand(C3NetworkPacketKind.WorldEdit, ToServer, Player, C3PacketAdmission.Budgeted);
            OutOfBand(C3NetworkPacketKind.WorldEdited, ToClient, recorded: true);
            OutOfBand(C3NetworkPacketKind.MatchRecordingTrouble, ToClient);

            // Replication and state.
            Batched(C3NetworkPacketKind.EntitySnapshotBegin, ToClient, C3NetworkChannels.State, recorded: true);
            Batched(C3NetworkPacketKind.EntitySnapshotBatch, ToClient, C3NetworkChannels.State, recorded: true);
            Batched(C3NetworkPacketKind.EntitySnapshotEnd, ToClient, C3NetworkChannels.State, recorded: true);
            Batched(C3NetworkPacketKind.ReplicationFrame, ToClient, C3NetworkChannels.State, recorded: true);
            Batched(C3NetworkPacketKind.MovementFrame, ToClient, C3NetworkChannels.State, recorded: true);
            Batched(C3NetworkPacketKind.EventBatch, ToClient, C3NetworkChannels.Events, recorded: true);
            Batched(C3NetworkPacketKind.FogRevealed, ToClient, C3NetworkChannels.State);
            Batched(C3NetworkPacketKind.Notification, ToClient, C3NetworkChannels.State);
            Batched(C3NetworkPacketKind.CommandRejected, ToClient, C3NetworkChannels.State);
            Batched(C3NetworkPacketKind.EconomyCommandResult, ToClient, C3NetworkChannels.State);
            Batched(C3NetworkPacketKind.SquadCommandResult, ToClient, C3NetworkChannels.State);
            Batched(C3NetworkPacketKind.ResourceState, ToClient, C3NetworkChannels.State, recorded: true);
            Batched(C3NetworkPacketKind.EconomyState, ToClient, C3NetworkChannels.State, recorded: true);
            Batched(C3NetworkPacketKind.StatisticsState, ToClient, C3NetworkChannels.State, recorded: true);
            Batched(C3NetworkPacketKind.MarketRates, ToClient, C3NetworkChannels.State, recorded: true);
            Batched(C3NetworkPacketKind.PlayerScores, ToClient, C3NetworkChannels.State, recorded: true);
            Batched(C3NetworkPacketKind.Diplomacy, ToClient, C3NetworkChannels.State, recorded: true);
            Batched(C3NetworkPacketKind.StateDatagram, ToClient, C3NetworkChannels.State,
                delivery: C3NetworkDelivery.Unreliable);

            // External spectators and live player views.
            OutOfBand(C3NetworkPacketKind.SpectatorJoin, ToServer, Unjoined);
            OutOfBand(C3NetworkPacketKind.SpectatorAccepted, ToClient);
            OutOfBand(C3NetworkPacketKind.SpectatorRejected, ToClient);
            OutOfBand(C3NetworkPacketKind.SpectatorWorldRequest, ToServer, Spectator);
            OutOfBand(C3NetworkPacketKind.SpectatorStreamRequest, ToServer, Spectator);
            OutOfBand(C3NetworkPacketKind.SpectatorSeekRejected, ToClient);
            OutOfBand(C3NetworkPacketKind.SpectatorStatus, ToClient);
            OutOfBand(C3NetworkPacketKind.SpectatorChatSend, ToServer, Spectator);
            OutOfBand(C3NetworkPacketKind.SpectatorChat, ToClient);
            OutOfBand(C3NetworkPacketKind.LivePlayerView, ToClient);
            OutOfBand(C3NetworkPacketKind.MatchWatchers, ToClient);
            OutOfBand(C3NetworkPacketKind.MatchSetSpectatorPolicy, ToServer, Player);
            OutOfBand(C3NetworkPacketKind.MatchSpectatorPolicyChanged, ToClient);
            OutOfBand(C3NetworkPacketKind.MatchKickSpectator, ToServer, Player);
            OutOfBand(C3NetworkPacketKind.MatchSpectatorAdminRejected, ToClient);

            // Missions.
            OutOfBand(C3NetworkPacketKind.MissionState, ToClient);
            OutOfBand(C3NetworkPacketKind.MissionDialog, ToClient);
            OutOfBand(C3NetworkPacketKind.MissionDialogReply, ToServer, Player, C3PacketAdmission.Budgeted);
            OutOfBand(C3NetworkPacketKind.MissionCameraMove, ToClient);
            OutOfBand(C3NetworkPacketKind.MissionSelection, ToClient);
            OutOfBand(C3NetworkPacketKind.MissionCheckpointLoad, ToClient);

            OutOfBand(C3NetworkPacketKind.AchievementFact, ToClient);
        }

        public static IReadOnlyList<C3PacketDescriptor> All => Declared;

        // The descriptor of a kind this build defines, or null.
        public static C3PacketDescriptor? Find(C3NetworkPacketKind kind) => ByKind[(byte)kind];

        public static C3PacketDescriptor Of(C3NetworkPacketKind kind) =>
            ByKind[(byte)kind] ?? throw new ArgumentOutOfRangeException(nameof(kind), kind, "No such packet kind.");

        public static bool IsCommand(C3NetworkPacketKind kind) =>
            Find(kind)?.Admission == C3PacketAdmission.Command;

        private static void Command(C3NetworkPacketKind kind) => Declare(new C3PacketDescriptor(kind, ToServer,
            false, C3NetworkChannels.Commands, C3NetworkDelivery.ReliableOrdered, Joining,
            C3PacketAdmission.Command, false));

        private static void Batched(
            C3NetworkPacketKind kind,
            C3PacketDirection direction,
            byte lane,
            C3PacketSenders senders = C3PacketSenders.None,
            C3NetworkDelivery delivery = C3NetworkDelivery.ReliableOrdered,
            bool recorded = false,
            C3PacketAdmission admission = C3PacketAdmission.Free) =>
            Declare(new C3PacketDescriptor(kind, direction, false, lane, delivery, senders,
                admission, recorded));

        private static void OutOfBand(
            C3NetworkPacketKind kind,
            C3PacketDirection direction,
            C3PacketSenders senders = C3PacketSenders.None,
            C3PacketAdmission admission = C3PacketAdmission.Free,
            byte lane = C3NetworkChannels.Control,
            bool recorded = false) =>
            Declare(new C3PacketDescriptor(kind, direction, true, lane, C3NetworkDelivery.ReliableOrdered,
                senders, admission, recorded));

        private static void Declare(C3PacketDescriptor descriptor)
        {
            if (ByKind[(byte)descriptor.Kind] != null)
                throw new InvalidOperationException($"{descriptor.Kind} is declared twice.");
            ByKind[(byte)descriptor.Kind] = descriptor;
            Declared.Add(descriptor);
        }
    }
}
