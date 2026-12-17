// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.Universal;

namespace C3Rendering
{
    // A camera-sized depth-only terrain draw: trees, units and buildings never
    // enter this texture. Markers sample it after the world's transparent draws.
    internal sealed class C3MarkerTerrainDepthPass : ScriptableRenderPass, System.IDisposable
    {
        private static readonly int DepthId = Shader.PropertyToID("_C3MarkerTerrainDepth");
        private static readonly ShaderTagId TerrainTag = new("C3MarkerTerrainDepth");
        private RTHandle? terrainDepth;
        internal RenderTexture? Texture => terrainDepth?.rt;
        private sealed class PassData
        {
            public RendererListHandle Terrain;
        }

        public void Dispose()
        {
            terrainDepth?.Release();
            terrainDepth = null;
        }

        public C3MarkerTerrainDepthPass()
        {
            renderPassEvent = RenderPassEvent.BeforeRenderingTransparents;
            profilingSampler = new ProfilingSampler("C3 Marker Terrain Depth");
        }

        public override void RecordRenderGraph(RenderGraph graph, ContextContainer frameData)
        {
            var camera = frameData.Get<UniversalCameraData>();
            var rendering = frameData.Get<UniversalRenderingData>();
            var lights = frameData.Get<UniversalLightData>();
            var descriptor = camera.cameraTargetDescriptor;
            descriptor.graphicsFormat = GraphicsFormat.None;
            descriptor.depthStencilFormat = GraphicsFormat.D32_SFloat;
            descriptor.msaaSamples = 1;
            descriptor.bindMS = false;
            descriptor.useMipMap = false;
            descriptor.autoGenerateMips = false;
            RenderingUtils.ReAllocateHandleIfNeeded(ref terrainDepth, descriptor, FilterMode.Point,
                TextureWrapMode.Clamp, name: "C3 Marker Terrain Depth");
            TextureHandle depth = graph.ImportTexture(terrainDepth, new ImportResourceParams
            {
                clearOnFirstUse = true,
                discardOnLastUse = false
            });
            DrawingSettings drawing = RenderingUtils.CreateDrawingSettings(TerrainTag, rendering, camera,
                lights, camera.defaultOpaqueSortFlags);
            FilteringSettings filter = new(RenderQueueRange.opaque, camera.camera.cullingMask);
            RendererListHandle terrain = graph.CreateRendererList(
                new RendererListParams(rendering.cullResults, drawing, filter));
            using var builder = graph.AddRasterRenderPass<PassData>("C3 Marker Terrain Depth",
                out var data, profilingSampler);
            data.Terrain = terrain;
            builder.UseRendererList(terrain);
            builder.UseAllGlobalTextures(true);
            builder.SetRenderAttachmentDepth(depth, AccessFlags.Write);
            builder.SetGlobalTextureAfterPass(depth, DepthId);
            builder.AllowPassCulling(false);
            builder.SetRenderFunc(static (PassData pass, RasterGraphContext context) =>
                context.cmd.DrawRendererList(pass.Terrain));
        }
    }
}
