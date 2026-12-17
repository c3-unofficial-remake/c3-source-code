// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#include "c3net.h"
#include "signaling.h"

#include <steam/isteamnetworkingutils.h>
#include <steam/steamnetworkingcustomsignaling.h>
#include <steam/steamnetworkingsockets.h>

#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <deque>
#include <mutex>
#include <random>
#include <string>
#include <unordered_map>
#include <utility>
#include <vector>

namespace
{
    struct Link
    {
        HSteamNetPollGroup group = k_HSteamNetPollGroup_Invalid;
        std::vector<int> priorities;
        std::vector<uint16> weights;
        std::vector<HSteamListenSocket> listeners;
        std::vector<HSteamNetConnection> connections;
        std::deque<c3net_event> events;
        // Received but not yet copied out: at most one batch.
        std::vector<SteamNetworkingMessage_t*> pending;
        size_t pendingNext = 0;
    };

    int initCount = 0;
    int nextLink = 1;
    std::unordered_map<int32_t, Link> links;
    std::unordered_map<HSteamListenSocket, int32_t> listenerLinks;
    std::unordered_map<HSteamNetConnection, int32_t> connectionLinks;

    // Library output arrives on its service thread.
    std::mutex logMutex;
    std::deque<std::string> logLines;

    std::string IdentityString(const SteamNetworkingIdentity& identity)
    {
        char text[SteamNetworkingIdentity::k_cchMaxString];
        identity.ToString(text, sizeof(text));
        return text;
    }

    ISteamNetworkingSockets* Sockets() { return SteamNetworkingSockets(); }
    ISteamNetworkingUtils* Utils() { return SteamNetworkingUtils(); }

    void OnDebugOutput(ESteamNetworkingSocketsDebugOutputType, const char* message)
    {
        std::lock_guard<std::mutex> lock(logMutex);
        if (logLines.size() < 256) logLines.emplace_back(message);
    }

    bool RegisterConnection(int32_t linkId, Link& link, HSteamNetConnection connection)
    {
        if (!Sockets()->SetConnectionPollGroup(connection, link.group) ||
            (!link.priorities.empty() &&
                Sockets()->ConfigureConnectionLanes(connection, static_cast<int>(link.priorities.size()),
                    link.priorities.data(), link.weights.data()) != k_EResultOK))
        {
            Sockets()->CloseConnection(connection, 0, "connection setup failed", false);
            return false;
        }

        link.connections.push_back(connection);
        connectionLinks[connection] = linkId;
        return true;
    }

    void Forget(HSteamNetConnection connection)
    {
        auto owner = connectionLinks.find(connection);
        if (owner == connectionLinks.end()) return;
        auto link = links.find(owner->second);
        if (link != links.end())
        {
            auto& list = link->second.connections;
            list.erase(std::remove(list.begin(), list.end(), connection), list.end());
        }

        connectionLinks.erase(owner);
    }

    void Queue(Link& link, HSteamNetConnection connection, int32_t kind, const SteamNetConnectionInfo_t& info)
    {
        c3net_event event{};
        event.connection = connection;
        event.kind = kind;
        event.end_reason = info.m_eEndReason;
        std::snprintf(event.description, sizeof(event.description), "%s", info.m_szEndDebug);
        link.events.push_back(event);
    }

    void OnStatusChanged(SteamNetConnectionStatusChangedCallback_t* change)
    {
        const SteamNetConnectionInfo_t& info = change->m_info;
        HSteamNetConnection connection = change->m_hConn;
        if (info.m_eState == k_ESteamNetworkingConnectionState_Connecting &&
            info.m_hListenSocket != k_HSteamListenSocket_Invalid)
        {
            auto owner = listenerLinks.find(info.m_hListenSocket);
            if (owner == listenerLinks.end() || Sockets()->AcceptConnection(connection) != k_EResultOK)
            {
                Sockets()->CloseConnection(connection, 0, "not accepted", false);
                return;
            }

            Link& link = links[owner->second];
            RegisterConnection(owner->second, link, connection);
            return;
        }

        auto owner = connectionLinks.find(connection);
        if (owner == connectionLinks.end()) return;
        Link& link = links[owner->second];
        switch (info.m_eState)
        {
            case k_ESteamNetworkingConnectionState_Connected:
                Queue(link, connection, C3NET_EVENT_CONNECTED, info);
                break;
            case k_ESteamNetworkingConnectionState_ClosedByPeer:
            case k_ESteamNetworkingConnectionState_ProblemDetectedLocally:
                // Only a connection that was reported connected, or one we
                // started, is reported closed.
                Queue(link, connection, C3NET_EVENT_CLOSED, info);
                break;
            default:
                break;
        }
    }

    void ReleasePending(Link& link)
    {
        for (size_t index = link.pendingNext; index < link.pending.size(); ++index) link.pending[index]->Release();
        link.pending.clear();
        link.pendingNext = 0;
    }
}

extern "C" {

C3NET_API int32_t c3net_init(char* error, int32_t error_capacity)
{
    if (initCount++ > 0) return 0;
    // A random identity per process: peer-to-peer connections address it.
    std::random_device random;
    char name[32];
    std::snprintf(name, sizeof(name), "c3-%08x%08x", random(), random());
    SteamNetworkingIdentity identity;
    identity.Clear();
    identity.SetGenericString(name);
    SteamNetworkingErrMsg message;
    if (!GameNetworkingSockets_Init(&identity, message))
    {
        initCount = 0;
        if (error && error_capacity > 0) std::snprintf(error, error_capacity, "%s", message);
        return -1;
    }

    ISteamNetworkingUtils* utils = Utils();
    if (std::getenv("C3NET_VERBOSE"))
    {
        utils->SetDebugOutputFunction(k_ESteamNetworkingSocketsDebugOutputType_Verbose, OnDebugOutput);
        utils->SetGlobalConfigValueInt32(k_ESteamNetworkingConfig_LogLevel_P2PRendezvous,
            k_ESteamNetworkingSocketsDebugOutputType_Verbose);
    }
    else
    {
        utils->SetDebugOutputFunction(k_ESteamNetworkingSocketsDebugOutputType_Warning, OnDebugOutput);
    }

    utils->SetGlobalCallback_SteamNetConnectionStatusChanged(OnStatusChanged);
    // A join sends megabytes at once and a battle hundreds of KiB/s; the
    // defaults (256 KiB/s, 512 KiB of send buffer) are for chat-sized games.
    utils->SetGlobalConfigValueInt32(k_ESteamNetworkingConfig_SendRateMin, 256 * 1024);
    utils->SetGlobalConfigValueInt32(k_ESteamNetworkingConfig_SendRateMax, 64 * 1024 * 1024);
    utils->SetGlobalConfigValueInt32(k_ESteamNetworkingConfig_SendBufferSize, 64 * 1024 * 1024);
    utils->SetGlobalConfigValueInt32(k_ESteamNetworkingConfig_P2P_Transport_ICE_Enable,
        k_nSteamNetworkingConfig_P2P_Transport_ICE_Enable_Private |
        k_nSteamNetworkingConfig_P2P_Transport_ICE_Enable_Public);
    return 0;
}

C3NET_API void c3net_shutdown(void)
{
    if (initCount == 0 || --initCount > 0) return;
    std::vector<int32_t> ids;
    for (auto& entry : links) ids.push_back(entry.first);
    for (int32_t id : ids) c3net_link_destroy(id);
    GameNetworkingSockets_Kill();
    std::lock_guard<std::mutex> lock(logMutex);
    logLines.clear();
}

C3NET_API int32_t c3net_set_config(int32_t key, float value)
{
    return Utils()->SetGlobalConfigValueFloat(static_cast<ESteamNetworkingConfigValue>(key), value) ? 0 : -1;
}

C3NET_API int32_t c3net_link_create(int32_t lane_count, const int32_t* priorities, const uint16_t* weights)
{
    if (lane_count < 0 || lane_count > C3NET_MAX_LANES) return -1;
    int32_t id = nextLink++;
    Link& link = links[id];
    link.group = Sockets()->CreatePollGroup();
    link.priorities.assign(priorities, priorities + lane_count);
    link.weights.assign(weights, weights + lane_count);
    c3net::RegisterSignals(id);
    return id;
}

C3NET_API void c3net_link_destroy(int32_t link_id)
{
    auto found = links.find(link_id);
    if (found == links.end()) return;
    Link& link = found->second;
    ReleasePending(link);
    for (HSteamNetConnection connection : link.connections)
    {
        Sockets()->CloseConnection(connection, 0, "closed", false);
        connectionLinks.erase(connection);
    }

    for (HSteamListenSocket listener : link.listeners)
    {
        Sockets()->CloseListenSocket(listener);
        listenerLinks.erase(listener);
    }

    Sockets()->DestroyPollGroup(link.group);
    links.erase(found);
    c3net::RemoveSignals(link_id);
}

C3NET_API int32_t c3net_listen(int32_t link_id, const char* address, uint16_t port, uint16_t* bound_port)
{
    auto found = links.find(link_id);
    if (found == links.end()) return -1;
    SteamNetworkingIPAddr local;
    local.Clear();
    if (address && address[0] && !local.ParseString(address)) return -1;
    // GameNetworkingSockets needs a port; for port 0 pick a free one from the
    // dynamic range.
    HSteamListenSocket listener = k_HSteamListenSocket_Invalid;
    std::random_device random;
    for (int attempt = 0; attempt < (port == 0 ? 64 : 1) && listener == k_HSteamListenSocket_Invalid; ++attempt)
    {
        local.m_port = port != 0 ? port : static_cast<uint16>(49152 + random() % 16384);
        listener = Sockets()->CreateListenSocketIP(local, 0, nullptr);
    }

    if (listener == k_HSteamListenSocket_Invalid) return -1;
    SteamNetworkingIPAddr bound;
    if (!Sockets()->GetListenSocketAddress(listener, &bound))
    {
        Sockets()->CloseListenSocket(listener);
        return -1;
    }

    found->second.listeners.push_back(listener);
    listenerLinks[listener] = link_id;
    if (bound_port) *bound_port = bound.m_port;
    return 0;
}

C3NET_API uint32_t c3net_connect(int32_t link_id, const char* address, uint16_t port)
{
    auto found = links.find(link_id);
    if (found == links.end()) return 0;
    SteamNetworkingIPAddr remote;
    remote.Clear();
    if (!remote.ParseString(address)) return 0;
    remote.m_port = port;
    HSteamNetConnection connection = Sockets()->ConnectByIPAddress(remote, 0, nullptr);
    if (connection == k_HSteamNetConnection_Invalid) return 0;
    Link& link = found->second;
    return RegisterConnection(link_id, link, connection) ? connection : 0;
}

C3NET_API int32_t c3net_identity(char* identity, int32_t capacity)
{
    SteamNetworkingIdentity local;
    if (capacity <= 0 || !Sockets()->GetIdentity(&local)) return 0;
    return std::snprintf(identity, capacity, "%s", IdentityString(local).c_str());
}

C3NET_API void c3net_set_ice(const char* stun, const char* turn, const char* turn_users, const char* turn_passwords)
{
    ISteamNetworkingUtils* utils = Utils();
    utils->SetGlobalConfigValueString(k_ESteamNetworkingConfig_P2P_STUN_ServerList, stun ? stun : "");
    utils->SetGlobalConfigValueString(k_ESteamNetworkingConfig_P2P_TURN_ServerList, turn ? turn : "");
    utils->SetGlobalConfigValueString(k_ESteamNetworkingConfig_P2P_TURN_UserList, turn_users ? turn_users : "");
    utils->SetGlobalConfigValueString(k_ESteamNetworkingConfig_P2P_TURN_PassList,
        turn_passwords ? turn_passwords : "");
    // Relay candidates only with a TURN server: the library warns otherwise.
    int32_t kinds = k_nSteamNetworkingConfig_P2P_Transport_ICE_Enable_Private |
        k_nSteamNetworkingConfig_P2P_Transport_ICE_Enable_Public;
    if (turn && turn[0]) kinds |= k_nSteamNetworkingConfig_P2P_Transport_ICE_Enable_Relay;
    utils->SetGlobalConfigValueInt32(k_ESteamNetworkingConfig_P2P_Transport_ICE_Enable, kinds);
}

C3NET_API int32_t c3net_listen_p2p(int32_t link_id)
{
    auto found = links.find(link_id);
    if (found == links.end()) return -1;
    HSteamListenSocket listener = Sockets()->CreateListenSocketP2P(0, 0, nullptr);
    if (listener == k_HSteamListenSocket_Invalid) return -1;
    found->second.listeners.push_back(listener);
    listenerLinks[listener] = link_id;
    return 0;
}

C3NET_API uint32_t c3net_connect_p2p(int32_t link_id, const char* identity)
{
    auto found = links.find(link_id);
    if (found == links.end()) return 0;
    SteamNetworkingIdentity peer;
    if (!peer.ParseString(identity)) return 0;
    auto* signaling = c3net::CreateSignaling(link_id, peer);
    HSteamNetConnection connection = Sockets()->ConnectP2PCustomSignaling(signaling, &peer, 0, 0, nullptr);
    if (connection == k_HSteamNetConnection_Invalid) return 0;
    Link& link = found->second;
    return RegisterConnection(link_id, link, connection) ? connection : 0;
}

C3NET_API int32_t c3net_signal_received(int32_t link_id, const void* data, int32_t length)
{
    if (links.find(link_id) == links.end() || length <= 0) return -1;
    c3net::SignalContext context(link_id);
    return Sockets()->ReceivedP2PCustomSignal(data, length, &context) ? 0 : -1;
}

C3NET_API int32_t c3net_next_signal(int32_t link_id, char* peer, int32_t peer_capacity, uint8_t* data,
    int32_t capacity)
{
    return c3net::NextSignal(link_id, peer, peer_capacity, data, capacity);
}

C3NET_API int32_t c3net_route(uint32_t connection, char* identity, int32_t identity_capacity, char* address,
    int32_t address_capacity)
{
    SteamNetConnectionInfo_t info;
    if (!Sockets()->GetConnectionInfo(connection, &info)) return -1;
    if (identity_capacity > 0) std::snprintf(identity, identity_capacity, "%s", IdentityString(info.m_identityRemote).c_str());
    if (address_capacity > 0)
    {
        char text[SteamNetworkingIPAddr::k_cchMaxString];
        info.m_addrRemote.ToString(text, sizeof(text), true);
        std::snprintf(address, address_capacity, "%s", text);
    }

    return info.m_nFlags;
}

C3NET_API int32_t c3net_send(uint32_t connection, int32_t lane, int32_t flags, const void* data, int32_t length)
{
    if (length < 0) return k_EResultInvalidParam;
    SteamNetworkingMessage_t* message = Utils()->AllocateMessage(length);
    std::memcpy(message->m_pData, data, static_cast<size_t>(length));
    message->m_conn = connection;
    message->m_nFlags = flags;
    message->m_idxLane = static_cast<uint16>(lane);
    int64 result = 0;
    Sockets()->SendMessages(1, &message, &result, true);
    return result < 0 ? static_cast<int32_t>(-result) : k_EResultOK;
}

C3NET_API void c3net_flush(uint32_t connection)
{
    Sockets()->FlushMessagesOnConnection(connection);
}

C3NET_API int32_t c3net_set_send_rate(uint32_t connection, int32_t min_bytes_per_second, int32_t max_bytes_per_second)
{
    ISteamNetworkingUtils* utils = Utils();
    bool set = utils->SetConnectionConfigValueInt32(connection, k_ESteamNetworkingConfig_SendRateMin, min_bytes_per_second) &&
        utils->SetConnectionConfigValueInt32(connection, k_ESteamNetworkingConfig_SendRateMax, max_bytes_per_second);
    return set ? 0 : -1;
}

C3NET_API void c3net_close(uint32_t connection, int32_t reason, int32_t linger)
{
    Forget(connection);
    Sockets()->CloseConnection(connection, reason, nullptr, linger != 0);
}

C3NET_API int32_t c3net_poll(int32_t link_id, c3net_event* events, int32_t capacity)
{
    Sockets()->RunCallbacks();
    auto found = links.find(link_id);
    if (found == links.end()) return 0;
    Link& link = found->second;
    int32_t count = 0;
    while (count < capacity && !link.events.empty())
    {
        events[count++] = link.events.front();
        link.events.pop_front();
    }

    return count;
}

C3NET_API int32_t c3net_receive(int32_t link_id, uint8_t* buffer, int32_t offset, int32_t capacity, int32_t* end,
    int32_t* required_capacity)
{
    *end = offset;
    *required_capacity = 0;
    auto found = links.find(link_id);
    if (found == links.end()) return 0;
    Link& link = found->second;
    int32_t count = 0;
    while (true)
    {
        if (link.pendingNext == link.pending.size())
        {
            link.pending.clear();
            link.pendingNext = 0;
            SteamNetworkingMessage_t* batch[64];
            int received = Sockets()->ReceiveMessagesOnPollGroup(link.group, batch, 64);
            if (received <= 0) break;
            link.pending.assign(batch, batch + received);
        }

        SteamNetworkingMessage_t* message = link.pending[link.pendingNext];
        int32_t size = 12 + message->m_cbSize;
        if (offset + size > capacity)
        {
            if (count == 0) *required_capacity = size;
            break;
        }

        uint32_t header[3] = { message->m_conn, message->m_idxLane, static_cast<uint32_t>(message->m_cbSize) };
        std::memcpy(buffer + offset, header, 12);
        std::memcpy(buffer + offset + 12, message->m_pData, static_cast<size_t>(message->m_cbSize));
        offset += size;
        ++count;
        message->Release();
        ++link.pendingNext;
    }

    *end = offset;
    return count;
}

C3NET_API int32_t c3net_stats_get(uint32_t connection, c3net_stats* stats)
{
    // With more than one lane, only the lanes' queue times are estimated:
    // the last lane to drain is the connection's.
    auto owner = connectionLinks.find(connection);
    int laneCount = owner == connectionLinks.end() ? 0 : static_cast<int>(links[owner->second].priorities.size());
    SteamNetConnectionRealTimeLaneStatus_t lanes[C3NET_MAX_LANES];
    SteamNetConnectionRealTimeStatus_t status;
    if (Sockets()->GetConnectionRealTimeStatus(connection, &status, laneCount, laneCount > 0 ? lanes : nullptr) !=
        k_EResultOK)
        return -1;
    if (laneCount > 1)
    {
        status.m_usecQueueTime = 0;
        for (int lane = 0; lane < laneCount; ++lane)
            status.m_usecQueueTime = std::max(status.m_usecQueueTime, lanes[lane].m_usecQueueTime);
    }

    stats->ping_ms = status.m_nPing;
    stats->quality_local = status.m_flConnectionQualityLocal;
    stats->quality_remote = status.m_flConnectionQualityRemote;
    stats->out_packets_per_second = status.m_flOutPacketsPerSec;
    stats->out_bytes_per_second = status.m_flOutBytesPerSec;
    stats->in_packets_per_second = status.m_flInPacketsPerSec;
    stats->in_bytes_per_second = status.m_flInBytesPerSec;
    stats->send_rate_bytes_per_second = status.m_nSendRateBytesPerSecond;
    stats->pending_unreliable = status.m_cbPendingUnreliable;
    stats->pending_reliable = status.m_cbPendingReliable;
    stats->sent_unacked_reliable = status.m_cbSentUnackedReliable;
    stats->queue_time_us = status.m_usecQueueTime;
    return 0;
}

C3NET_API int32_t c3net_next_log(char* line, int32_t capacity)
{
    std::lock_guard<std::mutex> lock(logMutex);
    if (logLines.empty() || capacity <= 0) return 0;
    std::string next = std::move(logLines.front());
    logLines.pop_front();
    return std::snprintf(line, capacity, "%s", next.c_str());
}

}
