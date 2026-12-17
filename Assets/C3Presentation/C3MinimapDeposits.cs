// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Gameplay;
using C3UI.Screens.UnitControl;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using C3Replication;

namespace C3Presentation
{
    // Deposits are public, stationary environment objects. Their marker mesh
    // changes on research, view, claim or membership changes, never on
    // camera/fog updates. A player sees every deposit with Geology, as the
    // original; a spectator's full view sees the free ones, and a held mine
    // as its owner's building marker, which a cross would cover.
    internal sealed class C3MinimapDeposits : IDisposable
    {
        private enum View : byte { None, Geology, Full }

        private readonly World world;
        private readonly C3MinimapState state;
        private readonly float mapSize;
        private readonly EntityQuery deposits;
        private readonly EntityQuery viewer;
        private NativeList<C3MinimapObject> markers = new(Allocator.Persistent);
        private View shown;
        private int depositOrder = -1;
        private uint claimVersion;

        public C3MinimapDeposits(World world, C3MinimapState state, float mapSize)
        {
            this.world = world;
            this.state = state;
            this.mapSize = mapSize;
            deposits = world.EntityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3ResourceDeposit>(), ComponentType.ReadOnly<LocalTransform>());
            viewer = world.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3LocalPlayer>());
        }

        public void Refresh()
        {
            if (!world.IsCreated) return;
            EntityManager entities = world.EntityManager;
            View view = viewer.TryGetSingleton(out C3LocalPlayer local) && local.IsSpectator && !local.PrimarySlot.IsValid
                ? View.Full
                : C3ClientReplicationReceiveSystem.LocalEconomyOf(entities)?.Player.Geology == true
                    ? View.Geology
                    : View.None;
            // A combined query version also changes when unrelated units with
            // LocalTransform spawn or despawn. Only deposits invalidate this layer.
            int order = view != View.None ? entities.GetComponentOrderVersion<C3ResourceDeposit>() : -1;
            uint claims = view == View.Full ? ClaimVersion() : 0;
            if (shown == view && depositOrder == order && claimVersion == claims) return;
            shown = view;
            depositOrder = order;
            claimVersion = claims;
            markers.Clear();
            if (view != View.None)
            {
                using NativeArray<LocalTransform> transforms = deposits
                    .ToComponentDataArray<LocalTransform>(Allocator.Temp);
                using NativeArray<C3ResourceDeposit> claimed = deposits
                    .ToComponentDataArray<C3ResourceDeposit>(Allocator.Temp);
                for (int index = 0; index < transforms.Length; index++)
                {
                    if (view == View.Full && claimed[index].ClaimedByEntityId != 0) continue;
                    markers.Add(new C3MinimapObject(math.saturate(transforms[index].Position.xz / mapSize + 0.5f)));
                }
            }

            state.Deposits = markers.AsArray().AsReadOnly();
            state.NotifyChanged(C3MinimapLayers.Deposits);
        }

        private uint ClaimVersion()
        {
            ComponentTypeHandle<C3ResourceDeposit> handle = world.EntityManager.GetComponentTypeHandle<C3ResourceDeposit>(true);
            using NativeArray<ArchetypeChunk> chunks = deposits.ToArchetypeChunkArray(Allocator.Temp);
            uint version = 0;
            foreach (ArchetypeChunk chunk in chunks)
                version = math.max(version, chunk.GetChangeVersion(ref handle));
            return version;
        }

        public void Dispose()
        {
            state.Deposits = default;
            state.NotifyChanged(C3MinimapLayers.Deposits);
            markers.Dispose();
            if (world.IsCreated)
            {
                deposits.Dispose();
                viewer.Dispose();
            }
        }
    }
}
