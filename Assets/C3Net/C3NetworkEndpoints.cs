// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace C3Net
{
    // The coordinator relays this opaque address in p2p (up to 64 characters).
    // A hosted room appends its fixed IPv4 endpoint to its ICE identity.
    internal readonly struct C3PeerEndpoint
    {
        public C3PeerEndpoint(string identity, NetworkConnectEndpoint? direct = null)
        {
            Identity = identity;
            Direct = direct;
        }

        public string Identity { get; }
        public NetworkConnectEndpoint? Direct { get; }
        public override string ToString() => Direct is { } direct ? $"{Identity}@{direct}" : Identity;

        public static C3PeerEndpoint Parse(string address)
        {
            int separator = address.IndexOf('@');
            if (separator < 0) return new C3PeerEndpoint(address);
            string identity = address[..separator];
            string endpoint = address[(separator + 1)..];
            int colon = endpoint.IndexOf(':');
            if (!identity.StartsWith("str:", StringComparison.Ordinal) || colon < 0 ||
                !IPAddress.TryParse(endpoint[..colon], out IPAddress ip) || ip.AddressFamily != AddressFamily.InterNetwork ||
                !ushort.TryParse(endpoint[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out ushort port) || port == 0)
                throw new FormatException("Invalid hosted room peer address.");
            return new C3PeerEndpoint(identity, new NetworkConnectEndpoint(ip.ToString(), port));
        }
    }

    public readonly struct NetworkListenEndpoint
    {
        public NetworkListenEndpoint(string address, ushort port)
        {
            if (!IPAddress.TryParse(address, out _))
            {
                throw new ArgumentException(
                    "The network endpoint is invalid.",
                    nameof(address));
            }

            Address = address;
            Port = port;
        }

        public string Address { get; }

        // Zero lets the operating system choose a free port.
        public ushort Port { get; }
        public bool IsValid => IPAddress.TryParse(Address, out _);
        public override string ToString() => $"{Address}:{Port}";
    }

    public readonly struct NetworkConnectEndpoint
    {
        // A peer address (C3PeerEndpoint) takes port 0: it names its peer,
        // and its fixed endpoint where it has one.
        public NetworkConnectEndpoint(string address, ushort port)
        {
            if (string.IsNullOrWhiteSpace(address) ||
                !string.Equals(address, address.Trim(), StringComparison.Ordinal) ||
                port == 0 && !IsPeer(address))
            {
                throw new ArgumentException(
                    "The network endpoint is invalid.",
                    nameof(address));
            }

            Address = address;
            Port = port;
        }

        public string Address { get; }
        public ushort Port { get; }
        public bool IsValid => !string.IsNullOrWhiteSpace(Address) && (Port != 0 || IsPeer(Address));

        private static bool IsPeer(string address) => address.StartsWith("str:", StringComparison.Ordinal);
        public override string ToString() => $"{Address}:{Port}";

        public static NetworkConnectEndpoint Loopback(ushort port) =>
            new("127.0.0.1", port);
    }
}
