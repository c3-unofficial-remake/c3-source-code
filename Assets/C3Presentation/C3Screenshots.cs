// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.UIElements;

namespace C3Presentation
{
    internal static class C3Screenshots
    {
        private const int RenderFrameLimit = 120;

        // The size a capture renders at by default: the camera's target, else the screen.
        internal static Vector2Int ViewSize(Camera camera) => camera.targetTexture is { } target
            ? new Vector2Int(target.width, target.height)
            : new Vector2Int(Screen.width, Screen.height);

        // Render the same view offscreen so captures work in batch mode too.
        // As in C3DirectorView, copy panel settings rather than editing assets.
        // size: the render's, by default ViewSize's; interfaceScale: the
        // panels' scale over their own, so a larger render lays them out as
        // the screen does; released: called once the camera and the panels
        // draw to the screen again, while the readback and the save go on.
        internal static async Task Capture(Camera camera, bool includeInterface, string path, CancellationToken cancellationToken,
            Vector2Int size = default, float interfaceScale = 1f, Action? released = null)
        {
            RenderTexture previous = camera.targetTexture;
            if (size == default) size = ViewSize(camera);
            int width = size.x;
            int height = size.y;
            NativeArray<byte> pixels = default;
            try
            {
                // A gamma frame, as the screen's (C3ScreenFrame): its bytes are
                // what the screen shows.
                RenderTexture target = RenderTexture.GetTemporary(width, height, 24,
                    RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                C3Rendering.C3ToneRendererFeature.RegisterGammaFrame(target);
                var panels = new List<(UIDocument Document, PanelSettings Original, PanelSettings Copy)>();
                bool rendered = false;
                void OnRendered(ScriptableRenderContext context, List<Camera> cameras)
                {
                    if (cameras.Contains(camera)) rendered = true;
                }
                bool restored = false;
                void Restore()
                {
                    if (restored) return;
                    restored = true;
                    RenderPipelineManager.endContextRendering -= OnRendered;
                    C3Rendering.C3ToneRendererFeature.UnregisterGammaFrame(target);
                    if (camera != null) camera.targetTexture = previous;
                    foreach ((UIDocument document, PanelSettings original, PanelSettings copy) in panels)
                    {
                        if (document != null) document.panelSettings = original;
                        C3GeneratedObject.Destroy(copy);
                    }
                    released?.Invoke();
                }
                RenderPipelineManager.endContextRendering += OnRendered;
                try
                {
                    camera.targetTexture = target;
                    if (includeInterface)
                    {
                        foreach (UIDocument document in Resources.FindObjectsOfTypeAll<UIDocument>())
                        {
                            if (!document.gameObject.scene.IsValid() || !document.isActiveAndEnabled || document.panelSettings == null) continue;
                            PanelSettings copy = UnityEngine.Object.Instantiate(document.panelSettings);
                            copy.targetTexture = target;
                            copy.clearColor = false;
                            copy.forceGammaRendering = true;
                            copy.scale *= interfaceScale;
                            panels.Add((document, document.panelSettings, copy));
                            document.panelSettings = copy;
                        }
                    }
                    // UI Toolkit draws after the camera. Read on the next frame,
                    // once both the world and any panels have finished rendering.
                    for (int frames = 0; !rendered; frames++)
                    {
                        if (camera == null) throw new OperationCanceledException();
                        if (frames == RenderFrameLimit)
                            throw new TimeoutException("The screenshot camera did not render within 120 frames.");
                        await Awaitable.NextFrameAsync(cancellationToken);
                    }
                    await Awaitable.NextFrameAsync(cancellationToken);
                    if (camera == null) throw new OperationCanceledException();
                    pixels = new NativeArray<byte>(width * height * 4, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);
                    // The request copies the target as it stands now, so the
                    // screen gets the camera and the panels back before the GPU
                    // completes it. Readback cannot be cancelled: keep its array
                    // and render target alive until it completes, then observe
                    // cancellation.
                    Awaitable<AsyncGPUReadbackRequest> readback = AsyncGPUReadback.RequestIntoNativeArrayAsync(ref pixels,
                        target, 0, GraphicsFormat.R8G8B8A8_UNorm);
                    Restore();
                    AsyncGPUReadbackRequest request = await readback;
                    if (request.hasError) throw new InvalidOperationException("Could not read the screenshot from the GPU.");
                }
                finally
                {
                    Restore();
                    RenderTexture.ReleaseTemporary(target);
                }

                cancellationToken.ThrowIfCancellationRequested();
                await Task.Run(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    using NativeArray<byte> png = ImageConversion.EncodeNativeArrayToPNG(pixels,
                        GraphicsFormat.R8G8B8A8_UNorm, (uint)width, (uint)height);
                    cancellationToken.ThrowIfCancellationRequested();
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                    File.WriteAllBytes(path, png.ToArray());
                }, cancellationToken);
            }
            finally
            {
                if (pixels.IsCreated) pixels.Dispose();
            }
        }
    }
}
