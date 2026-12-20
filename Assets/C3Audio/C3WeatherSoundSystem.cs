// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using System.Threading.Tasks;
using C3Presentation;
using C3Runtime;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace C3Audio
{
    // The rain over the view's ground and the thunder that follows each
    // strike, on the ambient bus.
    [DisableAutoCreation]
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [UpdateAfter(typeof(C3PrecipitationSystem))]
    internal sealed partial class C3WeatherSoundSystem : SystemBase
    {
        // How fast the rain follows the weather and the view.
        private const float RainFollow = 1.5f;

        private C3Settings settings = null!;
        private C3PrecipitationSystem precipitation = null!;
        private C3LightningSystem lightning = null!;
        private GameObject? root;
        private AudioSource? lightRain;
        private AudioSource? heavyRain;
        private C3ThunderVoices? thunder;
        private readonly List<C3Lightning.Thunder> owed = new();
        private readonly List<(Task<float[]> Samples, float Gain)> pending = new();
        private float2 rain;
        // Silent until the match shows: its first passes run behind the
        // loading screen.
        private bool active;

        internal void Configure(C3Settings playerSettings, C3PrecipitationSystem rainSystem, C3LightningSystem strikes)
        {
            settings = playerSettings;
            precipitation = rainSystem;
            lightning = strikes;
            root = C3GeneratedObject.Mark(new GameObject("C3 Weather Sounds"));
            lightRain = Loop(root, "C3RainLight");
            heavyRain = Loop(root, "C3RainHeavy");
            thunder = new C3ThunderVoices(root);
        }

        private static AudioSource Loop(GameObject root, string resource)
        {
            AudioSource source = root.AddComponent<AudioSource>();
            source.playOnAwake = false;
            source.loop = true;
            source.spatialBlend = 0f;
            source.clip = Resources.Load<AudioClip>(resource) ??
                throw new System.InvalidOperationException($"The {resource} rain loop is missing.");
            return source;
        }

        // The two rain loops' gains for the rain's strength (0 to 1), the
        // share of rain over the ground at the view's centre and the view's
        // distance from it (metres): light rain eases into heavy, an
        // equal-power crossfade, both quieter with the view further off. Each
        // loop's level sits it with the original's ambience.
        internal static float2 RainMix(float strength, float share, float distance)
        {
            const float LightLevel = 0.3f, HeavyLevel = 0.18f, Near = 45f, Far = 130f, FarGain = 0.4f;
            if (strength <= 0f || share <= 0f) return float2.zero;
            float heavy = math.smoothstep(0.25f, 0.85f, strength);
            float presence = math.smoothstep(0f, 0.3f, strength) * share * math.lerp(1f, FarGain, math.smoothstep(Near, Far, distance));
            return presence * new float2(LightLevel * math.cos(heavy * math.PI * 0.5f), HeavyLevel * math.sin(heavy * math.PI * 0.5f));
        }

        internal void SetPresentationActive(bool value) => active = value;

        protected override void OnUpdate()
        {
            if (lightRain == null || heavyRain == null || thunder == null || !active) return;
            float bus = C3AudioBusLevels.Gain(settings, C3AudioBus.Ambient);
            float2 target = RainMix(precipitation.RainStrength, precipitation.RainShare, precipitation.ViewDistance);
            rain = math.lerp(rain, target, 1f - math.exp(-UnityEngine.Time.unscaledDeltaTime * RainFollow));
            Play(lightRain, rain.x * bus);
            Play(heavyRain, rain.y * bus);

            lightning.TakeThunder(owed);
            foreach (C3Lightning.Thunder next in owed)
            {
                float gain = C3ThunderVoices.Gain(next.Distance, next.Brightness);
                uint seed = next.Shape;
                float distance = next.Distance;
                pending.Add((Task.Run(() => C3WeatherSounds.Thunder(seed, distance)), gain));
            }
            owed.Clear();
            for (int index = pending.Count - 1; index >= 0; index--)
            {
                (Task<float[]> samples, float gain) = pending[index];
                if (!samples.IsCompleted) continue;
                pending.RemoveAt(index);
                if (samples.IsFaulted)
                {
                    Debug.LogException(samples.Exception?.GetBaseException());
                    continue;
                }
                thunder.Play(samples.Result, gain, bus);
            }
            thunder.Refresh(bus);
        }

        private static void Play(AudioSource source, float volume)
        {
            source.volume = math.saturate(volume);
            if (volume < 0.002f)
            {
                if (source.isPlaying) source.Pause();
            }
            else if (!source.isPlaying) source.Play();
        }

        protected override void OnDestroy()
        {
            thunder?.Dispose();
            if (root != null) C3GeneratedObject.Destroy(root);
        }
    }

    // The voices thunder plays on: each keeps its own gain, and the ambient
    // bus applies to every one as it changes, playing or not.
    internal sealed class C3ThunderVoices : System.IDisposable
    {
        private const int Count = 3;
        // A thunder's loudness near and at the furthest heard.
        private const float Near = 0.8f, Far = 0.35f;

        private readonly AudioSource[] voices = new AudioSource[Count];
        private readonly AudioClip?[] clips = new AudioClip?[Count];
        private readonly float[] gains = new float[Count];

        public C3ThunderVoices(GameObject root)
        {
            for (int index = 0; index < Count; index++)
            {
                AudioSource voice = root.AddComponent<AudioSource>();
                voice.playOnAwake = false;
                voice.spatialBlend = 0f;
                voices[index] = voice;
            }
        }

        internal IReadOnlyList<AudioSource> Voices => voices;

        // How loud a thunder plays, by its strike's distance and brightness.
        public static float Gain(float distance, float brightness) =>
            math.lerp(Near, Far, math.saturate(distance / C3Lightning.ThunderReach)) * math.lerp(0.6f, 1f, brightness);

        public void Play(float[] samples, float gain, float bus)
        {
            int voice = 0;
            for (int index = 0; index < Count; index++)
            {
                if (!voices[index].isPlaying)
                {
                    voice = index;
                    break;
                }
                if (voices[index].time > voices[voice].time) voice = index;
            }
            AudioSource source = voices[voice];
            source.Stop();
            if (clips[voice] != null) C3GeneratedObject.Destroy(clips[voice]);
            AudioClip clip = C3GeneratedObject.Mark(AudioClip.Create("C3 thunder", samples.Length, 1, C3WeatherSounds.SampleRate, false));
            clip.SetData(samples, 0);
            clips[voice] = clip;
            gains[voice] = gain;
            source.clip = clip;
            source.volume = math.saturate(gain * bus);
            source.Play();
        }

        // The ambient bus now: a thunder already rolling follows a change of
        // the volume at once.
        public void Refresh(float bus)
        {
            for (int index = 0; index < Count; index++) voices[index].volume = math.saturate(gains[index] * bus);
        }

        public void Dispose()
        {
            foreach (AudioClip? clip in clips)
                if (clip != null) C3GeneratedObject.Destroy(clip);
        }
    }
}
