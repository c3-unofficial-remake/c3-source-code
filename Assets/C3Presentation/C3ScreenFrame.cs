// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections;
using System.Collections.Generic;
using C3Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.UIElements;

namespace C3Presentation
{
    // The screen's frame: the main camera renders the
    // world into it with the original's gamma values, the interface's panels
    // blend on those values as the original blends, and the end of each frame
    // converts it onto the sRGB screen. Drawn straight to the screen, the
    // interface would blend in linear: a half-transparent black would leave
    // about 73% of what is under it instead of half.
    public sealed class C3ScreenFrame : IDisposable
    {
        private readonly List<PanelSettings> panels = new();
        private RenderTexture? texture;
        private Material? present;
        private int presentPass = -1;
        private GameObject? root;
        private Camera? bound;

        public RenderTexture? Texture => texture;

        internal void Start()
        {
            Shader shader = Shader.Find("Hidden/C3/Tone") ??
                throw new InvalidOperationException("The C3 tone shader is missing.");
            present = new Material(shader) { name = "C3 Screen Frame", hideFlags = HideFlags.HideAndDontSave };
            presentPass = present.FindPass("Present");
            if (presentPass < 0) throw new InvalidOperationException("The C3 tone shader has no Present pass.");
            root = new GameObject("C3 Screen Frame") { hideFlags = HideFlags.HideAndDontSave };
            UnityEngine.Object.DontDestroyOnLoad(root);
            root.AddComponent<C3ScreenFrameDriver>().Frame = this;
        }

        // The panel draws onto the frame, blending in gamma; its settings
        // stay the caller's.
        public void Adopt(PanelSettings settings)
        {
            panels.RemoveAll(panel => panel == null);
            if (!panels.Contains(settings)) panels.Add(settings);
            settings.forceGammaRendering = true;
            // The camera clears the frame; a panel's clear would erase the world.
            settings.clearColor = false;
            settings.targetTexture = Fit();
        }

        // Before the frame's cameras: the frame matches the screen and the
        // main camera, unless something else holds it, renders into it.
        internal void Prepare()
        {
            RenderTexture frame = Fit();
            Camera main = Camera.main;
            if (bound != null && bound != main && bound.targetTexture == frame) Release(bound);
            bound = null;
            if (main != null && (main.targetTexture == null || main.targetTexture == frame))
            {
                main.targetTexture = frame;
                bound = main;
            }
            else if (main == null)
            {
                // No camera clears it: the interface draws over black.
                RenderTexture active = RenderTexture.active;
                RenderTexture.active = frame;
                GL.Clear(true, true, Color.black);
                RenderTexture.active = active;
            }
        }

        internal void Present()
        {
            if (texture == null || present == null) return;
            using var commands = new CommandBuffer { name = "C3 Screen Frame" };
            commands.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            // The screen's rows run the other way where texture rows start at the top.
            Vector4 scaleBias = SystemInfo.graphicsUVStartsAtTop ? new Vector4(1f, -1f, 0f, 1f) : new Vector4(1f, 1f, 0f, 0f);
            Blitter.BlitTexture(commands, texture, scaleBias, present, presentPass);
            Graphics.ExecuteCommandBuffer(commands);
        }

        private RenderTexture Fit()
        {
            int width = Mathf.Max(1, Screen.width), height = Mathf.Max(1, Screen.height);
            if (texture != null && texture.width == width && texture.height == height) return texture;
            RenderTexture? previous = texture;
            // Not sRGB: the bytes are the original's gamma values. The depth
            // and stencil serve the camera and the panels' clipping.
            texture = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear)
            {
                name = "C3 Screen Frame",
                hideFlags = HideFlags.HideAndDontSave
            };
            texture.Create();
            C3ToneRendererFeature.RegisterGammaFrame(texture);
            panels.RemoveAll(panel => panel == null);
            foreach (PanelSettings panel in panels) panel.targetTexture = texture;
            if (bound != null && bound.targetTexture == previous) bound.targetTexture = texture;
            if (previous != null) Destroy(previous);
            return texture;
        }

        private void Release(Camera camera)
        {
            camera.targetTexture = null;
        }

        private static void Destroy(RenderTexture frame)
        {
            C3ToneRendererFeature.UnregisterGammaFrame(frame);
            frame.Release();
            UnityEngine.Object.Destroy(frame);
        }

        public void Dispose()
        {
            if (bound != null && bound.targetTexture == texture) Release(bound);
            bound = null;
            foreach (PanelSettings panel in panels)
            {
                if (panel == null) continue;
                panel.targetTexture = null;
                panel.forceGammaRendering = false;
            }
            panels.Clear();
            if (root != null) UnityEngine.Object.Destroy(root);
            root = null;
            if (texture != null) Destroy(texture);
            texture = null;
            if (present != null) UnityEngine.Object.Destroy(present);
            present = null;
        }
    }

    internal sealed class C3ScreenFrameDriver : MonoBehaviour
    {
        private readonly WaitForEndOfFrame endOfFrame = new();
        internal C3ScreenFrame? Frame;

        private void OnEnable() => StartCoroutine(PresentEachFrame());

        private void LateUpdate() => Frame?.Prepare();

        // After the cameras and the panels: the screen gets the finished frame.
        private IEnumerator PresentEachFrame()
        {
            while (true)
            {
                yield return endOfFrame;
                Frame?.Present();
            }
        }
    }
}
