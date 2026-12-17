// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Runtime;

namespace C3World
{
    internal delegate void C3PacketHandler<T>(int peerId, in T message);

    // An out-of-band packet kind with its decoder. The handlers of a kind
    // register with the transport by it; the transport decodes a packet
    // only for a kind something handles.
    internal abstract class C3Packet
    {
        protected C3Packet(C3NetworkPacketKind kind, Func<byte[], int>? readProtocol, Func<byte[]>? refusal)
        {
            Descriptor = C3PacketDescriptors.Of(kind);
            ReadProtocol = readProtocol;
            Refusal = refusal;
        }

        public C3PacketDescriptor Descriptor { get; }
        public C3NetworkPacketKind Kind => Descriptor.Kind;

        // A handshake names its protocol first, and a peer on another one is
        // refused with this packet (C3JoinCheck).
        public Func<byte[], int>? ReadProtocol { get; }
        public Func<byte[]>? Refusal { get; }

        internal abstract void Deliver(int peerId, byte[] payload, Delegate handler);
    }

    internal sealed class C3Packet<T> : C3Packet
    {
        private readonly C3WireUnmarshaller<T> read;

        public C3Packet(
            C3NetworkPacketKind kind,
            C3WireUnmarshaller<T> read,
            Func<byte[], int>? readProtocol = null,
            Func<byte[]>? refusal = null) : base(kind, readProtocol, refusal)
        {
            if (!Descriptor.OutOfBand)
                throw new ArgumentException($"{kind} travels in batches.", nameof(kind));
            this.read = read;
            C3Packets.Add(this);
        }

        internal override void Deliver(int peerId, byte[] payload, Delegate handler)
        {
            C3WireReader reader = new(payload);
            T message = read(ref reader);
            ((C3PacketHandler<T>)handler)(peerId, message);
        }
    }

    internal static class C3Packets
    {
        [C3ProcessShared("constant table")]
        private static readonly C3Packet?[] ByKind = new C3Packet?[256];

        internal static void Add(C3Packet packet)
        {
            if (ByKind[(byte)packet.Kind] != null)
                throw new InvalidOperationException($"{packet.Kind} has two packets.");
            ByKind[(byte)packet.Kind] = packet;
        }

        // The packet of an out-of-band kind this build defines, or null.
        public static C3Packet? Find(C3NetworkPacketKind kind) => ByKind[(byte)kind];

        private static byte[] BuildMismatch() =>
            C3JoinRejectedCodec.Packet(new C3JoinRejected(C3JoinRejectReason.BuildMismatch));

        [C3ProcessShared("constant table")]
        public static readonly C3Packet<string> TickStatistics =
            new(C3NetworkPacketKind.MatchTickStatistics, C3TickStatisticsCodec.Read);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3ServerHello> ServerHello = new(C3NetworkPacketKind.MatchServerHello,
            C3ServerHelloCodec.Unmarshal, C3ServerHelloCodec.ReadProtocol, BuildMismatch);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3SetPaused> SetPaused =
            new(C3NetworkPacketKind.MatchSetPaused, C3SetPausedCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3SetPausedRejected> SetPausedRejected =
            new(C3NetworkPacketKind.MatchSetPausedRejected, C3SetPausedRejectedCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3MatchEndsIn> MatchEndsIn =
            new(C3NetworkPacketKind.MatchEndsIn, C3MatchEndsInCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3Shutdown> Shutdown =
            new(C3NetworkPacketKind.MatchShutdown, C3ShutdownCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3MatchEnded> MatchEnded =
            new(C3NetworkPacketKind.MatchEnded, C3MatchEndedCodec.Unmarshal);
#if !C3_BUILD_PRODUCTION
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3DebugPoseQuery> DebugPoseQuery =
            new(C3NetworkPacketKind.DebugPoseQuery, C3DebugPoseQueryCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3DebugPoseReply> DebugPoseReply =
            new(C3NetworkPacketKind.DebugPoseReply, C3DebugPoseReplyCodec.Unmarshal);
#endif
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3Join> Join = new(C3NetworkPacketKind.MatchJoin,
            C3JoinCodec.Unmarshal, C3JoinCodec.ReadProtocol, BuildMismatch);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3JoinAccepted> JoinAccepted =
            new(C3NetworkPacketKind.MatchJoinAccepted, C3JoinAcceptedCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3JoinRejected> JoinRejected =
            new(C3NetworkPacketKind.MatchJoinRejected, C3JoinRejectedCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3MatchWatchers> Watchers =
            new(C3NetworkPacketKind.MatchWatchers, C3MatchWatchersCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3RosterChanged> RosterChanged =
            new(C3NetworkPacketKind.MatchRosterChanged, C3RosterChangedCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3SetSpeed> SetSpeed =
            new(C3NetworkPacketKind.MatchSetSpeed, C3SetSpeedCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3SpeedChanged> SpeedChanged =
            new(C3NetworkPacketKind.MatchSpeedChanged, C3SpeedChangedCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3SetSpeedRejected> SetSpeedRejected =
            new(C3NetworkPacketKind.MatchSetSpeedRejected, C3SetSpeedRejectedCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3SetSpectatorPolicy> SetSpectatorPolicy =
            new(C3NetworkPacketKind.MatchSetSpectatorPolicy, C3SpectatorAdminCodec.UnmarshalSetPolicy);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3SpectatorPolicy> SpectatorPolicy =
            new(C3NetworkPacketKind.MatchSpectatorPolicyChanged, C3SpectatorAdminCodec.UnmarshalPolicy);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3KickSpectator> KickSpectator =
            new(C3NetworkPacketKind.MatchKickSpectator, C3SpectatorAdminCodec.UnmarshalKick);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3SpectatorAdminRejected> SpectatorAdminRejected =
            new(C3NetworkPacketKind.MatchSpectatorAdminRejected, C3SpectatorAdminCodec.UnmarshalRejected);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3ChatSend> ChatSend =
            new(C3NetworkPacketKind.MatchChatSend, C3ChatSendCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3Chat> Chat = new(C3NetworkPacketKind.MatchChat, C3ChatCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3PingSend> PingSend =
            new(C3NetworkPacketKind.MatchPingSend, C3PingSendCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3Ping> Ping = new(C3NetworkPacketKind.MatchPing, C3PingCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3Surrender> Surrender =
            new(C3NetworkPacketKind.MatchSurrender, C3SurrenderCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3SideControl> ControlSide =
            new(C3NetworkPacketKind.ControlSide, C3SideControlCodec.Read);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3ObjectPlacement> PlaceObject =
            new(C3NetworkPacketKind.PlaceObject, C3ObjectPlacementCodec.Read);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3ObjectPlacementReply> ObjectPlaced =
            new(C3NetworkPacketKind.ObjectPlaced, C3ObjectPlacementCodec.ReadReply);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3WallPlacement> PlaceWall =
            new(C3NetworkPacketKind.PlaceWall, C3WallPlacementCodec.Read);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3WorldEdit> WorldEdit =
            new(C3NetworkPacketKind.WorldEdit, C3WorldEditCodec.ReadRequest);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<(C3WorldSky Sky, ulong Tick, C3FogState Fog, C3PlayerResourceLedger[] Stocks)>
            WorldEdited = new(C3NetworkPacketKind.WorldEdited, C3WorldEditCodec.ReadSet);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3FlushRecording> FlushRecording =
            new(C3NetworkPacketKind.MatchFlushRecording, C3FlushRecordingCodec.UnmarshalRequest);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3RecordingFlushed> RecordingFlushed =
            new(C3NetworkPacketKind.MatchRecordingFlushed, C3FlushRecordingCodec.UnmarshalReply);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3RecordingTrouble> RecordingTrouble =
            new(C3NetworkPacketKind.MatchRecordingTrouble, C3RecordingTroubleCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3MatchResultsMessage> MatchResults =
            new(C3NetworkPacketKind.MatchResults, C3MatchResultsCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3MatchLoaded> MatchLoaded =
            new(C3NetworkPacketKind.MatchLoaded, C3MatchLoadedCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3MatchLoading> MatchLoading =
            new(C3NetworkPacketKind.MatchLoading, C3MatchLoadingCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3MatchProbe> Probe =
            new(C3NetworkPacketKind.MatchProbe, C3MatchProbeCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3MatchLeave> Leave =
            new(C3NetworkPacketKind.MatchLeave, C3MatchLeaveCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3MatchStopServer> StopServer =
            new(C3NetworkPacketKind.MatchStopServer, C3MatchStopServerCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3MatchWorldRequest> WorldRequest =
            new(C3NetworkPacketKind.MatchWorldRequest, C3MatchWorldTransfer.ReadRequest);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3MatchStatus> Status =
            new(C3NetworkPacketKind.MatchStatus, C3MatchStatusCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3SaveRequest> SaveRequest =
            new(C3NetworkPacketKind.MatchSaveRequest, C3MatchSaveCodec.UnmarshalRequest);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3SaveReady> SaveReady =
            new(C3NetworkPacketKind.MatchSaveReady, C3MatchSaveCodec.UnmarshalReady);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3SaveWanted> SaveWanted =
            new(C3NetworkPacketKind.MatchSaveWanted, C3MatchSaveCodec.UnmarshalWanted);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3MatchCommand> Command =
            new(C3NetworkPacketKind.MatchCommand, C3MatchCommandCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3MatchCommandReply> CommandReply =
            new(C3NetworkPacketKind.MatchCommandReply, C3MatchCommandCodec.UnmarshalReply);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3SpectatorJoin> SpectatorJoin = new(C3NetworkPacketKind.SpectatorJoin,
            C3SpectatorJoinCodec.Unmarshal, payload => C3SpectatorJoinCodec.ReadProtocol(payload),
            () => C3SpectatorRejectedCodec.Packet(new C3SpectatorRejected(C3SpectatorRejectReason.BuildMismatch)));
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3SpectatorAccepted> SpectatorAccepted =
            new(C3NetworkPacketKind.SpectatorAccepted, C3SpectatorAcceptedCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3SpectatorRejected> SpectatorRejected =
            new(C3NetworkPacketKind.SpectatorRejected, C3SpectatorRejectedCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3SpectatorWorldRequest> SpectatorWorldRequest =
            new(C3NetworkPacketKind.SpectatorWorldRequest, C3SpectatorWorldRequestCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3SpectatorStreamRequest> SpectatorStreamRequest =
            new(C3NetworkPacketKind.SpectatorStreamRequest, C3SpectatorStreamRequestCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3SpectatorSeekRejected> SpectatorSeekRejected =
            new(C3NetworkPacketKind.SpectatorSeekRejected, C3SpectatorSeekRejectedCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3SpectatorStatus> SpectatorStatus =
            new(C3NetworkPacketKind.SpectatorStatus, C3SpectatorStatusCodec.Unmarshal);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3SpectatorChatSend> SpectatorChatSend =
            new(C3NetworkPacketKind.SpectatorChatSend, C3SpectatorChatCodec.UnmarshalSend);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3SpectatorChat> SpectatorChat =
            new(C3NetworkPacketKind.SpectatorChat, C3SpectatorChatCodec.UnmarshalChat);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3PlayerViewSample> LivePlayerView =
            new(C3NetworkPacketKind.LivePlayerView, static (ref C3WireReader reader) =>
            {
                C3PlayerViewSample sample = C3PlayerViewSample.Unmarshal(ref reader);
                reader.EnsureComplete();
                return sample;
            });
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3MissionStateMessage> MissionState =
            new(C3NetworkPacketKind.MissionState, C3MissionMessageCodec.UnmarshalState);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3MissionDialogMessage> MissionDialog =
            new(C3NetworkPacketKind.MissionDialog, C3MissionMessageCodec.UnmarshalDialog);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3MissionDialogReply> MissionDialogReply =
            new(C3NetworkPacketKind.MissionDialogReply, C3MissionMessageCodec.UnmarshalDialogReply);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3MissionCameraMoveMessage> MissionCameraMove =
            new(C3NetworkPacketKind.MissionCameraMove, C3MissionMessageCodec.UnmarshalCameraMove);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3MissionSelectionMessage> MissionSelection =
            new(C3NetworkPacketKind.MissionSelection, C3MissionMessageCodec.UnmarshalSelection);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3MissionCheckpointLoad> MissionCheckpointLoad =
            new(C3NetworkPacketKind.MissionCheckpointLoad, C3MissionMessageCodec.UnmarshalCheckpointLoad);
        [C3ProcessShared("constant table")]
        public static readonly C3Packet<C3AchievementFact> AchievementFact =
            new(C3NetworkPacketKind.AchievementFact, C3AchievementFactCodec.Unmarshal);
    }
}
