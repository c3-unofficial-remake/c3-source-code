// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Materials;
using C3Objects;
using C3Runtime;
using C3Assets;
using C3Lua;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Effects
{
    // The original's trailbullet sources (bullettrail, firearrowtrail, fragtrail) and
    // the camera-facing strip material they share.
    internal static class C3TrailSource
    {
        public static C3TrailDefinition Load(C3AssetSet sections, string name)
        {
            foreach (C3EffectSourceRow source in sections.Of("effects").EffectSources)
            {
                if (source.LibSourceName != name) continue;
                if (source.Error != null) throw new InvalidDataException(source.Error);
                C3TrailDefinition definition = source.Trail;
                if (definition.TimeLimit <= 0 || definition.MarkWidth <= 0 ||
                    definition.VertLimit < 4 || definition.MarkStyle != "msFaceCamera")
                    throw new InvalidDataException($"The native {name} trail source is invalid.");
                return definition;
            }
            throw new InvalidDataException($"The native {name} trail source is missing.");
        }

        public static async ValueTask<(Material Material, Texture2D Texture)> CreateMaterialAsync(string gameRoot,
            C3AssetSet sections, C3TrailDefinition definition, C3FrameBudget? budget, CancellationToken cancellationToken)
        {
            var prepared = budget == null ? Decode() : await Task.Run(Decode, cancellationToken);
            if (budget != null) await budget.YieldIfExceededAsync(cancellationToken);
            Shader shader = Shader.Find("C3/Fragment Trail") ??
                throw new InvalidDataException("The fragment trail shader is unavailable.");
            var texture = C3GeneratedObject.Mark(new Texture2D(prepared.Width, prepared.Height,
                TextureFormat.RGBA32, false, true)
            {
                name = "C3 " + definition.LibMaterialName, wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            });
            texture.SetPixels32(prepared.Pixels);
            texture.Apply(false, true);
            Material material = C3GeneratedObject.Mark(new Material(shader) { name = "C3 " + definition.LibMaterialName });
            material.SetTexture("_MainTex", texture);
            material.SetInt("_DstBlend", (int)(prepared.Source.BlendingMode == C3MaterialBlendMode.Additive
                ? BlendMode.One : BlendMode.OneMinusSrcAlpha));
            material.SetInt("_ZTest", (int)(definition.ZTest ? CompareFunction.LessEqual : CompareFunction.Always));
            material.SetInt("_ZWrite", definition.ZWrite ? 1 : 0);
            return (material, texture);

            (int Width, int Height, Color32[] Pixels, C3EffectMaterialRow Source) Decode()
            {
                C3EffectMaterialRow? sourceMaterial = null;
                foreach (C3EffectMaterialRow candidate in sections.Of("effects").EffectMaterials)
                {
                    if (candidate.Name == definition.LibMaterialName) sourceMaterial = candidate;
                }
                if (sourceMaterial is not C3EffectMaterialRow source)
                    throw new InvalidDataException($"The native {definition.LibMaterialName} trail material is missing.");
                C3DecodedBitmap bitmap = C3BitmapReader.ReadBmp(
                    sections.File(source.Texture.Path), C3BitmapOrigin.BottomLeft);
                Color32[] pixels = new Color32[bitmap.Pixels.Length];
                for (int index = 0; index < pixels.Length; index++)
                {
                    C3Rgba32 pixel = bitmap.Pixels[index];
                    pixels[index] = new Color32(pixel.R, pixel.G, pixel.B, pixel.A);
                }
                return (bitmap.Width, bitmap.Height, pixels, source);
            }
        }
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3TrailDefinition
    {
        public int VertLimit { get; set; }
        public float TimeLimit { get; set; }
        public float MinDistance { get; set; }
        public float Alpha { get; set; }
        public bool AlphaFade { get; set; }
        public float UVScale { get; set; }
        public string MarkStyle { get; set; }
        public float MarkWidth { get; set; }
        public bool ZWrite { get; set; }
        public bool ZTest { get; set; }
        public string LibMaterialName { get; set; }
        public bool UseDiff { get; set; }
        public Vector4 Diffuse { get; set; }
    }
}
