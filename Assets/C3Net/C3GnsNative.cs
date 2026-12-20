// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Runtime.InteropServices;

namespace C3Net
{
    // P/Invoke into c3net (Native/c3net), the C ABI over GameNetworkingSockets.
    // Buffers are byte arrays, pinned by the marshaller without a copy.
    internal static class C3GnsNative
    {
        private const string Library = "c3net";

        public const int SendUnreliable = 0;
        public const int SendNoNagle = 1;
        public const int SendReliable = 8;
        public const int ResultOk = 1;
        public const int EventConnected = 1;
        public const int EventClosed = 2;
        // c3net_event: connection, kind, end reason, then a 128-byte description.
        public const int EventBytes = 12 + 128;
        public const int MessageHeaderBytes = 12;

        [StructLayout(LayoutKind.Sequential)]
        public struct Stats
        {
            public int PingMilliseconds;
            public float QualityLocal;
            public float QualityRemote;
            public float OutPacketsPerSecond;
            public float OutBytesPerSecond;
            public float InPacketsPerSecond;
            public float InBytesPerSecond;
            public int SendRateBytesPerSecond;
            public int PendingUnreliable;
            public int PendingReliable;
            public int SentUnackedReliable;
            public long QueueTimeMicroseconds;
        }

        [DllImport(Library, EntryPoint = "c3net_init")]
        public static extern int Init(byte[] error, int errorCapacity);

        [DllImport(Library, EntryPoint = "c3net_shutdown")]
        public static extern void Shutdown();

        // ESteamNetworkingConfigValue: the simulated network conditions.
        public const int ConfigFakePacketLossSend = 2;
        public const int ConfigFakePacketLagSend = 4;
        public const int ConfigFakePacketReorderSend = 6;
        public const int ConfigFakePacketReorderTime = 8;
        public const int ConfigFakeRateLimitSendRate = 42;
        public const int ConfigFakePacketJitterSendAvg = 53;
        public const int ConfigFakePacketJitterSendMax = 54;
        public const int ConfigFakePacketJitterSendPct = 55;
        public const int ConfigRecvBufferSize = 47;
        public const int ConfigRecvBufferMessages = 48;

        [DllImport(Library, EntryPoint = "c3net_set_config")]
        public static extern int SetConfig(int key, float value);

        [DllImport(Library, EntryPoint = "c3net_link_create")]
        public static extern int LinkCreate(int laneCount, int[] priorities, ushort[] weights);

        [DllImport(Library, EntryPoint = "c3net_link_destroy")]
        public static extern void LinkDestroy(int link);

        [DllImport(Library, EntryPoint = "c3net_listen")]
        public static extern int Listen(
            int link,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string address,
            ushort port,
            out ushort boundPort);

        [DllImport(Library, EntryPoint = "c3net_connect")]
        public static extern uint Connect(int link, [MarshalAs(UnmanagedType.LPUTF8Str)] string address, ushort port);

        [DllImport(Library, EntryPoint = "c3net_send")]
        public static extern int Send(uint connection, int lane, int flags, byte[] data, int length);

        [DllImport(Library, EntryPoint = "c3net_flush")]
        public static extern void Flush(uint connection);

        [DllImport(Library, EntryPoint = "c3net_set_send_rate")]
        public static extern int SetSendRate(uint connection, int minBytesPerSecond, int maxBytesPerSecond);

        [DllImport(Library, EntryPoint = "c3net_close")]
        public static extern void Close(uint connection, int reason, int linger);

        [DllImport(Library, EntryPoint = "c3net_poll")]
        public static extern int Poll(int link, byte[] events, int capacity);

        [DllImport(Library, EntryPoint = "c3net_receive")]
        public static extern int Receive(
            int link,
            byte[] buffer,
            int offset,
            int capacity,
            out int end,
            out int requiredCapacity);

        [DllImport(Library, EntryPoint = "c3net_stats_get")]
        public static extern int GetStats(uint connection, out Stats stats);

        [DllImport(Library, EntryPoint = "c3net_identity")]
        public static extern int Identity(byte[] identity, int capacity);

        [DllImport(Library, EntryPoint = "c3net_set_ice")]
        public static extern void SetIce(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string stun,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string turn,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string turnUsers,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string turnPasswords);

        [DllImport(Library, EntryPoint = "c3net_listen_p2p")]
        public static extern int ListenPeers(int link);

        [DllImport(Library, EntryPoint = "c3net_connect_p2p")]
        public static extern uint ConnectPeer(int link, [MarshalAs(UnmanagedType.LPUTF8Str)] string identity);

        [DllImport(Library, EntryPoint = "c3net_signal_received")]
        public static extern int SignalReceived(int link, byte[] data, int length);

        [DllImport(Library, EntryPoint = "c3net_next_signal")]
        public static extern int NextSignal(int link, byte[] peer, int peerCapacity, byte[] data, int capacity);

        [DllImport(Library, EntryPoint = "c3net_route")]
        public static extern int Route(
            uint connection,
            byte[] identity,
            int identityCapacity,
            byte[] address,
            int addressCapacity);

        [DllImport(Library, EntryPoint = "c3net_next_log")]
        public static extern int NextLog(byte[] line, int capacity);
    }
}
