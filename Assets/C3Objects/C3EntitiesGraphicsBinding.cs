// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;

namespace C3Objects
{
    public struct C3EntitiesGraphicsBinding : IComponentData
    {
        // The ground under scenery and buildings when last bound or edited.
        public float InitialGroundHeight;
        public quaternion VisualRotationOffset;
        // What the drawn model adds to the replica's root, in world space:
        // ground edited under scenery or a building since it was bound,
        // floating scenery's water, a wreck's sink, a ferry ladder's step.
        // A unit's root already stands where the server put it. Positions
        // take the root; GroundedTransform is for the drawn model.
        public float3 VisualGroundOffset;
        // The rise per metre along x and z of what a land unit stands on
        // when it is no terrain (a bridge's walkway); its ring lies on it.
        public float2 VisualGroundSlope;
        // Scenery that floats (C3ObjectCatalog.Floats): drawn at its stand
        // height (C3CombatMath.StandHeight), which water as well as ground decides.
        public bool Floats;
        // A bridge piece stands at its own height over water and ground
        // alike: ground edited under it moves it nowhere (C3BridgeRules.Height).
        public bool KeepsHeight;
        private LocalTransform? previewPose;

        // A preview is already a world-space placement. It replaces the
        // sampled pose and its terrain correction together.
        public void SetPreview(LocalTransform pose) => previewPose = pose;

        public void ClearPreview() => previewPose = null;

        public LocalTransform GroundedTransform(LocalTransform root)
        {
            if (previewPose.HasValue) root = previewPose.Value;
            else root.Position += VisualGroundOffset;
            root.Rotation = math.mul(root.Rotation, VisualRotationOffset);
            return root;
        }
    }
}
