// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using UnityEngine;

namespace C3Audio
{
    internal sealed class C3AudioProcessLease : IDisposable
    {
        private readonly C3AudioProcessRuntime runtime;
        // The load of the session that acquired it.
        private readonly C3LoadProgress? progress;
        private C3AudioProcessState? state;
        private bool active;

        internal C3AudioProcessLease(C3AudioProcessRuntime runtime, C3AudioProcessState sourceState, C3LoadProgress? progress)
        {
            this.runtime = runtime;
            state = sourceState;
            this.progress = progress;
        }

        public C3SoundCatalog Catalog => Active.Catalog;
        public C3AudioVoicePool Voices => Active.Voices;
        public C3MusicDirector Music => Active.Music;
        public Task WaitForPreloadAsync(CancellationToken cancellationToken) =>
            Active.WaitForPreloadAsync(progress, cancellationToken);

        public void BeginGameplay(
            IReadOnlyList<string> nationMusic,
            string localMusic)
        {
            if (active)
            {
                throw new InvalidOperationException(
                    "The audio process lease is already active.");
            }

            active = true;
            Active.Music.BeginGameplay(
                nationMusic,
                localMusic);
        }

        public void SetMenu() => Active.Music.SetMenu();

        public void SetLoading() => Active.Music.SetLoading();

        public void Dispose()
        {
            C3AudioProcessState? active = state;
            state = null;
            if (active != null)
            {
                runtime.Release(active, this.active);
            }
        }

        private C3AudioProcessState Active => state ??
            throw new ObjectDisposedException(nameof(C3AudioProcessLease));
    }

    // The process's audio (C3Process.Audio): made on the first lease, kept
    // between them, and gone with the process.
    internal sealed class C3AudioProcessRuntime : IDisposable
    {
        private readonly C3Settings settings;
        private readonly C3AssetOverrides overrides;
        private C3AudioProcessState? state;

        internal C3AudioProcessRuntime(C3Settings settings, C3AssetOverrides overrides)
        {
            this.settings = settings;
            this.overrides = overrides;
        }

        // progress: the acquiring session's load, which the sounds' preload
        // reports to.
        public C3AudioProcessLease Acquire(string gameRoot, C3LoadProgress? progress)
        {
            settings.InitializeAssets();
            if (state == null)
            {
                state = C3AudioProcessState.Create(gameRoot, settings, progress, overrides.Roots);
            }
            else if (!string.Equals(
                         state.GameRoot,
                         System.IO.Path.GetFullPath(gameRoot),
                         StringComparison.OrdinalIgnoreCase))
            {
                if (state.LeaseCount != 0)
                {
                    throw new InvalidOperationException(
                        "Cannot change the Cossacks installation while audio is in use.");
                }

                state.Dispose();
                state = C3AudioProcessState.Create(gameRoot, settings, progress, overrides.Roots);
            }

            // Workshop sounds turned on or off: the next track and sound
            // resolve through them, while what plays goes on.
            if (!state.OverrideRoots.SequenceEqual(overrides.Roots))
                state.UseOverrides(overrides.Roots);
            state.LeaseCount++;
            return new C3AudioProcessLease(this, state, progress);
        }

        internal void Release(C3AudioProcessState released, bool wasActive)
        {
            if (state != released || released.LeaseCount == 0)
            {
                return;
            }

            released.LeaseCount--;
            if (wasActive)
            {
                released.Voices.StopMatchVoices();
            }
        }

        // A session's interface click and chat sounds (C3SessionUi.Sounds), once audio is made.
        internal void PlayInterfaceClick() => state?.PlayInterfaceClick();

        internal void PlayChatMessage() => state?.PlayChatMessage();

        internal void PlayPing() => state?.PlayPing();

        public void Dispose()
        {
            C3AudioProcessState? active = state;
            state = null;
            active?.Dispose();
        }
    }

    internal sealed class C3AudioProcessState : IDisposable
    {
        private readonly GameObject root;
        private readonly CancellationTokenSource preloadCancellation = new();
        private Task? preload;
        private bool preloadFailureReported;

        private C3AudioProcessState(
            C3Settings settings,
            string gameRoot,
            IReadOnlyList<string> overrideRoots,
            GameObject sourceRoot,
            C3SoundCatalog catalog,
            C3AudioContentStore content,
            C3AudioVoicePool voices,
            C3MusicDirector music)
        {
            Settings = settings;
            GameRoot = gameRoot;
            OverrideRoots = overrideRoots;
            root = sourceRoot;
            Catalog = catalog;
            Content = content;
            Voices = voices;
            Music = music;
        }

        public C3Settings Settings { get; }
        public string GameRoot { get; }
        public IReadOnlyList<string> OverrideRoots { get; private set; }
        public C3SoundCatalog Catalog { get; private set; }
        public C3AudioContentStore Content { get; }
        public C3AudioVoicePool Voices { get; }
        public C3MusicDirector Music { get; }
        public int LeaseCount { get; set; }

        public static C3AudioProcessState Create(string gameRoot, C3Settings settings, C3LoadProgress? progress,
            IReadOnlyList<string>? overrideRoots = null)
        {
            string resolvedRoot = System.IO.Path.GetFullPath(gameRoot);
            IReadOnlyList<string> roots = overrideRoots ?? Array.Empty<string>();
            C3SoundCatalog catalog = C3SoundCatalog.Load(resolvedRoot, roots);
            GameObject root = new("[C3 Audio]");
            C3GeneratedObject.Mark(root);
            UnityEngine.Object.DontDestroyOnLoad(root);
            C3AudioContentStore content = new();
            C3AudioVoicePool voices = new(
                settings,
                root.transform,
                content);
            C3MusicDirector music = new(catalog, voices);
            C3AudioProcessState state = new(
                settings,
                resolvedRoot,
                roots,
                root,
                catalog,
                content,
                voices,
                music);
            C3AudioProcessBehaviour behaviour =
                root.AddComponent<C3AudioProcessBehaviour>();
            behaviour.Initialize(state);
            state.preload = state.PreloadEffectsAsync(
                progress,
                state.preloadCancellation.Token);
            return state;
        }

        public void UseOverrides(IReadOnlyList<string> overrideRoots)
        {
            Catalog = C3SoundCatalog.Load(GameRoot, overrideRoots);
            OverrideRoots = overrideRoots;
            Music.UseCatalog(Catalog);
        }

        public void Update()
        {
            Voices.Update();
            Music.Update(Time.time, Time.deltaTime);
            if (!preloadFailureReported && preload?.IsFaulted == true)
            {
                preloadFailureReported = true;
                Debug.LogException(preload.Exception?.GetBaseException() ??
                    new InvalidOperationException("Sound preloading failed."));
            }
        }

        public async Task WaitForPreloadAsync(C3LoadProgress? progress, CancellationToken cancellationToken)
        {
            using var timing = C3LoadProfiler.Measure(progress, "preload/audio wait");
            cancellationToken.ThrowIfCancellationRequested();
            if (preload == null) return;
            try
            {
                if (!cancellationToken.CanBeCanceled)
                {
                    await preload;
                }
                else
                {
                    var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    using (cancellationToken.Register(() => cancelled.TrySetCanceled(cancellationToken)))
                    {
                        Task completed = await Task.WhenAny(preload, cancelled.Task);
                        cancellationToken.ThrowIfCancellationRequested();
                        await completed;
                    }
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException && preload.IsFaulted)
            {
                // Optional sound content must not abort match loading. Update
                // reports the shared pass's failure once for all match waits.
            }
            cancellationToken.ThrowIfCancellationRequested();
        }

        public void Dispose()
        {
            preloadCancellation.Cancel();
            preloadCancellation.Dispose();
            Voices.Dispose();
            Content.Dispose();
            C3GeneratedObject.Destroy(root);
        }

        internal void PlayInterfaceClick()
        {
            if (Catalog.TryResolveRole("button click", out C3SoundDefinition definition) &&
                definition.Bus == C3AudioBus.Interface)
            {
                Voices.PlayEffect(definition);
            }
        }

        // The original has no chat sound; its button hover is soft and unused by its scripts.
        internal void PlayChatMessage()
        {
            if (Settings.Current.ChatSound && Catalog.TryResolveRole("chat message", out C3SoundDefinition definition) &&
                definition.Bus == C3AudioBus.Interface)
            {
                Voices.PlayEffect(definition);
            }
        }

        // A teammate's ping outside the match, as C3ClientAudioPresentationSystem.PlayPing rings it.
        internal void PlayPing()
        {
            if (C3ClientAudioPresentationSystem.PingSounds(ref lastPingSound, Time.realtimeSinceStartupAsDouble) &&
                Catalog.TryResolveRole("ping", out C3SoundDefinition definition) && definition.Bus == C3AudioBus.Interface)
            {
                Voices.PlayEffect(definition);
            }
        }

        private double lastPingSound = double.NegativeInfinity;

        private async Task PreloadEffectsAsync(C3LoadProgress? progress, CancellationToken cancellationToken)
        {
            using var timing = C3LoadProfiler.Measure(progress, "preload/audio pass");
            foreach (C3SoundDefinition definition in Catalog.Definitions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!definition.Stream)
                {
                    await Content.PreloadAsync(definition, cancellationToken);
                }
            }
        }
    }

    internal sealed class C3AudioProcessBehaviour : MonoBehaviour
    {
        private C3AudioProcessState? state;

        public void Initialize(C3AudioProcessState sourceState)
        {
            state = sourceState;
        }

        private void Update()
        {
            state?.Update();
        }
    }
}
