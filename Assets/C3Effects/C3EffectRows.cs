// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Lua;
using C3Objects;
using C3Assets;
using C3Materials;
using UnityEngine;

namespace C3Effects
{
    [C3LuaRecord(Columns = true)]
    internal struct C3EffectGroupRow
    {
        public string EffectName { get; set; }
        public IReadOnlyList<C3EffectChildRow> LibEffects { get; set; }
        // Added to every child's Position.
        public C3EffectVectorRow EffectOffset { get; set; }
        // Pitches the host object before its children are placed.
        public float OwnerPitch { get; set; }
    }

    // Authored effect-tree vectors often set a single component.
    [C3LuaRecord(Columns = true)]
    internal struct C3EffectVectorRow
    {
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        public readonly Vector3 Value => new(X, Y, Z);
    }

    // One AxisAlignedToCamAng row: yaws in [X, Y) map linearly onto turns
    // from Z to W, in degrees, as the original looks the turn up.
    [C3LuaRecord(Columns = true)]
    internal struct C3EffectAngleRow
    {
        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }
        public float W { get; set; }
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3EffectChildRow
    {
        public string SourceName { get; set; }
        public int RandMirrorU { get; set; }
        public int RandMirrorV { get; set; }
        public int RandPosition { get; set; }
        public C3EffectVectorRow RandPositionStart { get; set; }
        public C3EffectVectorRow RandPositionStop { get; set; }
        public int RandScale { get; set; }
        public C3EffectVectorRow RandScaleStart { get; set; }
        public C3EffectVectorRow RandScaleStop { get; set; }
        public int RandAnimation { get; set; }
        public int RandFrameRate { get; set; }
        public float RandFrameRateStart { get; set; }
        public float RandFrameRateStop { get; set; }
        public int RandPixelRatio { get; set; }
        public float RandPixelRatioStart { get; set; }
        public float RandPixelRatioStop { get; set; }
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3EffectSourceRow
    {
        public string LibSourceName { get; set; }
        public string LibManagerName { get; set; }
        // A trail is a strip its projectile draws; any other source is a sprite.
        public bool IsTrail { get; set; }
        // Why the source's sprite or trail does not map, for whoever asks for it.
        public string Error { get; set; }
        public C3EffectSpriteRow AnimatedSprite { get; set; }
        public C3TrailDefinition Trail { get; set; }
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3EffectSpriteRow
    {
        public IReadOnlyList<C3EffectAnimationRow> Animations { get; set; }
        public string AnimationMode { get; set; }
        // End-frame actions stop a looping sprite at its last frame.
        public string OnEndFrameState { get; set; }
        public bool OnEndFrameHide { get; set; }
        public bool OnEndFrameFree { get; set; }
        public bool OnEndFrameDisable { get; set; }
        public float PixelRatio { get; set; }
        // An authored FrameRate overrides the Interval inherited from the
        // original's sprite source (musketsmoke, cannonsmoke, towersmoke).
        public float FrameRate { get; set; }
        public bool MirrorU { get; set; }
        public bool MirrorV { get; set; }
        // An axis-aligned sprite lies in its host's local X/Y plane with U
        // along local Y (AxisAlignedX 0, AxisAlignedY 1) and turns about local
        // Y by an angle looked up from its host's yaw (AxisAlignedToCamAng);
        // sources that set it False face the camera. The original's sprite
        // source defaults it to True.
        public bool AxisAligned { get; set; }
        public C3EffectAngleRow[] AxisAlignedToCamAng { get; set; }
        public float BirthTime { get; set; }
        public bool UseLifeColor { get; set; }
        public bool NoZTest { get; set; }
        // The sprite keeps its material alpha instead of its alpha envelope.
        public bool AlphaDisabled { get; set; }
        public C3EffectVectorRow Scale { get; set; }
        public float AlphaTime { get; set; }
        public float AlphaPower { get; set; }
        public float AlphaStartFactor { get; set; }
        public float AlphaEndFactor { get; set; }
        public Vector3 Position { get; set; }
        public float Rotation { get; set; }
        public Vector4 StartColor { get; set; }
        public Vector4 LifeColor { get; set; }
        public Vector4 EndColor { get; set; }
        public float StartTime { get; set; }
        public float LifeTime { get; set; }
        public float EndTime { get; set; }
        public bool TimeLoop { get; set; }
        public bool TimeLoopBackward { get; set; }
        public bool LerpScale { get; set; }
        public float StartScale { get; set; }
        public float EndScale { get; set; }
        public bool LerpRotation { get; set; }
        public float StartRotation { get; set; }
        public float EndRotation { get; set; }
        public float PolygonOffsetFactor { get; set; }
        public float PolygonOffsetUnits { get; set; }
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3EffectAnimationRow
    {
        public int StartFrame { get; set; }
        public int EndFrame { get; set; }
        public int FrameWidth { get; set; }
        public int FrameHeight { get; set; }
        public int ImageWidth { get; set; }
        public int ImageHeight { get; set; }
        public string LibMaterialName { get; set; }
        public IReadOnlyList<C3EffectUniformRow>? Uniforms { get; set; }
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3EffectUniformRow
    {
        public int UIndex { get; set; }
        public IReadOnlyList<C3EffectUniformValueRow> UValue { get; set; }
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3EffectUniformValueRow
    {
        public float X { get; set; }
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3EffectMaterialRow
    {
        public string Name { get; set; }
        public C3AssetRef<C3TextureAsset> Texture { get; set; }
        public C3MaterialBlendMode BlendingMode { get; set; }
        public C3MaterialColorRow Ambient { get; set; }
        public C3MaterialColorRow Diffuse { get; set; }
        public C3MaterialColorRow Emission { get; set; }
        public C3MaterialColorRow Specular { get; set; }
        public float Shininess { get; set; }
        public IReadOnlyList<C3EffectTextureRow> ExtraTextures { get; set; }
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3EffectTextureRow
    {
        public string LibName { get; set; }
        public int TexIndex { get; set; }
    }
}
