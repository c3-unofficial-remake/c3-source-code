// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#include "signaling.h"

#include <steam/isteamnetworkingutils.h>

#include <cstdio>
#include <cstring>
#include <deque>
#include <mutex>
#include <string>
#include <unordered_map>
#include <vector>

namespace
{
    struct Signal
    {
        std::string peer;
        std::vector<uint8_t> data;
    };

    // GameNetworkingSockets sends signals on its service thread.
    std::mutex signalMutex;
    std::unordered_map<int32_t, std::deque<Signal>> signals;

    std::string IdentityString(const SteamNetworkingIdentity& identity)
    {
        char text[SteamNetworkingIdentity::k_cchMaxString];
        identity.ToString(text, sizeof(text));
        return text;
    }

    void QueueSignal(int32_t link, const SteamNetworkingIdentity& peer, const void* data, int length)
    {
        std::lock_guard<std::mutex> lock(signalMutex);
        auto found = signals.find(link);
        if (found == signals.end() || found->second.size() >= 1024) return;
        const uint8_t* bytes = static_cast<const uint8_t*>(data);
        found->second.push_back(Signal{ IdentityString(peer), std::vector<uint8_t>(bytes, bytes + length) });
    }

    class ConnectionSignaling final : public ISteamNetworkingConnectionSignaling
    {
    public:
        ConnectionSignaling(int32_t link, const SteamNetworkingIdentity& peer) : link(link), peer(peer) {}

        bool SendSignal(HSteamNetConnection, const SteamNetConnectionInfo_t&, const void* message, int length) override
        {
            QueueSignal(link, peer, message, length);
            return true;
        }

        void Release() override { delete this; }

    private:
        int32_t link;
        SteamNetworkingIdentity peer;
    };
}

namespace c3net
{
    void RegisterSignals(int32_t link)
    {
        std::lock_guard<std::mutex> lock(signalMutex);
        signals.try_emplace(link);
    }

    void RemoveSignals(int32_t link)
    {
        std::lock_guard<std::mutex> lock(signalMutex);
        signals.erase(link);
    }

    int32_t NextSignal(int32_t link, char* peer, int32_t peerCapacity, uint8_t* data, int32_t capacity)
    {
        std::lock_guard<std::mutex> lock(signalMutex);
        auto found = signals.find(link);
        if (found == signals.end() || found->second.empty()) return 0;
        Signal& next = found->second.front();
        int32_t length = static_cast<int32_t>(next.data.size());
        if (length > capacity) return -length;
        std::snprintf(peer, peerCapacity, "%s", next.peer.c_str());
        std::memcpy(data, next.data.data(), next.data.size());
        found->second.pop_front();
        return length;
    }

    ISteamNetworkingConnectionSignaling* CreateSignaling(int32_t link, const SteamNetworkingIdentity& peer)
    {
        return new ConnectionSignaling(link, peer);
    }

    ISteamNetworkingConnectionSignaling* SignalContext::OnConnectRequest(HSteamNetConnection,
        const SteamNetworkingIdentity& peer, int)
    {
        // The P2P listen socket reports the connection to OnStatusChanged.
        return CreateSignaling(link, peer);
    }

    void SignalContext::SendRejectionSignal(const SteamNetworkingIdentity& peer, const void* message, int length)
    {
        QueueSignal(link, peer, message, length);
    }
}
