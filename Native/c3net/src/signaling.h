// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#ifndef C3NET_SIGNALING_H
#define C3NET_SIGNALING_H

#include <steam/steamnetworkingcustomsignaling.h>

#include <cstdint>

namespace c3net
{
    void RegisterSignals(int32_t link);
    void RemoveSignals(int32_t link);
    int32_t NextSignal(int32_t link, char* peer, int32_t peerCapacity, uint8_t* data, int32_t capacity);
    ISteamNetworkingConnectionSignaling* CreateSignaling(int32_t link, const SteamNetworkingIdentity& peer);

    class SignalContext final : public ISteamNetworkingSignalingRecvContext
    {
    public:
        explicit SignalContext(int32_t link) : link(link) {}
        ISteamNetworkingConnectionSignaling* OnConnectRequest(HSteamNetConnection,
            const SteamNetworkingIdentity& peer, int) override;
        void SendRejectionSignal(const SteamNetworkingIdentity& peer, const void* message, int length) override;

    private:
        int32_t link;
    };
}

#endif
