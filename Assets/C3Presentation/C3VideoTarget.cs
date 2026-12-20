// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Rendering;
using C3Runtime;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3Presentation
{
    // The frame a video records: the main camera and the interface draw into
    // it at the video's size instead of into the window, as on a screen that
    // size whatever the window is: the interface at the display scale of the
    // 1080-line design, so it takes the same share of every video. Its bytes are the gamma values the screen would show
    // (C3ScreenFrame), as a screenshot's are. A panel made later (the match's
    // HUD, a loading screen) joins it at the next Attach; Shown panels, such
    // as a recording's own progress, stay in the window.
    internal sealed class C3VideoTarget : IDisposable
    {
        private readonly List<(UIDocument Document, PanelSettings Original, PanelSettings Copy)> panels = new();
        private readonly HashSet<UIDocument> shown = new();
        private Camera? camera;
        private RenderTexture? previous;
        private RenderTexture? frame;
        private readonly int width;
        private readonly int height;
        private readonly C3GraphicsSettings graphics;
        private readonly C3UI.C3UiScale uiScale;
        private IDisposable? display;
        private bool capturing;
        private bool interfaceDrawn = true;

        // screen: the frame the window's panels draw on, if the process has one.
        public C3VideoTarget(int width, int height, C3ScreenFrame? screen, C3GraphicsSettings graphics, C3UI.C3UiScale uiScale)
        {
            this.width = width;
            this.height = height;
            this.screen = screen;
            this.graphics = graphics;
            this.uiScale = uiScale;
        }

        private readonly C3ScreenFrame? screen;

        public RenderTexture Frame => frame ?? throw new InvalidOperationException("The video target has not started.");

        // The interface draws in the video.
        public bool InterfaceDrawn
        {
            get => interfaceDrawn;
            set
            {
                if (interfaceDrawn == value) return;
                interfaceDrawn = value;
                if (!value) DetachPanels();
                else nextSearch = 0;
            }
        }

        public void Start()
        {
            if (capturing) return;
            capturing = true;
            try
            {
                graphics.BeginVideoCapture();
                display = uiScale.PinDisplay(height / C3UI.C3UiScale.MenuDesignHeight);
                frame = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
                    { name = "C3 video frame" };
                frame.Create();
                C3ToneRendererFeature.RegisterGammaFrame(frame);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        // A panel that stays in the window.
        public void Show(UIDocument document) => shown.Add(document);

        private const int SearchFrames = 15;
        private int nextSearch;

        // Once a frame, before it renders.
        public void Attach()
        {
            RenderTexture target = Frame;
            if (Camera.main is { } main && main.targetTexture != target)
            {
                if (camera != main)
                {
                    if (camera != null && camera.targetTexture == target) camera.targetTexture = previous;
                    camera = main;
                    previous = main.targetTexture;
                }
                main.targetTexture = target;
            }
            if (!interfaceDrawn) return;
            // Looking for every document scans the whole scene: a fixed cost
            // a frame that held the recording back, so new panels are looked
            // for every few frames; the ones found stay attached meanwhile.
            if (Time.frameCount < nextSearch) return;
            nextSearch = Time.frameCount + SearchFrames;
            // Not FindObjectsByType: it skips objects that are never saved,
            // and the match's HUD is one (C3GeneratedObject).
            foreach (UIDocument document in Resources.FindObjectsOfTypeAll<UIDocument>())
            {
                if (!document.gameObject.scene.IsValid() || !document.isActiveAndEnabled || document.panelSettings == null ||
                    shown.Contains(document) || IsCopy(document.panelSettings)) continue;
                // Offscreen interface, such as minimap previews, owns its target;
                // the window's panels draw on the screen's frame or straight on it.
                RenderTexture? drawn = document.panelSettings.targetTexture;
                if (drawn != null && drawn != screen?.Texture) continue;
                // A copy, so the shared panel settings stay untouched.
                PanelSettings copy = UnityEngine.Object.Instantiate(document.panelSettings);
                copy.targetTexture = target;
                copy.clearColor = false;
                copy.forceGammaRendering = true;
                panels.Add((document, document.panelSettings, copy));
                document.panelSettings = copy;
            }
        }

        private bool IsCopy(PanelSettings settings)
        {
            foreach ((_, _, PanelSettings copy) in panels)
                if (copy == settings) return true;
            return false;
        }

        private void DetachPanels()
        {
            nextSearch = 0;
            foreach ((UIDocument document, PanelSettings original, PanelSettings copy) in panels)
            {
                if (document != null && document.panelSettings == copy) document.panelSettings = original;
                C3GeneratedObject.Destroy(copy);
            }
            panels.Clear();
        }

        public void Dispose()
        {
            if (!capturing) return;
            capturing = false;
            try
            {
                DetachPanels();
                if (frame == null) return;
                if (camera != null && camera.targetTexture == frame) camera.targetTexture = previous;
                C3ToneRendererFeature.UnregisterGammaFrame(frame);
                frame.Release();
                C3GeneratedObject.Destroy(frame);
                frame = null;
            }
            finally
            {
                display?.Dispose();
                display = null;
                graphics.EndVideoCapture();
            }
        }
    }
}
