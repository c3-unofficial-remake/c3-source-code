// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Materials;
using C3Assets;
using C3Runtime;
using UnityEngine;

namespace C3Rendering
{
    [Serializable]
    internal sealed class C3SceneRenderSettings
    {
        [SerializeField] private C3EnvironmentPalette? palette;

        [SerializeField] private C3EnvironmentLight? light;

        [NonSerialized] private C3Process process = null!;
        [NonSerialized] private string gameRoot = string.Empty;
        [NonSerialized] private C3MapEnvironment? environment;
        [NonSerialized] private C3MapRenderSelection renderSelection;
        [NonSerialized] private C3Assets.C3AssetSet? catalog;
        [SerializeField] private int randomizedLightHour;
        // The script maps random palette zero to one, giving palette one twice the probability.
        [SerializeField] private int randomizedColorTable;

        [field: SerializeField]
        internal C3LightingStyle LightingStyle { get; private set; }

        internal DateTime ResolveEnvironmentDateTime(DateTime dateTime) =>
            LightingStyle == C3LightingStyle.MGraphics
                ? dateTime.Date.AddHours(randomizedLightHour)
                : dateTime;

        public C3EnvironmentLight Light => light ?? throw new InvalidOperationException(
            "Scene render settings have not loaded a light.");

        [field: SerializeField]
        public int ColorTableIndex { get; private set; }

        [field: SerializeField]
        public int PostEffectIndex { get; private set; }

        [field: SerializeField]
        public Color LightModelAmbient { get; private set; }

        // The view's light over the palette (C3SkyLight), which the
        // appearance globals carry.
        [field: NonSerialized]
        internal C3SkyLight SkyLight { get; set; } = C3SkyLight.Noon;

        // While set, the light is a clear noon's from the map's own light
        // (Daylight).
        [field: NonSerialized]
        internal bool Daylit { get; private set; }

        // The light of a clear noon until disposed, whatever the hour and
        // the weather: for a capture that keeps its picture (the minimap).
        internal IDisposable Daylight()
        {
            C3SkyLight shown = SkyLight;
            SkyLight = C3SkyLight.Noon;
            Daylit = true;
            return new Undo(() =>
            {
                Daylit = false;
                SkyLight = shown;
            });
        }

        private sealed class Undo : IDisposable
        {
            private Action? undo;

            public Undo(Action undo) => this.undo = undo;

            public void Dispose()
            {
                undo?.Invoke();
                undo = null;
            }
        }

        [field: SerializeField]
        public Color DayLightAmbient { get; private set; }

        [field: SerializeField]
        public Color DayLightDiffuse { get; private set; }

        [field: SerializeField]
        public Color DayLightSpecular { get; private set; }

        [field: SerializeField]
        public Color MoonLightAmbient { get; private set; }

        [field: SerializeField]
        public Color MoonLightDiffuse { get; private set; }

        [field: SerializeField]
        public Color MoonLightSpecular { get; private set; }

        [field: SerializeField]
        public Color ShadowColor { get; private set; }

        [field: SerializeField]
        public Color SkyDomeHorizon { get; private set; }

        [field: SerializeField]
        public Color SkyDomeTop { get; private set; }

        [field: SerializeField]
        public Color CloudColor { get; private set; }

        [field: SerializeField]
        public float SpaceHeightScale { get; private set; }

        [field: SerializeField]
        public Vector3 SunPosition { get; private set; }

        [field: SerializeField]
        public Color TerrainAmbient { get; private set; }

        [field: SerializeField]
        public Color TerrainDiffuse { get; private set; }

        [field: SerializeField]
        public bool PostProcessingEnabled { get; private set; }

        [field: SerializeField]
        public float BlurOffset { get; private set; }

        [field: SerializeField]
        public int BlurPasses { get; private set; }

        [field: SerializeField]
        public int HdrPasses { get; private set; }

        [field: SerializeField]
        public float ToneHdrIntensity { get; private set; }

        [field: SerializeField]
        public float ToneBrightMax { get; private set; }

        [field: SerializeField]
        public Color ToneColor { get; private set; }

        [field: SerializeField]
        public float BlurOpacity { get; private set; }

        [field: SerializeField]
        public Color HdrFilterColor { get; private set; }

        [field: SerializeField]
        public Vector4 HdrFilterRange { get; private set; }

        [field: SerializeField]
        public bool ContrastEnabled { get; private set; }

        [field: SerializeField]
        public float Brightness { get; private set; }

        [field: SerializeField]
        public float Saturation { get; private set; }

        [field: SerializeField]
        public float Contrast { get; private set; }

        [field: SerializeField]
        public Vector3 AverageLuminance { get; private set; }

        [field: SerializeField]
        public float AfterBlur { get; private set; }

        [field: SerializeField]
        public float VignetteInner { get; private set; }

        [field: SerializeField]
        public float VignetteOuter { get; private set; }

        [field: SerializeField]
        public float VignetteAdjust { get; private set; }

        [field: SerializeField]
        public bool DepthOfFieldEnabled { get; private set; }

        [field: SerializeField]
        public float DepthOfFieldFocus { get; private set; }

        [field: SerializeField]
        public float DepthOfFieldNearRange { get; private set; }

        [field: SerializeField]
        public float DepthOfFieldFarRange { get; private set; }

        [field: SerializeField]
        public float SsaoDepthMultiplier { get; private set; }

        [field: SerializeField]
        public float SsaoDepthTolerance { get; private set; }

        [field: SerializeField]
        public float SsaoCap { get; private set; }

        [field: SerializeField]
        public float SsaoMultiplier { get; private set; }

        [field: SerializeField]
        public float SsaoRange { get; private set; }

        [field: SerializeField]
        public float SsaoToneHdrMultiplier { get; private set; }

        [field: SerializeField]
        public Color SsaoColor { get; private set; }

        [field: SerializeField]
        public bool SsaoEnabled { get; private set; }

        [field: SerializeField]
        public bool FxaaEnabled { get; private set; }

        internal DateTime InitialDateTime => environment?.DateTime.ToDateTime() ??
            throw new InvalidOperationException(
                "Scene render settings have not loaded an environment.");

        internal C3GraphicsSettings Graphics => process.Graphics;

        public float EffectiveToneHdrIntensity => ToneHdrIntensity *
            (Graphics.ScreenSpaceAmbientOcclusionEnabled
                ? SsaoToneHdrMultiplier
                : 1f);

        internal static C3SceneRenderSettings Load(
            C3Process process,
            string gameRoot,
            C3MapEnvironment environment,
            C3MapRenderSelection selection)
        {
            C3SceneRenderSettings settings = new()
            {
                process = process,
                gameRoot = gameRoot,
                environment = environment,
                renderSelection = selection,
                randomizedLightHour = UnityEngine.Random.Range(0, 2) == 0 ? 10 : 20,
                randomizedColorTable = UnityEngine.Random.Range(0, 3) == 2 ? 3 : 2
            };
            settings.LoadAssets(
                C3Assets.C3AssetSet.ForActiveGameRoot(process, gameRoot),
                environment.DateTime.ToDateTime());

            return settings;
        }

        internal bool HasAssetChanges()
        {
            return catalog?.HasAssetChanges(process) == true;
        }

        internal void ReloadAssets(DateTime dateTime)
        {
            LoadAssets(C3Assets.C3AssetSet.ForActiveGameRoot(process, gameRoot), dateTime);
        }

        internal void ApplyEnvironmentAppearance(DateTime dateTime)
        {
            C3EnvironmentPalette sourcePalette = palette ?? throw new InvalidOperationException(
                "Environment palette has not been loaded.");
            DateTime at = ResolveEnvironmentDateTime(dateTime);
            C3EnvironmentAppearance appearance = sourcePalette.Resolve(at);
            // The blend looks in view weigh in, each its share of the weight so far.
            float weighed = 1f;
            for (int index = 0; index < blendWeights.Length; index++)
                weighed -= blendWeights[index];
            weighed = Math.Max(weighed, 0f);
            for (int index = 0; index < blendWeights.Length; index++)
            {
                if (blendWeights[index] <= 0f) continue;
                weighed += blendWeights[index];
                appearance = C3EnvironmentAppearance.Lerp(appearance, blendLooks[index].Palette.Resolve(at),
                    blendWeights[index] / weighed);
            }
            ColorTableIndex = sourcePalette.SelectedTableIndex;
            LightModelAmbient = appearance.Ambient;
            DayLightAmbient = appearance.LightAmbient;
            DayLightDiffuse = appearance.LightDiffuse;
            DayLightSpecular = appearance.LightSpecular;
            MoonLightAmbient = appearance.MoonAmbient;
            MoonLightDiffuse = appearance.MoonDiffuse;
            MoonLightSpecular = appearance.MoonSpecular;
            ShadowColor = appearance.ShadowColor;
            SkyDomeHorizon = appearance.SkyDomeHorizon;
            SkyDomeTop = appearance.SkyDomeTop;
            CloudColor = appearance.CloudColor;
            SpaceHeightScale = appearance.SpaceHeightScale;
        }

        internal void SetSunPosition(Vector3 sourcePosition)
        {
            if (LightingStyle != C3LightingStyle.MGraphics) SunPosition = sourcePosition;
        }

        private void LoadEnvironmentColors(
            C3Assets.C3AssetSet catalog,
            int storedTableIndex,
            DateTime dateTime)
        {
            palette = C3EnvironmentPalette.Load(catalog, storedTableIndex);
            ApplyEnvironmentAppearance(dateTime);
        }

        private void LoadAssets(C3Assets.C3AssetSet activeCatalog, DateTime dateTime)
        {
            C3MapEnvironment sourceEnvironment = environment ?? throw new InvalidOperationException(
                "Scene render settings have not loaded an environment.");
            catalog = activeCatalog;
            LightingStyle = process.Settings.Current.LightingStyle;
            C3Assets.C3AssetData mapped = activeCatalog.Of("environment");
            light = sourceEnvironment.MainLight ?? LoadDefaultLight(mapped);
            SunPosition = Light.Position;
            // MGraphics chooses light0/light1 (10:00/20:00, clock stopped) once per map.
            // Keep the choice across overlay reloads and settings changes.
            int colorTable = LightingStyle == C3LightingStyle.MGraphics
                ? renderSelection.ColorTableIndex == 7 ? 5 : randomizedColorTable
                : renderSelection.ColorTableIndex;
            LoadEnvironmentColors(
                activeCatalog,
                colorTable,
                dateTime);
            if (LightingStyle == C3LightingStyle.MGraphics)
            {
                C3MapCelestialOrbit moon = sourceEnvironment.Core.Moon;
                bool moonVisible = randomizedLightHour >= moon.SunriseHour || randomizedLightHour < moon.DawnHour;
                SunPosition = sourceEnvironment.Core.Sun.CalculateOrbitPosition(randomizedLightHour);
                Vector3 sourcePosition = moonVisible ? moon.CalculateOrbitPosition(randomizedLightHour) : SunPosition;
                light = new C3EnvironmentLight(
                    moonVisible ? MoonLightAmbient : DayLightAmbient, light.ConstantAttenuation,
                    moonVisible ? MoonLightDiffuse : DayLightDiffuse, light.LinearAttenuation,
                    light.QuadraticAttenuation, light.LightStyle, light.Shining,
                    moonVisible ? MoonLightSpecular : DayLightSpecular, light.SpotCutoff,
                    new Vector4(sourcePosition.x, sourcePosition.y, sourcePosition.z, 1f),
                    light.SpotDirection, light.SpotExponent, light.Name);
            }
            LoadTerrainMaterial(mapped);
            LoadPostProcessing(mapped, renderSelection.PostEffectIndex);
            C3RenderProfileRow profile = mapped.RenderProfile;
            FxaaEnabled = profile.FxaaEnabled;
            SsaoEnabled = profile.SsaoEnabled;
        }

        private void LoadTerrainMaterial(C3Assets.C3AssetData catalog)
        {
            C3Objects.C3ObjectMaterialRow material = catalog.TerrainReference;
            TerrainAmbient = material.Ambient.Color;
            TerrainDiffuse = material.Diffuse.Color;
        }

        private void LoadPostProcessing(
            C3Assets.C3AssetData catalog,
            int selectedIndex)
        {
            C3PostEffectsRow effects = catalog.PostEffects;
            if (effects.Items.Count == 0)
            {
                throw new InvalidOperationException(
                    "Cossacks post-effect library is empty");
            }

            int defaultIndex = Math.Clamp(
                effects.CurrentHDRIndex,
                0,
                effects.Items.Count - 1);
            PostEffectIndex = selectedIndex >= 0 && selectedIndex < effects.Items.Count
                ? selectedIndex
                : defaultIndex;
            postEffects = effects;
            ApplyPostEffects();
        }

        // The post effects as the looks in view weigh (SetBlendWeights):
        // numbers and colours blended, switches the heaviest look's.
        private void ApplyPostEffects()
        {
            C3PostEffectsRow effects = postEffects ?? throw new InvalidOperationException(
                "Scene render settings have not loaded post effects.");
            C3PostEffectRow effect = effects.Items[PostEffectIndex];
            int heaviest = -1;
            float own = 1f;
            for (int index = 0; index < blendWeights.Length; index++)
            {
                own -= blendWeights[index];
                if (blendWeights[index] > (heaviest < 0 ? 0f : blendWeights[heaviest])) heaviest = index;
            }
            C3PostEffectRow switches = heaviest >= 0 && blendWeights[heaviest] > own
                ? effects.Items[blendLooks[heaviest].PostEffect] : effect;
            float Mix(Func<C3PostEffectRow, float> value)
            {
                float sum = value(effect) * Math.Max(own, 0f);
                for (int index = 0; index < blendWeights.Length; index++)
                    sum += value(effects.Items[blendLooks[index].PostEffect]) * blendWeights[index];
                return sum;
            }
            Color Tint(Func<C3PostEffectRow, Color> value)
            {
                Color sum = value(effect) * Math.Max(own, 0f);
                for (int index = 0; index < blendWeights.Length; index++)
                    sum += value(effects.Items[blendLooks[index].PostEffect]) * blendWeights[index];
                return sum;
            }
            PostProcessingEnabled = switches.Enabled;
            BlurOffset = Mix(row => row.BlurOffset);
            BlurPasses = Math.Clamp(switches.BlurNumPasses, 0, 16);
            HdrPasses = Math.Clamp(switches.HdrNumPasses, 0, 16);
            ToneHdrIntensity = Mix(row => row.ToneHdrIntensity);
            ToneBrightMax = Math.Max(Mix(row => row.ToneBrightMax), float.Epsilon);
            ToneColor = Tint(row => row.ToneColor.Color);
            BlurOpacity = Mix(row => row.BlurOpacity);
            HdrFilterColor = Tint(row => row.HdrFilterColor.Color);
            HdrFilterRange = new Vector4(
                Mix(row => row.HdrFilterStart),
                Mix(row => row.HdrFilterEnd),
                Mix(row => row.HdrSmoothStart),
                Mix(row => row.HdrSmoothEnd));
            ContrastEnabled = switches.ContrastEnabled;
            Brightness = Mix(row => row.Brightness);
            Saturation = Mix(row => row.Saturation);
            Contrast = Mix(row => row.Contrast);
            AverageLuminance = new Vector3(
                Mix(row => row.AverageLuminanceRed),
                Mix(row => row.AverageLuminanceGreen),
                Mix(row => row.AverageLuminanceBlue));
            AfterBlur = Mix(row => row.AfterBlur);
            VignetteInner = Mix(row => row.VignetteInner);
            VignetteOuter = Mix(row => row.VignetteOuter);
            VignetteAdjust = Mix(row => row.VignetteAdjust);
            DepthOfFieldEnabled = switches.DepthOfFieldEnabled;
            DepthOfFieldFocus = Mix(row => row.DepthOfFieldFocus);
            DepthOfFieldNearRange = Mix(row => row.DepthOfFieldNearRange);
            DepthOfFieldFarRange = Mix(row => row.DepthOfFieldFarRange);
            SsaoDepthMultiplier = Mix(row => row.SsaoDepthMultiplier);
            SsaoDepthTolerance = Mix(row => row.SsaoDepthTolerance);
            SsaoCap = Mix(row => row.SsaoCap);
            SsaoMultiplier = Mix(row => row.SsaoMultiplier);
            SsaoRange = Mix(row => row.SsaoRange);
            SsaoToneHdrMultiplier = Mix(row => row.SsaoToneHdrMultiplier);
            SsaoColor = Tint(row => row.SsaoColor.Color);
        }

        [NonSerialized] private C3PostEffectsRow? postEffects;
        // Where a map's ground shows other seasons than its own, their looks
        // (palette and post effect) and how much each weighs on the view; the
        // map's own look weighs the rest.
        [NonSerialized] private (C3EnvironmentPalette Palette, int PostEffect)[] blendLooks =
            Array.Empty<(C3EnvironmentPalette, int)>();
        [NonSerialized] private float[] blendWeights = Array.Empty<float>();

        internal void SetBlendLooks(System.Collections.Generic.IReadOnlyList<C3MapRenderSelection> looks)
        {
            C3Assets.C3AssetSet assets = catalog ?? throw new InvalidOperationException(
                "Scene render settings have not loaded their assets.");
            C3PostEffectsRow effects = postEffects ?? throw new InvalidOperationException(
                "Scene render settings have not loaded post effects.");
            blendLooks = new (C3EnvironmentPalette, int)[looks.Count];
            for (int index = 0; index < looks.Count; index++)
                blendLooks[index] = (C3EnvironmentPalette.Load(assets, looks[index].ColorTableIndex),
                    Math.Clamp(looks[index].PostEffectIndex, 0, effects.Items.Count - 1));
            blendWeights = new float[looks.Count];
        }

        // Each blend look's weight on the view (SetBlendLooks), at most 1 in
        // all; false when they are as they were.
        internal bool SetBlendWeights(System.Collections.Generic.IReadOnlyList<float> weights)
        {
            bool changed = false;
            for (int index = 0; index < blendWeights.Length; index++)
            {
                float weight = index < weights.Count ? Mathf.Clamp01(weights[index]) : 0f;
                changed |= Math.Abs(weight - blendWeights[index]) > 0.0005f;
                blendWeights[index] = weight;
            }
            if (changed && postEffects != null) ApplyPostEffects();
            return changed;
        }

        private static C3EnvironmentLight LoadDefaultLight(
            C3Assets.C3AssetData catalog)
        {
            C3DefaultLightRow light = catalog.DefaultLight;
            return new C3EnvironmentLight(
                light.Ambient.Color,
                light.ConstantAttenuation,
                light.Diffuse.Color,
                light.LinearAttenuation,
                light.QuadraticAttenuation,
                (byte)light.LightStyle,
                light.Shining,
                light.Specular.Color,
                light.SpotCutoff,
                light.Position.Vector,
                light.SpotDirection.Vector,
                light.SpotExponent,
                light.Name);
        }
    }
}
