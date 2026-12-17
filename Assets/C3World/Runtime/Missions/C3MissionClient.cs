// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#nullable enable
using System;

namespace C3World
{
    // Client-side receiver for mission objectives, markers, query dialogs,
    // scripted camera moves and scripted selection.
    public sealed class C3MissionClient : IDisposable
    {
        private readonly C3NetworkTransportSystem transport;

        private C3MissionClient(C3NetworkTransportSystem transport)
        {
            this.transport = transport;
        }

        // Receives the mission's messages from here.
        internal static C3MissionClient Start(C3NetworkTransportSystem transport)
        {
            var started = new C3MissionClient(transport);
            try
            {
                started.Begin();
                return started;
            }
            catch
            {
                started.Dispose();
                throw;
            }
        }

        private void Begin()
        {
            transport.Handle(C3Packets.MissionState, OnState);
            transport.Handle(C3Packets.MissionDialog, OnDialog);
            transport.Handle(C3Packets.MissionCameraMove, OnCameraMove);
            transport.Handle(C3Packets.MissionSelection, OnSelection);
            transport.Handle(C3Packets.MissionCheckpointLoad, OnCheckpointLoad);
        }

        public C3MissionStateMessage? State { get; private set; }
        public C3MissionDialogMessage? Dialog { get; private set; }

        public event Action<C3MissionStateMessage>? StateChanged;
        public event Action<C3MissionDialogMessage>? DialogChanged;
        public event Action<C3MissionCameraMoveMessage>? CameraMoveRequested;
        public event Action<C3MissionSelectionMessage>? SelectionRequested;
        public event Action<ulong>? CheckpointLoadRequested;

        public void ReplyToDialog(int queryIndex, int resultIndex)
        {
            transport.SendOutOfBandToServer(
                C3MissionMessageCodec.DialogReplyPacket(new C3MissionDialogReply(queryIndex, resultIndex)));
        }

        private void OnState(int peerId, in C3MissionStateMessage message)
        {
            State = message;
            StateChanged?.Invoke(message);
        }

        private void OnDialog(int peerId, in C3MissionDialogMessage message)
        {
            Dialog = message.Open ? message : null;
            DialogChanged?.Invoke(message);
        }

        private void OnCameraMove(int peerId, in C3MissionCameraMoveMessage message)
        {
            CameraMoveRequested?.Invoke(message);
        }

        private void OnSelection(int peerId, in C3MissionSelectionMessage message)
        {
            SelectionRequested?.Invoke(message);
        }

        private void OnCheckpointLoad(int peerId, in C3MissionCheckpointLoad request) => CheckpointLoadRequested?.Invoke(request.Tick);

        public void Dispose()
        {
            transport.Unhandle(C3Packets.MissionState, OnState);
            transport.Unhandle(C3Packets.MissionDialog, OnDialog);
            transport.Unhandle(C3Packets.MissionCameraMove, OnCameraMove);
            transport.Unhandle(C3Packets.MissionSelection, OnSelection);
            transport.Unhandle(C3Packets.MissionCheckpointLoad, OnCheckpointLoad);
        }
    }
}
