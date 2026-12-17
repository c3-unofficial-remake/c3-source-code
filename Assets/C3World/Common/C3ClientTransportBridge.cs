// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Entities;

namespace C3World
{
    public interface C3ClientTransportControl
    {
        bool IsConnected { get; }
        int ServerPingMilliseconds { get; }
        // Null for an in-process server or a replay: no network link to measure.
        int? NetworkPingMilliseconds { get; }
        string? TickStatistics { get; }
        void Disconnect(int peerId);
    }

    public static class C3ClientTransportBridge
    {
        public static void Register(
            World world,
            C3ClientTransportControl control)
        {
            world.GetOrCreateSystemManaged<C3ClientTransportBridgeSystem>().Control = control;
        }

        public static bool TryGet(
            World world,
            out C3ClientTransportControl? control)
        {
            control = world is { IsCreated: true }
                ? world.GetExistingSystemManaged<C3ClientTransportBridgeSystem>()?.Control
                : null;
            return control != null;
        }
    }

    // Holds a client world's transport for C3ClientTransportBridge for as
    // long as the world lives. It never updates.
    [DisableAutoCreation]
    public sealed partial class C3ClientTransportBridgeSystem : SystemBase
    {
        internal C3ClientTransportControl? Control { get; set; }

        protected override void OnCreate() => Enabled = false;

        protected override void OnUpdate()
        {
        }
    }
}
