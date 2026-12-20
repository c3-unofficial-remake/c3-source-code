// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Objects;
using C3Materials;
using C3Runtime;
using C3Assets;
using Unity.Mathematics;
using UnityEngine;

namespace C3Effects
{
    // Runtime sprite definitions come from source.pfx and its referenced defaults.
    // One catalog holds several named effects so their layers can share
    // textures and render batches.
    internal sealed class C3EffectCatalog : IDisposable
    {
        private readonly List<Texture2D> textures = new();
        private readonly List<C3EffectLayer> layers = new();
        private readonly List<float> durations = new();
        private readonly Dictionary<string, int> effects = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<int> smokeEffects = new();
        public IReadOnlyList<C3EffectLayer> Layers => layers;
        public int EffectCount => durations.Count;
        // The first effect's duration, for single-effect catalogs.
        public float MaximumDuration => durations[0];

        public float Duration(int effect) => durations[effect];

        public bool IsSmoke(int effect) => smokeEffects.Contains(effect);

        public bool TryGetEffect(string name, out int effect) => effects.TryGetValue(name, out effect);

        public static C3EffectCatalog Load(C3SettingsValues settings, string gameRoot, params string[] effectNames) =>
            LoadAsync(settings, gameRoot, null, CancellationToken.None, effectNames).GetAwaiter().GetResult();

        public static async ValueTask<C3EffectCatalog> LoadAsync(C3SettingsValues settings, string gameRoot,
            C3FrameBudget? budget, CancellationToken cancellationToken, params string[] effectNames)
        {
            var prepared = budget == null ? Prepare() : await Task.Run(Prepare, cancellationToken);
            var decodedTextures = new Dictionary<string, Task<C3DecodedObjectTexture>>(StringComparer.OrdinalIgnoreCase);
            if (budget != null)
            {
                using var workers = new SemaphoreSlim(Math.Min(4, Environment.ProcessorCount));
                try
                {
                    foreach (var layer in prepared)
                    {
                        Prefetch(layer.Material);
                        if (layer.Palette is C3EffectMaterialRow palette) Prefetch(palette);
                    }
                }
                finally
                {
                    await Task.WhenAll(decodedTextures.Values);
                }

                void Prefetch(C3EffectMaterialRow material)
                {
                    string path = material.Texture.Path.Value ?? throw new InvalidDataException("Missing effect texture.");
                    if (decodedTextures.ContainsKey(path)) return;
                    decodedTextures.Add(path, C3ObjectTextureReader.DecodeAsync(settings,
                        C3AssetSet.ForGameRoot(gameRoot).File(path), TextureWrapMode.Clamp, FilterMode.Bilinear,
                        true, cancellationToken, workers, budget?.Progress).AsTask());
                }
            }
            var loadedTextures = new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);
            C3EffectCatalog result = new();
            try
            {
                foreach (string name in effectNames)
                {
                    result.effects.Add(name, result.durations.Count);
                    result.durations.Add(0);
                }
                foreach (var layer in prepared)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Texture2D texture = await LoadTexture(layer.Material);
                    Texture2D? palette = layer.Palette is C3EffectMaterialRow paletteDefinition
                        ? await LoadTexture(paletteDefinition) : null;
                    if (budget != null) await budget.YieldIfExceededAsync(cancellationToken);
                    using var creation = C3LoadProfiler.Measure(budget?.Progress, "preload/Unity effect layer creation");
                    C3EffectLayer realized = layer.Create(texture, palette);
                    result.layers.Add(realized);
                    if (realized.Data.IsSmoke)
                        result.smokeEffects.Add(realized.Effect);
                    result.durations[realized.Effect] = Mathf.Max(result.durations[realized.Effect], realized.MaximumDuration);
                }
                return result;
            }
            catch { result.Dispose(); throw; }

            async ValueTask<Texture2D> LoadTexture(C3EffectMaterialRow material)
            {
                string path = material.Texture.Path.Value ?? throw new InvalidDataException("Missing effect texture.");
                if (!loadedTextures.TryGetValue(path, out Texture2D texture))
                {
                    string resolved = C3AssetSet.ForGameRoot(gameRoot).File(path);
                    if (budget == null)
                    {
                        texture = C3ObjectTextureReader.Read(settings, resolved, TextureWrapMode.Clamp, FilterMode.Bilinear, true);
                    }
                    else
                    {
                        C3DecodedObjectTexture decoded = await decodedTextures[path];
                        await budget.YieldIfExceededAsync(cancellationToken);
                        texture = C3ObjectTextureReader.Realize(decoded, settings, budget.Progress);
                        decodedTextures.Remove(path);
                    }
                    C3GeneratedObject.Mark(texture);
                    loadedTextures.Add(path, texture);
                    result.textures.Add(texture);
                }
                return texture;
            }

            List<(C3EffectMaterialRow Material, C3EffectMaterialRow? Palette,
                Func<Texture2D, Texture2D?, C3EffectLayer> Create)> Prepare()
            {
                using var timing = C3LoadProfiler.Measure(budget?.Progress, "preload/worker effect parse");
                C3AssetData data = C3AssetSet.ForGameRoot(gameRoot, budget?.Progress).Of("effects");
                Dictionary<string, C3EffectSourceRow> sources = new(StringComparer.OrdinalIgnoreCase);
                foreach (C3EffectSourceRow source in data.EffectSources) sources.Add(source.LibSourceName, source);
                Dictionary<string, C3EffectMaterialRow> materials = new(StringComparer.OrdinalIgnoreCase);
                foreach (C3EffectMaterialRow material in data.EffectMaterials) materials.Add(material.Name, material);
                var layers = new List<(C3EffectMaterialRow, C3EffectMaterialRow?, Func<Texture2D, Texture2D?, C3EffectLayer>)>();
                for (int effectIndex = 0; effectIndex < effectNames.Length; effectIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string effectName = effectNames[effectIndex];
                    C3EffectGroupRow? group = null;
                    foreach (C3EffectGroupRow candidate in data.Effects)
                    {
                        if (candidate.EffectName == effectName) group = candidate;
                    }
                    if (group is not C3EffectGroupRow effect)
                    {
                        throw new InvalidDataException($"Unknown native effect {effectName}.");
                    }
                    foreach (C3EffectChildRow child in effect.LibEffects)
                    {
                        AddLayers(effect, effectIndex, child);
                    }
                }
                return layers;

                void AddLayers(C3EffectGroupRow effect, int effectIndex, C3EffectChildRow child)
                {
                    // Trail children (firearrowtrail) are strips drawn by their projectile.
                    C3EffectSourceRow source = sources[child.SourceName];
                    if (source.IsTrail) return;
                    if (source.Error != null) throw new InvalidDataException(source.Error);
                    C3EffectSpriteRow sprite = source.AnimatedSprite;
                    if (sprite.Animations.Count == 0 || sprite.PixelRatio <= 0 || sprite.FrameRate <= 0)
                    {
                        throw new InvalidDataException($"Invalid sprite animation {child.SourceName}.");
                    }
                    int shaderId = source.LibManagerName switch
                    {
                        "aspriteshader29" => 29,
                        "aspriteshader30" => 30,
                        "aspriteshader31" => 31,
                        _ => throw new InvalidDataException($"Unsupported effect manager {source.LibManagerName}.")
                    };
                    bool loop = sprite.AnimationMode switch
                    {
                        "samLoop" => string.IsNullOrEmpty(sprite.OnEndFrameState) && !sprite.OnEndFrameHide &&
                            !sprite.OnEndFrameFree && !sprite.OnEndFrameDisable,
                        "samPlayOnce" => false,
                        _ => throw new InvalidDataException($"Unsupported animation mode {sprite.AnimationMode}.")
                    };
                    for (int variant = 0; variant < sprite.Animations.Count; variant++)
                    {
                        C3EffectAnimationRow animation = sprite.Animations[variant];
                        // shaders.lib defaults: randMax=4, randStep=1, randBias=0.
                        // Shader 29 samples colour and has no packed channel.
                        int channel = 0;
                        int channelCount = shaderId == 29 ? 1 : 4;
                        int channelStep = 1;
                        int biasIndex = shaderId == 30 ? 5 : 4;
                        foreach (C3EffectUniformRow uniform in shaderId == 29
                                     ? Array.Empty<C3EffectUniformRow>()
                                     : animation.Uniforms ?? Array.Empty<C3EffectUniformRow>())
                        {
                            if (uniform.UIndex == biasIndex)
                                channel = checked((int)uniform.UValue[0].X);
                            if (uniform.UIndex == biasIndex - 1)
                                channelStep = checked((int)uniform.UValue[0].X);
                            if (uniform.UIndex == biasIndex - 2)
                                channelCount = Mathf.Max(1, checked((int)uniform.UValue[0].X));
                        }
                        if (channel < 0 || channelStep < 0 || channel + (channelCount - 1) * channelStep > 3 || animation.FrameWidth <= 0 ||
                            // Sheets may pad past the last whole column (musketsparks: 12 x 170 of 2048).
                            animation.FrameHeight <= 0 || animation.StartFrame < 0 ||
                            animation.EndFrame < animation.StartFrame || animation.EndFrame >=
                            animation.ImageWidth / animation.FrameWidth * (animation.ImageHeight / animation.FrameHeight))
                        {
                            throw new InvalidDataException($"Invalid packed effect atlas {child.SourceName}.");
                        }
                        C3EffectMaterialRow material = materials[animation.LibMaterialName];
                        C3EffectMaterialRow? palette = null;
                        if (shaderId == 30)
                        {
                            foreach (C3EffectTextureRow extra in material.ExtraTextures)
                                if (extra.TexIndex == 1) palette = materials[extra.LibName];
                            if (palette == null) throw new InvalidDataException($"Missing fire palette for {child.SourceName}.");
                        }
                        int selectedVariant = variant;
                        layers.Add((material, palette, (texture, paletteTexture) => new C3EffectLayer(
                            source, child, selectedVariant, loop, channel, channelCount, channelStep,
                            material, texture, paletteTexture, shaderId == 29, effectIndex,
                            effect.EffectOffset.Value, effect.OwnerPitch)));
                    }
                }

            }
        }

        public void Dispose()
        {
            foreach (Texture2D texture in textures) C3GeneratedObject.Destroy(texture);
            textures.Clear();
            layers.Clear();
            durations.Clear();
            effects.Clear();
            smokeEffects.Clear();
        }
    }

    internal sealed class C3EffectLayer
    {
        public C3EffectLayer(C3EffectSourceRow source, C3EffectChildRow child, int variant, bool loop,
            int channel, int channelCount, int channelStep, C3EffectMaterialRow material, Texture2D texture,
            Texture2D? palette, bool plain = false, int effect = 0, Vector3 effectOffset = default, float ownerPitch = 0)
        {
            Plain = plain;
            Effect = effect;
            EffectOffset = effectOffset;
            OwnerPitch = ownerPitch;
            Name = source.LibSourceName;
            Sprite = source.AnimatedSprite;
            Animation = Sprite.Animations[variant];
            Child = child;
            Variant = variant;
            Material = material;
            Loop = loop;
            Channel = channel;
            Texture = texture;
            Palette = palette;
            Data = new C3EffectLayerData(this, channelCount, channelStep);
        }

        public string Name { get; }
        // The original's shader 29 samples the texture colour; 30 and 31 read a packed channel.
        public bool Plain { get; }
        public int Effect { get; }
        public Vector3 EffectOffset { get; }
        public float OwnerPitch { get; }
        public C3EffectSpriteRow Sprite { get; }
        public C3EffectAnimationRow Animation { get; }
        public C3EffectChildRow Child { get; }
        public int Variant { get; }
        public C3EffectMaterialRow Material { get; }
        public bool Loop { get; }
        public int Channel { get; }
        public Texture2D Texture { get; }
        public Texture2D? Palette { get; }
        public bool Additive => Material.BlendingMode == C3MaterialBlendMode.Additive;
        public C3EffectLayerData Data { get; }

        public float MaximumDuration => Loop ? float.PositiveInfinity : Sprite.BirthTime +
            (Animation.EndFrame - Animation.StartFrame + 1) /
            Mathf.Max(1, Sprite.FrameRate + Mathf.Min(0, Child.RandFrameRateStart, Child.RandFrameRateStop));

        public int SampleChannel(uint seed) => Data.SampleChannel(seed);

        public bool SelectVariant(uint seed) => Data.SelectVariant(seed);

        public bool MirrorU(uint seed) => Data.MirrorU(seed);

        public Vector2 Scale(uint seed) => Data.Scale(seed);

        public float PixelRatio(uint seed) => Data.PixelRatio(seed);

        public bool Sample(float age, out int frame, out Color color, out float scale, out float rotation, uint seed = 0)
        {
            bool visible = Data.Sample(age, seed, out frame, out float4 tint, out scale, out rotation);
            color = new Color(tint.x, tint.y, tint.z, tint.w);
            return visible;
        }
    }

    // A layer's rows as plain values, sampled in the renderer's Burst job.
    // The arithmetic keeps that of the Mathf and Vector calls it replaced:
    // Lerp clamps its parameter, rounding goes to even.
    internal struct C3EffectLayerData
    {
        public int Effect;
        public bool IsSmoke;
        public int Variant;
        public int VariantCount;
        public int StartFrame;
        public int EndFrame;
        public int FrameWidth;
        public int FrameHeight;
        public int ImageWidth;
        public int ImageHeight;
        public bool Loop;
        public int Channel;
        public int ChannelCount;
        public int ChannelStep;
        public float DiffuseAlpha;
        public bool AxisAligned;
        // Quaternion.AngleAxis(-ownerpitch, right), by columns.
        public float3x3 Pitch;
        public float3 SpritePosition;
        public float3 SpriteScale;
        public float SpritePixelRatio;
        public bool SpriteMirrorU;
        public bool SpriteMirrorV;
        public float FrameRate;
        public float BirthTime;
        public bool UseLifeColor;
        public bool AlphaDisabled;
        public float AlphaTime;
        public float AlphaPower;
        public float AlphaStartFactor;
        public float AlphaEndFactor;
        public float Rotation;
        public float4 StartColor;
        public float4 LifeColor;
        public float4 EndColor;
        public float StartTime;
        public float LifeTime;
        public float EndTime;
        public bool TimeLoop;
        public bool TimeLoopBackward;
        public bool LerpScale;
        public float StartScale;
        public float EndScale;
        public bool LerpRotation;
        public float StartRotation;
        public float EndRotation;
        public int RandMirrorU;
        public int RandMirrorV;
        public int RandPosition;
        public float3 RandPositionStart;
        public float3 RandPositionStop;
        public int RandScale;
        public float3 RandScaleStart;
        public float3 RandScaleStop;
        public int RandAnimation;
        public int RandFrameRate;
        public float RandFrameRateStart;
        public float RandFrameRateStop;
        public int RandPixelRatio;
        public float RandPixelRatioStart;
        public float RandPixelRatioStop;

        public C3EffectLayerData(C3EffectLayer layer, int channelCount, int channelStep)
        {
            C3EffectSpriteRow sprite = layer.Sprite;
            C3EffectAnimationRow animation = layer.Animation;
            C3EffectChildRow child = layer.Child;
            Quaternion pitch = Quaternion.AngleAxis(-layer.OwnerPitch, Vector3.right);
            Effect = layer.Effect;
            IsSmoke = layer.Name.Contains("smoke", StringComparison.OrdinalIgnoreCase);
            Variant = layer.Variant;
            VariantCount = sprite.Animations.Count;
            StartFrame = animation.StartFrame;
            EndFrame = animation.EndFrame;
            FrameWidth = animation.FrameWidth;
            FrameHeight = animation.FrameHeight;
            ImageWidth = animation.ImageWidth;
            ImageHeight = animation.ImageHeight;
            Loop = layer.Loop;
            Channel = layer.Channel;
            ChannelCount = channelCount;
            ChannelStep = channelStep;
            DiffuseAlpha = layer.Material.Diffuse.Alpha;
            AxisAligned = sprite.AxisAligned;
            Pitch = new float3x3(pitch * Vector3.right, pitch * Vector3.up, pitch * Vector3.forward);
            SpritePosition = sprite.Position + layer.EffectOffset;
            SpriteScale = sprite.Scale.Value;
            SpritePixelRatio = sprite.PixelRatio;
            SpriteMirrorU = sprite.MirrorU;
            SpriteMirrorV = sprite.MirrorV;
            FrameRate = sprite.FrameRate;
            BirthTime = sprite.BirthTime;
            UseLifeColor = sprite.UseLifeColor;
            AlphaDisabled = sprite.AlphaDisabled;
            AlphaTime = sprite.AlphaTime;
            AlphaPower = sprite.AlphaPower;
            AlphaStartFactor = sprite.AlphaStartFactor;
            AlphaEndFactor = sprite.AlphaEndFactor;
            Rotation = sprite.Rotation;
            StartColor = sprite.StartColor;
            LifeColor = sprite.LifeColor;
            EndColor = sprite.EndColor;
            StartTime = sprite.StartTime;
            LifeTime = sprite.LifeTime;
            EndTime = sprite.EndTime;
            TimeLoop = sprite.TimeLoop;
            TimeLoopBackward = sprite.TimeLoopBackward;
            LerpScale = sprite.LerpScale;
            StartScale = sprite.StartScale;
            EndScale = sprite.EndScale;
            LerpRotation = sprite.LerpRotation;
            StartRotation = sprite.StartRotation;
            EndRotation = sprite.EndRotation;
            RandMirrorU = child.RandMirrorU;
            RandMirrorV = child.RandMirrorV;
            RandPosition = child.RandPosition;
            RandPositionStart = child.RandPositionStart.Value;
            RandPositionStop = child.RandPositionStop.Value;
            RandScale = child.RandScale;
            RandScaleStart = child.RandScaleStart.Value;
            RandScaleStop = child.RandScaleStop.Value;
            RandAnimation = child.RandAnimation;
            RandFrameRate = child.RandFrameRate;
            RandFrameRateStart = child.RandFrameRateStart;
            RandFrameRateStop = child.RandFrameRateStop;
            RandPixelRatio = child.RandPixelRatio;
            RandPixelRatioStart = child.RandPixelRatioStart;
            RandPixelRatioStop = child.RandPixelRatioStop;
        }

        public readonly int SampleChannel(uint seed) =>
            Channel + (int)math.floor(RandomValue(seed, 0) * ChannelCount) * ChannelStep;

        public readonly bool SelectVariant(uint seed) => Variant == (RandAnimation == 0 ? 0 :
            (int)math.round(RandomValue(seed, RandAnimation) * (VariantCount - 1)));

        public readonly bool MirrorU(uint seed) => RandMirrorU == 0 ? SpriteMirrorU :
            RandomValue(seed, RandMirrorU) >= 0.5f;

        public readonly bool MirrorV(uint seed) => RandMirrorV == 0 ? SpriteMirrorV :
            RandomValue(seed, RandMirrorV) >= 0.5f;

        // The sprite centre in its host's frame for one emitter: ownerpitch
        // turns the host before its children are placed, the original's pitch lifting
        // the host's forward (-Up) toward its Direction.
        public readonly float3 LocalCenter(uint seed)
        {
            float3 local = SpritePosition + (RandPosition == 0
                ? float3.zero
                : Lerp(RandPositionStart, RandPositionStop, RandomValue(seed, RandPosition)));
            return Pitch.c0 * local.x + Pitch.c1 * local.y + Pitch.c2 * local.z;
        }

        // Quad width and height factors from the source Scale plus its random offset.
        public readonly float2 Scale(uint seed) => (SpriteScale + (RandScale == 0 ? float3.zero
            : Lerp(RandScaleStart, RandScaleStop, RandomValue(seed, RandScale)))).xy;

        public readonly float PixelRatio(uint seed) => SpritePixelRatio + (RandPixelRatio == 0 ? 0 :
            math.round(Lerp(RandPixelRatioStart, RandPixelRatioStop, RandomValue(seed, RandPixelRatio))));

        // Effect-tree keys reuse one random value across the paired fire/smoke layers.
        private static float RandomValue(uint seed, int key)
        {
            Unity.Mathematics.Random random = Unity.Mathematics.Random.CreateFromIndex(
                math.hash(new uint2(seed, (uint)key)) % uint.MaxValue);
            return random.NextFloat();
        }

        public readonly bool Sample(float age, uint seed, out int frame, out float4 color, out float scale,
            out float rotation)
        {
            float time = age - BirthTime;
            int count = EndFrame - StartFrame + 1;
            float rate = FrameRate + (RandFrameRate == 0 ? 0 :
                Lerp(RandFrameRateStart, RandFrameRateStop, RandomValue(seed, RandFrameRate)));
            int elapsedFrames = (int)math.floor(math.max(0, time) * rate);
            frame = StartFrame + (Loop ? elapsedFrames % count : math.min(elapsedFrames, count - 1));
            float duration = StartTime + LifeTime + EndTime;
            float cycle = math.max(0, time);
            if (duration > 0)
            {
                cycle = TimeLoopBackward ? PingPong(cycle, duration) :
                    TimeLoop ? cycle % duration : math.min(cycle, duration);
            }
            float startProgress = StartTime > 0 ? math.saturate(cycle / StartTime) : 1;
            float endProgress = EndTime > 0 ? math.saturate((cycle - StartTime - LifeTime) / EndTime) : 1;
            float4 tint = cycle < StartTime && StartTime > 0
                ? Lerp(StartColor, LifeColor, cycle / StartTime)
                : cycle < StartTime + LifeTime ? LifeColor
                : Lerp(LifeColor, EndColor, EndTime > 0 ? (cycle - StartTime - LifeTime) / EndTime : 1);
            // The material's diffuse alpha is the sprite's opacity, which the
            // alpha envelope scales.
            color = UseLifeColor ? tint : new float4(1, 1, 1, DiffuseAlpha);
            if (AlphaDisabled)
            {
                color.w = DiffuseAlpha;
            }
            else if (AlphaTime > 0)
            {
                float progress = math.pow(math.saturate(time / AlphaTime), AlphaPower);
                color.w *= Lerp(AlphaStartFactor, AlphaEndFactor, progress);
            }
            scale = LerpScale
                ? cycle < StartTime ? Lerp(StartScale, 1, startProgress) : Lerp(1, EndScale, endProgress)
                : 1;
            rotation = LerpRotation
                ? cycle < StartTime ? Lerp(StartRotation, 0, startProgress) : Lerp(0, EndRotation, endProgress)
                : Rotation;
            return time >= 0 && (Loop || elapsedFrames < count);
        }

        private static float Lerp(float a, float b, float t) => a + (b - a) * math.saturate(t);

        private static float3 Lerp(float3 a, float3 b, float t) => a + (b - a) * math.saturate(t);

        private static float4 Lerp(float4 a, float4 b, float t) => a + (b - a) * math.saturate(t);

        // Mathf.PingPong.
        private static float PingPong(float t, float length)
        {
            float doubled = length * 2;
            t = math.clamp(t - math.floor(t / doubled) * doubled, 0, doubled);
            return length - math.abs(t - length);
        }
    }
}
