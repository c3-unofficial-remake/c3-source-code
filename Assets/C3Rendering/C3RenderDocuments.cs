// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using C3Materials;
using C3Lua;
using C3Assets;
using UnityEngine;

namespace C3Rendering
{
    internal readonly struct C3EnvironmentPaletteFileAsset
    {
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3EnvironmentColorsRow
    {
        public IReadOnlyList<C3AssetRef<C3EnvironmentPaletteFileAsset>> ColorTables;
        public IReadOnlyList<C3StaticEnvironmentAppearanceRow> StaticTables;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3StaticEnvironmentAppearanceRow
    {
        public C3ByteColorRow SkyDomeHorizon { get; set; }
        public C3ByteColorRow SkyDomeTop { get; set; }
        public C3ByteColorRow Ambient { get; set; }
        public C3ByteColorRow CloudColor { get; set; }

        public C3ByteColorRow LightAmbient { get; set; }

        public C3ByteColorRow LightDiffuse { get; set; }

        public C3ByteColorRow LightSpecular { get; set; }

        public C3ByteColorRow MoonAmbient { get; set; }
        public C3ByteColorRow MoonDiffuse { get; set; }
        public C3ByteColorRow MoonSpecular { get; set; }
        public C3ByteColorRow ShadowBlendingDiffuse { get; set; }
        public float SpaceHeightScale { get; set; }
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3ByteColorRow
    {
        public byte Red;
        public byte Green;
        public byte Blue;
        public byte Alpha;

        public readonly Color Color => new Color32(Red, Green, Blue, Alpha);
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3Vector4Row
    {
        public float X { get; set; }

        public float Y { get; set; }

        public float Z { get; set; }

        public float W { get; set; }

        public Vector4 Vector => new(X, Y, Z, W);
        public Color Color => new(X, Y, Z, W);
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3RenderProfileRow
    {
        public bool FxaaEnabled { get; set; }

        public bool SsaoEnabled { get; set; }
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3PostEffectsRow
    {
        public int CurrentHDRIndex { get; set; }

        public IReadOnlyList<C3PostEffectRow> Items { get; set; }
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3PostEffectRow
    {
        public bool Enabled { get; set; }

        public float BlurOffset { get; set; }

        public int BlurNumPasses { get; set; }

        public int HdrNumPasses { get; set; }

        public float ToneHdrIntensity { get; set; }

        public float ToneBrightMax { get; set; }

        public C3Vector4Row ToneColor { get; set; }

        public float BlurOpacity { get; set; }

        public C3Vector4Row HdrFilterColor { get; set; }

        public float HdrFilterStart { get; set; }

        public float HdrFilterEnd { get; set; }

        public float HdrSmoothStart { get; set; }

        public float HdrSmoothEnd { get; set; }

        public bool ContrastEnabled { get; set; }

        public float Brightness { get; set; }

        public float Saturation { get; set; }

        public float Contrast { get; set; }

        public float AverageLuminanceRed { get; set; }

        public float AverageLuminanceGreen { get; set; }

        public float AverageLuminanceBlue { get; set; }

        public float AfterBlur { get; set; }

        public float VignetteInner { get; set; }

        public float VignetteOuter { get; set; }

        public float VignetteAdjust { get; set; }

        public bool DepthOfFieldEnabled { get; set; }

        public float DepthOfFieldFocus { get; set; }

        public float DepthOfFieldNearRange { get; set; }

        public float DepthOfFieldFarRange { get; set; }

        public float SsaoDepthMultiplier { get; set; }

        public float SsaoDepthTolerance { get; set; }

        public float SsaoCap { get; set; }

        public float SsaoMultiplier { get; set; }

        public float SsaoRange { get; set; }

        public float SsaoToneHdrMultiplier { get; set; }

        public C3Vector4Row SsaoColor { get; set; }
    }

    internal enum C3LightStyle : byte
    {
        Parallel = 2
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3DefaultLightRow
    {
        public C3Objects.C3MaterialColorRow Ambient { get; set; }

        public float ConstantAttenuation { get; set; }

        public C3Objects.C3MaterialColorRow Diffuse { get; set; }

        public float LinearAttenuation { get; set; }

        public float QuadraticAttenuation { get; set; }

        public C3LightStyle LightStyle { get; set; }

        public bool Shining { get; set; }

        public C3Objects.C3MaterialColorRow Specular { get; set; }

        public float SpotCutoff { get; set; }

        public C3Vector4Row Position { get; set; }
        public C3Vector4Row SpotDirection { get; set; }

        public float SpotExponent { get; set; }

        public string Name { get; set; }
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3SkyDomeConfigurationRow
    {
        public C3Vector3Row ScaleFactor { get; set; }
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3Vector3Row
    {
        public float X { get; set; }

        public float Y { get; set; }

        public float Z { get; set; }

        public Vector3 Vector => new(X, Y, Z);
    }
}
