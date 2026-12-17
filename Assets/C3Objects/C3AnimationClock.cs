// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Entities;
using UnityEngine;

namespace C3Objects
{
    // The clock animated map objects play on (_C3AnimationTime in
    // C3ObjectSkinning.hlsl): the match time of the presented client world,
    // which follows the server's match speed and stands still while the match
    // is paused. Animation start times and marker lifetimes use the same
    // seconds. The world's replica graphics system sets it once per frame.
    public static class C3AnimationClock
    {
        private static readonly int TimeId = Shader.PropertyToID("_C3AnimationTime");

        // The client world's seconds; 0 before its graphics first run.
        public static float Seconds(World world) =>
            world.IsCreated &&
            world.GetExistingSystemManaged<C3Presentation.C3ReplicaEntitiesGraphicsSystem>() is { } graphics
                ? graphics.AnimationSeconds
                : 0f;

        internal static void Publish(float seconds) => Shader.SetGlobalFloat(TimeId, seconds);
    }
}
