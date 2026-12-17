// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

// c3net: the C3 transport over GameNetworkingSockets.
//
// A thin C ABI for P/Invoke: no callbacks into the caller, batched receive,
// connection status changes queued per link. A link is one owner of
// connections (a match server, a match client, a lobby host or client); its
// connections share one poll group. Everything runs on the caller's thread.
#ifndef C3NET_H
#define C3NET_H

#include <stdint.h>

#if defined(_WIN32)
#define C3NET_API __declspec(dllexport)
#else
#define C3NET_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

#define C3NET_MAX_LANES 8
#define C3NET_SEND_RELIABLE 8

enum c3net_event_kind
{
    C3NET_EVENT_CONNECTED = 1,
    // The peer closed the connection, or it failed (timeout, unreachable).
    // The handle stays valid until c3net_close.
    C3NET_EVENT_CLOSED = 2
};

typedef struct c3net_event
{
    uint32_t connection;
    int32_t kind;
    int32_t end_reason;
    char description[128];
} c3net_event;

typedef struct c3net_stats
{
    int32_t ping_ms;
    float quality_local;
    float quality_remote;
    float out_packets_per_second;
    float out_bytes_per_second;
    float in_packets_per_second;
    float in_bytes_per_second;
    int32_t send_rate_bytes_per_second;
    int32_t pending_unreliable;
    int32_t pending_reliable;
    int32_t sent_unacked_reliable;
    int64_t queue_time_us;
} c3net_stats;

// Initialises the library once per process (reference counted). Returns 0,
// or -1 with a message in error. With the environment variable C3NET_VERBOSE
// set, the log includes the library's messages and ICE negotiation.
C3NET_API int32_t c3net_init(char* error, int32_t error_capacity);
C3NET_API void c3net_shutdown(void);

// Sets a process-wide GameNetworkingSockets configuration value (key is an
// ESteamNetworkingConfigValue; the library rounds the float for an int32
// value), such as the simulated network conditions. Returns 0, or -1 when the
// library refuses it.
C3NET_API int32_t c3net_set_config(int32_t key, float value);

// Sets the lanes every new connection of the link sends on.
C3NET_API int32_t c3net_link_create(int32_t lane_count, const int32_t* priorities, const uint16_t* weights);
// Closes the link's connections (without linger) and listen sockets.
C3NET_API void c3net_link_destroy(int32_t link);

// Listens on a numeric IPv4/IPv6 address (empty: every interface). Incoming
// connections are accepted. Returns 0 and the bound port, or -1.
C3NET_API int32_t c3net_listen(int32_t link, const char* address, uint16_t port, uint16_t* bound_port);
// Starts a connection; returns its handle or 0.
C3NET_API uint32_t c3net_connect(int32_t link, const char* address, uint16_t port);

// Returns the GameNetworkingSockets EResult (1 is OK).
C3NET_API int32_t c3net_send(uint32_t connection, int32_t lane, int32_t flags, const void* data, int32_t length);
C3NET_API void c3net_flush(uint32_t connection);

// Bounds the connection's send rate from now on. GameNetworkingSockets
// estimates no bandwidth: a connection sends at its initial estimate (a
// few KiB per round trip), clamped to these bounds; equal bounds fix it.
// Returns 0, or -1 for an unknown connection.
C3NET_API int32_t c3net_set_send_rate(uint32_t connection, int32_t min_bytes_per_second, int32_t max_bytes_per_second);

// Closes a connection; with linger, queued reliable messages are delivered
// first. No event is raised for a connection closed here.
C3NET_API void c3net_close(uint32_t connection, int32_t reason, int32_t linger);

// Runs the library's callbacks and copies out up to capacity queued status
// events of the link. Returns the count.
C3NET_API int32_t c3net_poll(int32_t link, c3net_event* events, int32_t capacity);
// Copies received messages of the link into buffer from offset on, each as
// [u32 connection][i32 lane][i32 length][bytes], and sets end to the offset
// after the last. Returns the number of messages; a message that does not
// fit waits for the next call, and required_capacity is set when not even
// one fits.
C3NET_API int32_t c3net_receive(int32_t link, uint8_t* buffer, int32_t offset, int32_t capacity, int32_t* end,
    int32_t* required_capacity);

// The connection's GameNetworkingSockets real-time status. queue_time_us
// estimates how long what is queued now takes to go out, over all lanes;
// INT64_MAX while the connection is not connected.
C3NET_API int32_t c3net_stats_get(uint32_t connection, c3net_stats* stats);

// Peer-to-peer connections over ICE, signaled by the caller (the central
// server relays the blobs). Every process has a random identity, set at init;
// a peer connects to that identity. Signals are opaque blobs, queued per link
// and polled, like status events.

// Copies the local identity ("str:c3-...") into identity; returns its length.
C3NET_API int32_t c3net_identity(char* identity, int32_t capacity);
// Comma-separated STUN servers ("host:port") and, optionally, TURN servers
// with their user names and passwords; empty strings clear a list.
C3NET_API void c3net_set_ice(const char* stun, const char* turn, const char* turn_users, const char* turn_passwords);
// Accepts peer-to-peer connections whose requests are passed to
// c3net_signal_received of this link. Returns 0, or -1.
C3NET_API int32_t c3net_listen_p2p(int32_t link);
// Starts a peer-to-peer connection to identity; returns its handle or 0.
C3NET_API uint32_t c3net_connect_p2p(int32_t link, const char* identity);
// Passes a signal from a peer to the library. Returns 0, or -1 when it was
// malformed or for no known connection.
C3NET_API int32_t c3net_signal_received(int32_t link, const void* data, int32_t length);
// Copies the next outgoing signal of the link and the identity of the peer
// it is for. Returns its length, 0 when there is none, or minus the required
// capacity when data is too small.
C3NET_API int32_t c3net_next_signal(int32_t link, char* peer, int32_t peer_capacity, uint8_t* data, int32_t capacity);
// Copies the peer's identity and the remote address a connection currently
// uses (cleared for a TURN route); returns its GameNetworkingSockets info
// flags (16, k_nSteamNetworkConnectionInfoFlags_Relayed: SDR or TURN), or -1.
C3NET_API int32_t c3net_route(uint32_t connection, char* identity, int32_t identity_capacity, char* address,
    int32_t address_capacity);

// Copies the next library log line, if any; returns its length or 0.
C3NET_API int32_t c3net_next_log(char* line, int32_t capacity);

#ifdef __cplusplus
}
#endif

#endif
