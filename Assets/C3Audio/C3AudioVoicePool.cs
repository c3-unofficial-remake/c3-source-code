// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using UnityEngine;

namespace C3Audio
{
    internal static class C3AudioBusLevels
    {
        public static float Gain(C3Settings audio, C3AudioBus bus)
        {
            C3SettingsValues settings = audio.EffectiveAudio;
            float categoryGain = bus switch
            {
                C3AudioBus.Music => settings.MusicVolume,
                C3AudioBus.Ambient => settings.AmbientVolume,
                C3AudioBus.Sfx => settings.SoundEffectsVolume,
                C3AudioBus.Interface => settings.InterfaceVolume,
                C3AudioBus.Voice => settings.VoiceVolume,
                _ => throw new ArgumentOutOfRangeException(nameof(bus))
            };
            float authoredGain = bus == C3AudioBus.Interface ? 0.5f : 0.75f;
            return 0.75f * authoredGain * categoryGain;
        }
    }

    // World-sound loudness. The engine's gain falls as 1 - (d/R)^2 to a hard
    // cut-off at the radius. OpenAL's inverse-distance model multiplies it:
    // sources sit at d * ScaleFactor 0.02 with reference distance and
    // rolloff 1. HeightFactor 0 makes every distance horizontal.
    internal static class C3SoundAttenuation
    {
        private const float InverseDistanceReference = 50f;

        public static float Gain(float distance, float radius)
        {
            if (!(distance < radius))
            {
                return 0f;
            }

            float ratio = distance / radius;
            float inverse = distance > InverseDistanceReference
                ? InverseDistanceReference / distance
                : 1f;
            return (1f - ratio * ratio) * inverse;
        }

        // OpenAL pans by the side of the listener a source is on; a source
        // on the listener stays centred.
        public static float Pan(Vector2 offset, Vector2 listenerRight)
        {
            float length = offset.magnitude;
            return length > 0.001f
                ? Mathf.Clamp(Vector2.Dot(offset / length, listenerRight), -1f, 1f)
                : 0f;
        }
    }

    internal sealed class C3AudioChannel : IDisposable
    {
        private readonly C3Settings settings;
        private readonly AudioSource source;
        private readonly C3AudioContentStore content;
        private CancellationTokenSource? pendingCancellation;
        private Task<C3AudioClipLease>? pending;
        private C3AudioClipLease? lease;
        private C3SoundDefinition? definition;
        private bool loop;
        private float gain = 1f;
        private float spatialGain = 1f;

        public C3AudioChannel(
            C3Settings settings,
            Transform root,
            int index,
            C3AudioContentStore sourceContent)
        {
            this.settings = settings;
            GameObject channelObject = new($"C3 Audio Voice {index:00}");
            channelObject.transform.SetParent(root, worldPositionStays: false);
            C3GeneratedObject.Mark(channelObject);
            source = channelObject.AddComponent<AudioSource>();
            source.playOnAwake = false;
            source.dopplerLevel = 0f;
            source.spatialBlend = 0f;
            content = sourceContent ?? throw new ArgumentNullException(
                nameof(sourceContent));
        }

        public bool IsIdle => pending == null && !source.isPlaying;
        internal float Volume => source.volume;
        public bool IsPlayingOrLoading => pending != null || source.isPlaying;
        public int Priority => definition?.Priority ?? int.MinValue;
        public float StartedAt { get; private set; }

        // A world sound's emitter: its sound-grid cell, centre and radius.
        public bool Positional { get; private set; }
        public long Emitter { get; private set; }
        public Vector2 Position { get; private set; }
        public float Radius { get; private set; }
        public string? SoundName => definition?.Name;

        public void Play(
            C3SoundDefinition cue,
            bool shouldLoop,
            float volumeScale = 1f)
        {
            Stop();
            definition = cue;
            loop = shouldLoop;
            gain = Mathf.Max(0f, volumeScale);
            spatialGain = 1f;
            source.panStereo = 0f;
            StartedAt = Time.time;
            pendingCancellation = new CancellationTokenSource();
            pending = content.AcquireAsync(cue, pendingCancellation.Token);
            if (pending.IsCompleted)
            {
                CompletePending();
            }
        }

        public void Place(long emitter, Vector2 position, float radius)
        {
            Positional = true;
            Emitter = emitter;
            Position = position;
            Radius = radius;
        }

        public void Hear(Vector2 listener, Vector2 listenerRight)
        {
            if (!Positional)
            {
                return;
            }

            Vector2 offset = Position - listener;
            spatialGain = C3SoundAttenuation.Gain(offset.magnitude, Radius);
            source.panStereo = C3SoundAttenuation.Pan(offset, listenerRight);
            ApplyVolume();
        }

        public void SetGain(float value)
        {
            gain = Mathf.Max(0f, value);
            ApplyVolume();
        }

        public void RefreshVolume()
        {
            ApplyVolume();
        }

        public void Update()
        {
            if (pending != null && pending.IsCompleted)
            {
                CompletePending();
            }

            if (pending == null && lease != null && !source.isPlaying && !loop)
            {
                ReleaseClip();
                definition = null;
            }
        }

        public void Stop()
        {
            pendingCancellation?.Cancel();
            pendingCancellation?.Dispose();
            pendingCancellation = null;
            Task<C3AudioClipLease>? abandoned = pending;
            pending = null;
            if (abandoned != null)
            {
                _ = ReleaseAbandonedAsync(abandoned);
            }

            source.Stop();
            source.clip = null;
            ReleaseClip();
            definition = null;
            loop = false;
            Positional = false;
        }

        private static async Task ReleaseAbandonedAsync(
            Task<C3AudioClipLease> loading)
        {
            try
            {
                using C3AudioClipLease lease = await loading;
            }
            catch
            {
                // Stopping a channel also abandons its in-flight request.
            }
        }

        public void Dispose()
        {
            Stop();
            C3GeneratedObject.Destroy(source.gameObject);
        }

        private void CompletePending()
        {
            Task<C3AudioClipLease> loading = pending!;
            pending = null;
            pendingCancellation?.Dispose();
            pendingCancellation = null;
            if (loading.IsCanceled)
            {
                definition = null;
                return;
            }

            if (loading.IsFaulted)
            {
                Debug.LogException(loading.Exception?.GetBaseException() ??
                    new InvalidOperationException("Cossacks sound loading failed."));
                definition = null;
                return;
            }

            C3SoundDefinition cue = definition ??
                throw new InvalidOperationException(
                    "An audio channel lost its pending definition.");
            lease = loading.Result;
            AudioClip clip = lease.Clip;
            source.clip = clip;
            source.loop = loop;
            source.priority = 256 - Mathf.Clamp(cue.Priority / 400, 0, 255);
            source.pitch = cue.Frequency > 0 && clip.frequency > 0
                ? Mathf.Clamp((float)cue.Frequency / clip.frequency, 0.1f, 3f)
                : 1f;
            ApplyVolume();
            if (cue.RandomOffset > 0 && clip.length > 0f)
            {
                source.time = Mathf.Min(
                    UnityEngine.Random.Range(0f, cue.RandomOffset / 1000f),
                    Mathf.Max(0f, clip.length - 0.01f));
            }

            source.Play();
        }

        private void ApplyVolume()
        {
            source.volume = definition == null
                ? 0f
                : Mathf.Clamp01(
                    definition.Volume *
                    C3AudioBusLevels.Gain(settings, definition.Bus) * gain * spatialGain);
        }

        private void ReleaseClip()
        {
            lease?.Dispose();
            lease = null;
        }
    }

    internal sealed class C3AudioVoicePool : IDisposable
    {
        public const int VoiceCount = 48;
        private const int FirstEffectVoice = 7;
        private readonly C3Settings settings;
        private readonly C3AudioChannel[] channels;
        private bool hasListener;
        private Vector2 listener;
        private Vector2 listenerRight = Vector2.right;

        public C3AudioVoicePool(
            C3Settings settings,
            Transform root,
            C3AudioContentStore content)
        {
            this.settings = settings;
            channels = new C3AudioChannel[VoiceCount];
            for (int index = 0; index < channels.Length; index++)
            {
                channels[index] = new C3AudioChannel(
                    settings,
                    root,
                    index,
                    content);
            }

            settings.AudioChanged += RefreshVolumes;
        }

        public C3AudioChannel MusicA => channels[0];
        public C3AudioChannel MusicB => channels[1];
        public C3AudioChannel Ambient(int index)
        {
            if ((uint)index >= 5)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            return channels[index + 2];
        }

        // The ground point world sounds are heard from and the camera's
        // horizontal right, for panning.
        public void SetListener(Vector2 position, Vector2 right)
        {
            hasListener = true;
            listener = position;
            listenerRight = right;
        }

        public bool PlayEffect(
            C3SoundDefinition definition,
            float gain = 1f)
        {
            C3AudioChannel? selected = SelectEffectChannel(definition);
            if (selected == null)
            {
                return false;
            }

            selected.Play(
                definition,
                shouldLoop: false,
                gain);
            return true;
        }

        // A world sound at a sound-grid emitter. The original starts nothing
        // outside the radius.
        public bool PlayAt(
            C3SoundDefinition definition,
            long emitter,
            Vector2 position,
            float radius)
        {
            if (!hasListener ||
                C3SoundAttenuation.Gain((position - listener).magnitude, radius) <= 0f)
            {
                return false;
            }

            C3AudioChannel? selected = SelectEffectChannel(definition);
            if (selected == null)
            {
                return false;
            }

            selected.Play(definition, shouldLoop: false);
            selected.Place(emitter, position, radius);
            selected.Hear(listener, listenerRight);
            return true;
        }

        // The voice a sound plays or loads on, if any.
        internal C3AudioChannel? Playing(string soundName)
        {
            foreach (C3AudioChannel channel in channels)
                if (channel.IsPlayingOrLoading && channel.SoundName == soundName) return channel;
            return null;
        }

        // The original starts a variant on an emitter only while that emitter
        // is not already playing it.
        public bool IsPlayingAt(long emitter, string soundName)
        {
            for (int index = FirstEffectVoice; index < channels.Length; index++)
            {
                C3AudioChannel channel = channels[index];
                if (channel.Positional && channel.Emitter == emitter &&
                    channel.IsPlayingOrLoading &&
                    string.Equals(channel.SoundName, soundName, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private C3AudioChannel? SelectEffectChannel(C3SoundDefinition definition)
        {
            C3AudioChannel? selected = null;
            for (int index = FirstEffectVoice; index < channels.Length; index++)
            {
                C3AudioChannel channel = channels[index];
                if (channel.IsIdle)
                {
                    selected = channel;
                    break;
                }

                if (channel.Priority < definition.Priority &&
                    (selected == null || channel.Priority < selected.Priority ||
                     channel.Priority == selected.Priority &&
                     channel.StartedAt < selected.StartedAt))
                {
                    selected = channel;
                }
            }

            return selected;
        }

        public void Update()
        {
            foreach (C3AudioChannel channel in channels)
            {
                channel.Update();
                if (hasListener)
                {
                    channel.Hear(listener, listenerRight);
                }
            }
        }

        public void StopMatchVoices()
        {
            for (int index = 2; index < channels.Length; index++)
            {
                channels[index].Stop();
            }

            hasListener = false;
        }

        public void Dispose()
        {
            settings.AudioChanged -= RefreshVolumes;
            foreach (C3AudioChannel channel in channels)
            {
                channel.Dispose();
            }
        }

        private void RefreshVolumes()
        {
            foreach (C3AudioChannel channel in channels)
            {
                channel.RefreshVolume();
            }
        }
    }
}
