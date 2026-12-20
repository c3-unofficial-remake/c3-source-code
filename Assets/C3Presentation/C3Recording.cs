// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using C3Runtime;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.PlayerLoop;
using UnityEngine.Rendering.Universal;

namespace C3Presentation
{
    // Where a recording's camera stands: posed before each frame draws.
    // A replay's recorded player view leaves the camera to the replay; a
    // camera that picks its own shots poses it itself.
    internal interface IC3RecordingCamera
    {
        // Once, before the recording's first frame.
        void Begin();

        // Before each frame draws.
        void Frame();
    }

    // A country's view as its player had it in a replay: its fog, its
    // camera as recorded, followed by the replay.
    internal sealed class C3RecordedPlayerCamera : IC3RecordingCamera
    {
        private readonly C3SpectatorControlsPresenter controls;
        private readonly C3World.PlayerSlotId country;

        public C3RecordedPlayerCamera(C3SpectatorControlsPresenter controls, C3World.PlayerSlotId country)
        {
            this.controls = controls;
            this.country = country;
        }

        public void Begin()
        {
            controls.WatchCountry(country);
            controls.FollowPlayer();
        }

        public void Frame() { }
    }

    // A recording: the main camera and the interface
    // draw into a target at the video's size, whatever the window's, game
    // time advances one video frame a frame (C3VideoRecorder), the frame
    // rate and ping readouts stay out of it, and each frame drawn goes to
    // the sink. The video recorder's window, a scenario's shots and a
    // command-line recording all record through it.
    internal sealed class C3Recording : IDisposable
    {
        private readonly C3Settings settings;
        private readonly IC3RecordingCamera? camera;
        private readonly int? frameLimit;
        private readonly bool revealFog;
        private IDisposable? readouts;
        private int captureFramerate;
        private bool begun;
        private bool released;

        // frameLimit: frames past it are drawn but not kept, as a shot of a
        // set length that cuts later. revealFog: the fog off in the video.
        public C3Recording(IC3VideoSink sink, C3VideoTarget target, int fps, C3Settings settings,
            IC3RecordingCamera? camera = null, int? frameLimit = null, bool revealFog = false)
        {
            Sink = sink;
            Target = target;
            Fps = fps;
            this.settings = settings;
            this.camera = camera;
            this.frameLimit = frameLimit;
            this.revealFog = revealFog;
        }

        public IC3VideoSink Sink { get; }
        public C3VideoTarget Target { get; }
        public int Fps { get; }
        public bool Started { get; private set; }

        // Takes the screen: frames draw into the target from now on, without
        // the readouts. Frames are kept once StartFrames is called.
        public void Begin()
        {
            if (begun) return;
            begun = true;
            captureFramerate = Time.captureFramerate;
            Target.Start();
            // The frame rate a recording draws at is no reading for its video.
            C3SettingsValues shown = settings.Current;
            shown.ShowFps = shown.ShowPing = shown.ShowTick = false;
            readouts = settings.OverrideInMemory(shown, notifyChanges: true);
            if (Application.isBatchMode) HookCameras(true);
            camera?.Begin();
        }

        // The frame drawn next is the video's first.
        public void StartFrames()
        {
            if (!begun) throw new InvalidOperationException("The recording has not begun.");
            if (Started) return;
            Sink.Start();
            Started = true;
        }

        // Before a frame draws: the camera, the fog, and every panel in the target.
        public void Before()
        {
            camera?.Frame();
            if (revealFog) Shader.SetGlobalFloat(C3ClientFogSystem.EnabledId, 0f);
            Target.Attach();
        }

        private readonly List<Camera> cameras = new();

        // A batch-mode player draws its interface but renders no camera of
        // its own accord: the recording renders the base cameras first
        // thing after the frame's late update, once the camera has followed
        // and the world has presented this frame, and before the panels
        // draw over them, as on a screen.
        private void HookCameras(bool hooked)
        {
            PlayerLoopSystem loop = PlayerLoop.GetCurrentPlayerLoop();
            for (int index = 0; index < loop.subSystemList.Length; index++)
            {
                if (loop.subSystemList[index].type != typeof(PostLateUpdate)) continue;
                var systems = new List<PlayerLoopSystem>(loop.subSystemList[index].subSystemList ?? Array.Empty<PlayerLoopSystem>());
                systems.RemoveAll(system => system.type == typeof(C3Recording));
                if (hooked) systems.Insert(0, new PlayerLoopSystem { type = typeof(C3Recording), updateDelegate = RenderCameras });
                loop.subSystemList[index].subSystemList = systems.ToArray();
            }
            PlayerLoop.SetPlayerLoop(loop);
        }

        // The base cameras, in depth order, each with its stack.
        private void RenderCameras()
        {
            cameras.Clear();
            foreach (Camera each in Camera.allCameras)
                if (!each.TryGetComponent(out UniversalAdditionalCameraData data) || data.renderType == CameraRenderType.Base)
                    cameras.Add(each);
            cameras.Sort((a, b) => a.depth.CompareTo(b.depth));
            foreach (Camera each in cameras) each.Render();
        }

        // After a frame drew: it goes to the video, unless keep says not
        // (its sound is dropped with it) or the limit is reached.
        public void After(bool keep = true)
        {
            if (!Started) return;
            Sink.Capture(Target.Frame, keep && (frameLimit is not { } limit || Sink.Frames < limit));
        }

        // Begins, then keeps every frame until done says so; the first
        // frame drawn after the call is the video's first.
        public async Task RecordUntil(Func<bool> done, CancellationToken cancellationToken, Action? eachFrame = null)
        {
            Begin();
            Before();
            await Awaitable.NextFrameAsync(cancellationToken);
            StartFrames();
            while (!done())
            {
                Before();
                await Awaitable.NextFrameAsync(cancellationToken);
                After();
                eachFrame?.Invoke();
            }
        }

        // Gives the screen back and finishes the video; returns its path.
        public Task<string> StopAsync()
        {
            Release();
            return Sink.StopAsync();
        }

        // Once: the screen, the readouts and game time as they were.
        public void Release()
        {
            if (released) return;
            released = true;
            if (begun && Application.isBatchMode) HookCameras(false);
            try { readouts?.Dispose(); }
            finally
            {
                readouts = null;
                Target.Dispose();
                if (begun) Time.captureFramerate = captureFramerate;
            }
        }

        public void Dispose()
        {
            try { Release(); }
            finally { Sink.Dispose(); }
        }
    }
}
