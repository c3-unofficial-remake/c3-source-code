// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Runtime;
using Unity.Collections;
using UnityEngine;

namespace C3Presentation
{
    // Every recording takes the game's sound through here rather than calling
    // AudioRenderer itself: while it renders, the mix goes to the recording
    // and the output device gets nothing, so an editor that mutes the mix to
    // keep its speakers silent (C3EditorAudioMute) unmutes it on Started and
    // mutes it again on Stopping. Stopping comes before the renderer lets go
    // of the mix, and when the renderer is lost under a recording (a new
    // output device stops it), so the speakers never get the unmuted mix; the
    // recording then fails rather than going on without its sound.
    internal static class C3AudioCapture
    {
        // AudioRenderer; a test hands its own to see what happens when.
        internal interface IRenderer
        {
            bool Start();
            bool Stop();
            bool Render(NativeArray<float> sound);
            int SamplesPerChannel { get; }
            // A new output device or audio configuration, which stops the renderer.
            event AudioSettings.AudioConfigurationChangeHandler ConfigurationChanged;
        }

        private sealed class UnityRenderer : IRenderer
        {
            public bool Start() => AudioRenderer.Start();
            public bool Stop() => AudioRenderer.Stop();
            public bool Render(NativeArray<float> sound) => AudioRenderer.Render(sound);
            public int SamplesPerChannel => AudioRenderer.GetSampleCountForCaptureFrame();

            public event AudioSettings.AudioConfigurationChangeHandler ConfigurationChanged
            {
                add => AudioSettings.OnAudioConfigurationChanged += value;
                remove => AudioSettings.OnAudioConfigurationChanged -= value;
            }
        }

        internal static readonly IRenderer Unity = new UnityRenderer();

        [C3ProcessShared("AudioRenderer, which the process has one of")]
        internal static IRenderer Renderer = Unity;

        [C3ProcessShared("the recordings sharing AudioRenderer, which the process has one of")]
        private static int recordings;

        [C3ProcessShared("why AudioRenderer stopped under the recordings")]
        private static string? lost;

        // The renderer holds the mix: the speakers get nothing.
        public static bool Active => recordings > 0 && lost == null;

        [C3ProcessShared("the editor's mute, which the process has one of")]
        public static event Action? Started;

        [C3ProcessShared("the editor's mute, which the process has one of")]
        public static event Action? Stopping;

        // The samples of one channel the current frame holds.
        public static int SamplesPerChannel => Renderer.SamplesPerChannel;

        public static void Start()
        {
            if (recordings > 0)
            {
                recordings++;
                return;
            }
            if (!Renderer.Start())
                throw new InvalidOperationException("The game's sound cannot be recorded: Unity's audio renderer did not start.");
            recordings = 1;
            lost = null;
            Renderer.ConfigurationChanged += ConfigurationChanged;
            Started?.Invoke();
        }

        public static void Stop()
        {
            if (recordings == 0 || --recordings > 0) return;
            Renderer.ConfigurationChanged -= ConfigurationChanged;
            if (lost == null) Stopping?.Invoke();
            lost = null;
            Renderer.Stop();
        }

        // The current frame's sound; throws once the renderer is lost.
        public static void Render(NativeArray<float> sound)
        {
            if (recordings == 0) throw new InvalidOperationException("The game's sound is not being recorded.");
            if (lost == null && Renderer.Render(sound)) return;
            Lose("Unity's audio renderer stopped.");
            throw new InvalidOperationException("The recording lost the game's sound: " + lost);
        }

        private static void ConfigurationChanged(bool deviceWasChanged) =>
            Lose(deviceWasChanged ? "the output device changed." : "the audio configuration changed.");

        private static void Lose(string why)
        {
            if (lost != null) return;
            lost = why;
            Stopping?.Invoke();
            Renderer.Stop();
            Debug.LogWarning("C3 recording: " + why + " The recording stops.");
        }
    }
}
