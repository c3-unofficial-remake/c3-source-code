// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace C3Rendering
{
    // Editor feedback keeps its colour after the world's blur, grading and
    // depth-based effects. Its stencil is separate from the world's and has
    // the tone output's size and sample count.
    internal static class C3EditorOutlinePass
    {
        private static readonly ShaderTagId OutlineTag = new("C3EditorOutline");
        internal static readonly int EncodeId = Shader.PropertyToID("_C3OutlineEncode");

        internal static void Record(RenderGraph graph, ContextContainer frameData, TextureHandle color)
        {
            var camera = frameData.Get<UniversalCameraData>();
            var rendering = frameData.Get<UniversalRenderingData>();
            var lights = frameData.Get<UniversalLightData>();
            DrawingSettings drawing = RenderingUtils.CreateDrawingSettings(OutlineTag, rendering, camera,
                lights, SortingCriteria.CommonTransparent);
            FilteringSettings filter = new(RenderQueueRange.transparent, camera.camera.cullingMask);
            RendererListHandle outlines = graph.CreateRendererList(
                new RendererListParams(rendering.cullResults, drawing, filter));
            TextureDesc descriptor = graph.GetTextureDesc(color);
            descriptor.name = "C3 Editor Outline Stencil";
            descriptor.format = GraphicsFormatUtility.GetDepthStencilFormat(24, 8);
            descriptor.clearBuffer = true;
            TextureHandle stencil = graph.CreateTexture(descriptor);
            using var builder = graph.AddRasterRenderPass<PassData>("C3 Editor Outline", out var data);
            data.Outlines = outlines;
            builder.UseRendererList(outlines);
            builder.SetRenderAttachment(color, 0, AccessFlags.ReadWrite);
            builder.SetRenderAttachmentDepth(stencil, AccessFlags.ReadWrite);
            builder.SetRenderFunc(static (PassData pass, RasterGraphContext context) =>
                context.cmd.DrawRendererList(pass.Outlines));
        }

        private sealed class PassData
        {
            public RendererListHandle Outlines;
        }
    }
}
