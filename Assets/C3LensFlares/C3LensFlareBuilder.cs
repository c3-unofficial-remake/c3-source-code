// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using C3Rendering;
using C3Runtime;
using C3Assets;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3LensFlares
{
    public static class C3LensFlareBuilder
    {
        private const float ReferenceHeight = 1080f;

        public static C3LensFlareInstance Build(
            string gameRoot,
            string mapPath,
            C3MapEnvironment environment,
            Light? sunLight)
        {
            C3MapLensFlare flare = environment.LensFlare;
            C3MapMoonLensFlare moon = environment.MoonLensFlare;
            bool buildSun = ShouldBuildSun(environment, sunLight);
            bool buildMoon = ShouldBuildMoon(environment, sunLight);
            if (!buildSun && !buildMoon)
            {
                Debug.Log(
                    $"Cossacks 3 map {Path.GetFileName(mapPath)} has no visible celestial flares");
                return new C3LensFlareInstance(
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    Array.Empty<Texture2D>());
            }

            List<Texture2D> textures = new();
            LensFlareDataSRP? sunData = null;
            GameObject? sunSource = null;
            Light? sunSourceLight = null;
            LensFlareDataSRP? moonData = null;
            GameObject? moonSource = null;
            Light? moonSourceLight = null;
            try
            {
                Light celestialLight = sunLight ??
                    throw new InvalidOperationException("Celestial flare requires a sun light");
                if (buildSun)
                {
                    C3LensFlareCatalog catalog = C3LensFlareCatalog.Load(
                        gameRoot,
                        environment.LensFlareConfiguration);
                    List<LensFlareDataElementSRP> elements = new();
                    AddElement(
                        elements,
                        textures,
                        gameRoot,
                        catalog.Glow,
                        flare.GlowScale,
                        Vector2.zero,
                        flare.TexturedSize);
                    AddElement(
                        elements,
                        textures,
                        gameRoot,
                        catalog.GlowSecondary,
                        flare.GlowSecondaryScale,
                        Vector2.zero,
                        flare.TexturedSize);
                    AddElement(
                        elements,
                        textures,
                        gameRoot,
                        catalog.Rays,
                        flare.RaysScale,
                        Vector2.zero,
                        flare.TexturedSize);
                    AddElement(
                        elements,
                        textures,
                        gameRoot,
                        catalog.Ring,
                        flare.RingScale,
                        flare.RingMultiplier,
                        flare.TexturedSize);

                    AddGeneratedSecondaries(
                        elements,
                        textures,
                        gameRoot,
                        catalog.GeneratedSecondary,
                        flare);
                    for (int index = 0; index < flare.Secondaries.Count; index++)
                    {
                        C3MapLensFlareSecondary secondary = flare.Secondaries[index];
                        AddElement(
                            elements,
                            textures,
                            gameRoot,
                            catalog.Secondaries[index],
                            secondary.Scale,
                            secondary.Multiplier,
                            flare.TexturedSize);
                    }

                    sunData = ScriptableObject.CreateInstance<LensFlareDataSRP>();
                    sunData.name = $"C3 Sun Flare {Path.GetFileNameWithoutExtension(mapPath)}";
                    sunData.elements = elements.ToArray();
                    C3GeneratedObject.Mark(sunData);
                    sunSourceLight = CreateSource(
                        celestialLight.transform.parent,
                        "C3 Sun Flare Source",
                        celestialLight.transform.rotation,
                        sunData,
                        flare.TexturedAutoDepthTest && !flare.FlareIsNotOccluded,
                        out sunSource);

                    Debug.Log(
                        $"Loaded Cossacks 3 sun flare from " +
                        $"{environment.LensFlareConfiguration} with {elements.Count} elements",
                        sunLight);
                }

                if (buildMoon)
                {
                    Texture2D disk = C3LensFlareTextureReader.Read(C3Assets.C3AssetSet.ForGameRoot(gameRoot).Named("moon disk"));
                    Texture2D glow = C3LensFlareTextureReader.Read(C3Assets.C3AssetSet.ForGameRoot(gameRoot).Named("moon glow"));
                    textures.Add(disk);
                    textures.Add(glow);
                    moonData = ScriptableObject.CreateInstance<LensFlareDataSRP>();
                    moonData.name = $"C3 Moon Flare {Path.GetFileNameWithoutExtension(mapPath)}";
                    moonData.elements = new[]
                    {
                        CreateElement(
                            glow,
                            Vector2.one * 2f,
                            Vector2.zero,
                            moon.TexturedSize),
                        CreateElement(
                            disk,
                            Vector2.one,
                            Vector2.zero,
                            moon.TexturedSize)
                    };
                    C3GeneratedObject.Mark(moonData);
                    moonSourceLight = CreateSource(
                        celestialLight.transform.parent,
                        "C3 Moon Flare Source",
                        celestialLight.transform.rotation,
                        moonData,
                        moon.TexturedAutoDepthTest,
                        out moonSource);

                    Debug.Log(
                        $"Loaded Cossacks 3 moon disk with native size {moon.TexturedSize}",
                        moonSource);
                }

                foreach (Texture2D texture in textures)
                {
                    C3GeneratedObject.Mark(texture);
                }

                return new C3LensFlareInstance(
                    sunSource,
                    sunSourceLight,
                    sunData,
                    moonSource,
                    moonSourceLight,
                    moonData,
                    textures);
            }
            catch
            {
                if (sunSource != null) C3GeneratedObject.Destroy(sunSource);
                if (sunData != null) C3GeneratedObject.Destroy(sunData);
                if (moonSource != null) C3GeneratedObject.Destroy(moonSource);
                if (moonData != null) C3GeneratedObject.Destroy(moonData);
                foreach (Texture2D texture in textures)
                {
                    C3GeneratedObject.Destroy(texture);
                }

                throw;
            }
        }

        private static bool ShouldBuildSun(C3MapEnvironment environment, Light? sunLight)
        {
            C3MapLensFlare flare = environment.LensFlare;
            return environment.Core.Visible &&
                sunLight != null &&
                sunLight.enabled &&
                flare.Textured &&
                flare.TexturedVisible;
        }

        private static bool ShouldBuildMoon(C3MapEnvironment environment, Light? sunLight)
        {
            return environment.Core.Visible &&
                sunLight != null &&
                environment.MoonLensFlare.TexturedVisible;
        }

        private static Light CreateSource(
            Transform parent,
            string name,
            Quaternion rotation,
            LensFlareDataSRP data,
            bool useOcclusion,
            out GameObject source)
        {
            source = new GameObject(name);
            source.transform.SetParent(parent, worldPositionStays: false);
            source.transform.rotation = rotation;
            Light sourceLight = source.AddComponent<Light>();
            sourceLight.type = LightType.Directional;
            sourceLight.enabled = false;
            LensFlareComponentSRP component = source.AddComponent<LensFlareComponentSRP>();
            component.intensity = 1f;
            component.scale = 1f;
            component.allowOffScreen = false;
            component.attenuationByLightShape = false;
            component.radialScreenAttenuationCurve = AnimationCurve.Constant(0f, 1f, 1f);
            component.useOcclusion = useOcclusion;
            component.environmentOcclusion = false;
            component.lensFlareData = data;
            C3GeneratedObject.Mark(component);
            C3GeneratedObject.MarkHierarchy(source);
            return sourceLight;
        }

        private static void AddGeneratedSecondaries(
            List<LensFlareDataElementSRP> elements,
            List<Texture2D> textures,
            string gameRoot,
            C3LensFlareImage image,
            C3MapLensFlare flare)
        {
            if (image.Disabled || flare.TexturedSecondaryCount == 0)
            {
                return;
            }

            Texture2D texture = ReadTexture(gameRoot, image);
            textures.Add(texture);
            System.Random random = new(flare.TexturedSeed);
            for (int index = 0; index < flare.TexturedSecondaryCount; index++)
            {
                float multiplier = (float)random.NextDouble();
                elements.Add(CreateElement(
                    texture,
                    flare.SecondariesScale,
                    new Vector2(multiplier, multiplier),
                    flare.TexturedSize));
            }
        }

        private static void AddElement(
            List<LensFlareDataElementSRP> elements,
            List<Texture2D> textures,
            string gameRoot,
            C3LensFlareImage image,
            Vector2 scale,
            Vector2 multiplier,
            int texturedSize)
        {
            if (image.Disabled)
            {
                return;
            }

            Texture2D texture = ReadTexture(gameRoot, image);
            textures.Add(texture);
            elements.Add(CreateElement(texture, scale, multiplier, texturedSize));
        }

        private static Texture2D ReadTexture(string gameRoot, C3LensFlareImage image)
        {
            return ReadTexture(gameRoot, image.Path);
        }

        private static Texture2D ReadTexture(string gameRoot, string imagePath)
        {
            return C3LensFlareTextureReader.Read(C3Assets.C3AssetSet.ForGameRoot(gameRoot).File(imagePath));
        }

        private static LensFlareDataElementSRP CreateElement(
            Texture2D texture,
            Vector2 scale,
            Vector2 multiplier,
            int texturedSize)
        {
            bool atSource = multiplier == Vector2.zero;
            return new LensFlareDataElementSRP
            {
                visible = true,
                localIntensity = 1f,
                flareType = SRPLensFlareType.Image,
                lensFlareTexture = texture,
                blendMode = SRPLensFlareBlendMode.Additive,
                tintColorType = SRPLensFlareColorType.Constant,
                tint = Color.white,
                modulateByLightColor = false,
                uniformScale = texturedSize * 10f / ReferenceHeight,
                sizeXY = scale,
                preserveAspectRatio = false,
                position = atSource ? 0f : 0.5f,
                translationScale = atSource ? Vector2.one : multiplier,
                allowMultipleElement = false,
                autoRotate = false
            };
        }
    }

    public sealed class C3LensFlareInstance
    {
        private GameObject? source;
        private Light? sourceLight;
        private LensFlareDataSRP? data;
        private GameObject? moonSource;
        private Light? moonSourceLight;
        private LensFlareDataSRP? moonData;
        private readonly IReadOnlyList<Texture2D> textures;

        internal C3LensFlareInstance(
            GameObject? source,
            Light? sourceLight,
            LensFlareDataSRP? data,
            GameObject? moonSource,
            Light? moonSourceLight,
            LensFlareDataSRP? moonData,
            IReadOnlyList<Texture2D> textures)
        {
            this.source = source;
            this.sourceLight = sourceLight;
            this.data = data;
            this.moonSource = moonSource;
            this.moonSourceLight = moonSourceLight;
            this.moonData = moonData;
            this.textures = textures;
        }

        public Light? SourceLight => sourceLight;

        public Light? MoonSourceLight => moonSourceLight;

        public void Destroy()
        {
            if (source != null) C3GeneratedObject.Destroy(source);
            source = null;
            sourceLight = null;
            if (data != null) C3GeneratedObject.Destroy(data);
            data = null;
            if (moonSource != null) C3GeneratedObject.Destroy(moonSource);
            moonSource = null;
            moonSourceLight = null;
            if (moonData != null) C3GeneratedObject.Destroy(moonData);
            moonData = null;
            foreach (Texture2D texture in textures)
            {
                C3GeneratedObject.Destroy(texture);
            }
        }
    }
}
