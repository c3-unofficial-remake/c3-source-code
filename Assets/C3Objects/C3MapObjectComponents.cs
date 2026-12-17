// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;

namespace C3Objects
{
    public struct C3MapObject : IComponentData
    {
        public int SerializedIndex;
        public C3MapObjectKind Kind;
        public byte IsPlayable;
        public FixedString128Bytes BaseName;
        public FixedString64Bytes PlayerName;
    }

    public struct C3Owner : IComponentData
    {
        public int PlayerIndex;
    }

    public struct C3RenderPart : IComponentData
    {
        public Entity Root;
        public int PartIndex;
        public byte IsMain;
    }

    [MaterialProperty("_C3AnimationState")]
    public struct C3AnimationState : IComponentData
    {
        public float4 Value;

        public static C3AnimationState Initial => new()
        {
            Value = new float4(0f, 0f, 1f, 0f)
        };
    }

    [MaterialProperty("_C3AnimationBlendSource")]
    public struct C3AnimationBlendSource : IComponentData
    {
        public float4 Value;
    }

    [MaterialProperty("_C3AnimationTransition")]
    public struct C3AnimationTransition : IComponentData
    {
        public float4 Value;
    }

    // A corpse's death stages in C3AnimationClock seconds (C3CorpseStages):
    // the fade to 0.4 from x to y and to 0 from z to w. Every part has one;
    // zero, as on the living, draws it opaque and unsunk.
    [MaterialProperty("_C3CorpseFade")]
    public struct C3CorpseFade : IComponentData
    {
        public float4 Value;
    }

    // The corpse sinks from x down y per second, at most z.
    [MaterialProperty("_C3CorpseSink")]
    public struct C3CorpseSink : IComponentData
    {
        public float4 Value;
    }

}
