// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using C3World;

namespace C3Objects
{
    public enum C3SelectionGroup : byte
    {
        LandUnit,
        Ship,
        Building
    }

    public enum C3SelectionHighlightStyle : byte
    {
        Unit,
        Hidden,
        BuildingSmallSoft,
        BuildingSmallStrong,
        BuildingLargeSoft,
        BuildingLargeStrong
    }

    public struct C3Selectable : IComponentData
    {
        public C3SelectionGroup Group;
        public C3SelectionHighlightStyle HighlightStyle;
        public byte IsWall;
        public float3 LocalBoundsCenter;
        public float3 LocalBoundsExtents;
        // Every drawn part through any animation frame; a ship's local
        // bounds above fit only its hull.
        public float3 DrawnBoundsCenter;
        public float3 DrawnBoundsExtents;
        public byte UsesCustomSpaceBounds;
        public float2 CustomSpaceBoundsMinimum;
        public float2 CustomSpaceBoundsMaximum;
        public byte UsesCustomRayBounds;
        public float3 CustomRayBoundsMinimum;
        public float3 CustomRayBoundsMaximum;
        public byte UsesCustomRayTransform;
        public float3 CustomRaySceneScale;
        public float4x4 CustomRayLocalMatrix;
        public byte CollisionDetectionEnabled;
        public FixedString64Bytes CountryId;
        public FixedString128Bytes TypeId;
    }

    // C3SelectionSystem is the only writer of C3Selected and C3SelectionView.
    // Other systems read them and change the selection through requests.
    public struct C3Selected : IComponentData, IEnableableComponent
    {
    }

    public struct C3SelectionView : IComponentData
    {
        // Increments whenever the selected set changes.
        public int Version;
        // Increments when a click or drag gesture picks something.
        public int ConfirmationVersion;
    }

    public enum C3SelectionRequestKind : byte
    {
        Deselect,
        // Pending Keep requests form one retained type set.
        KeepType,
        ExcludeType
    }

    [InternalBufferCapacity(0)]
    public struct C3SelectionRequest : IBufferElementData
    {
        public C3SelectionRequestKind Kind;
        public Entity Entity;
        // "squad:<id>" or "<owner>/<country>/<type>", as in the UnitControl roster.
        public FixedString128Bytes TypeKey;
    }
}
