// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Objects;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Presentation
{
    // Pictures of objects for the editor's scenery palette: an object's
    // model rendered once, offscreen and far below the map, from above at
    // the game camera's slant, and kept.
    internal sealed class C3ObjectThumbnails : IDisposable
    {
        private const int Size = 128;
        // Renders a frame, so a palette's first opening does not stall.
        private const int RendersPerFrame = 6;
        // Out of every camera's view.
        private static readonly Vector3 Stage = new(0f, -10000f, 0f);
        private static readonly int Layer = LayerMask.NameToLayer("C3 Thumbnail");

        private readonly Dictionary<string, Texture2D> pictures = new();
        private Camera? camera;
        // The picture of an object with nothing to draw.
        private Texture2D? blank;
        private int renderFrame;
        private int renders;

        // The picture, or null while the template has not loaded or this
        // frame's renders are spent.
        public Texture? Picture(string key, C3ReplicaRenderTemplate? template)
        {
            if (pictures.TryGetValue(key, out Texture2D picture)) return picture;
            if (template == null) return null;
            if (renderFrame != Time.frameCount)
            {
                renderFrame = Time.frameCount;
                renders = 0;
            }
            if (renders == RendersPerFrame) return null;
            renders++;
            var root = new GameObject("C3 Thumbnail " + key);
            try
            {
                // As the replica draws it: its parts under the entity pose, not the template root.
                root.transform.position = Stage;
                Bounds? bounds = null;
                foreach (C3MapObjectBuilder.PartInstance part in template.Instance.Parts)
                {
                    if (part.GatheringToolVariant != C3GatheringToolVariant.None) continue;
                    var partObject = new GameObject("Part") { layer = Layer };
                    partObject.transform.SetParent(root.transform, worldPositionStays: false);
                    // Part matrices may mirror: the ghosts' decomposition keeps that.
                    C3MoveOrderFeedback.SetLocalMatrix(partObject.transform, part.LocalMatrix);
                    partObject.AddComponent<MeshFilter>().sharedMesh = template.Resources.Meshes[part.Asset.MeshIndex];
                    var renderer = partObject.AddComponent<MeshRenderer>();
                    renderer.sharedMaterial = template.Resources.Materials[part.Asset.MaterialIndex];
                    renderer.shadowCastingMode = ShadowCastingMode.Off;
                    C3MoveOrderFeedback.ApplyAnimation(renderer, part.Asset, 0f);
                    Bounds partBounds = renderer.bounds;
                    if (bounds is { } grown)
                    {
                        grown.Encapsulate(partBounds);
                        bounds = grown;
                    }
                    else bounds = partBounds;
                }
                if (bounds is not { } framed)
                {
                    blank ??= new Texture2D(1, 1, TextureFormat.RGBA32, false) { name = "C3 Thumbnail Blank" };
                    blank.SetPixel(0, 0, Color.clear);
                    blank.Apply(false);
                    pictures.Add(key, blank);
                    return blank;
                }
                // The object shaders write the original's gamma values, and no tone pass
                // converts them here: a linear target keeps those bytes for the sRGB picture.
                RenderTexture target = RenderTexture.GetTemporary(Size, Size, 24, RenderTextureFormat.ARGB32,
                    RenderTextureReadWrite.Linear);
                RenderTexture active = RenderTexture.active;
                try
                {
                    Render(framed, target);
                    RenderTexture.active = target;
                    picture = new Texture2D(Size, Size, TextureFormat.RGBA32, false) { name = "C3 Thumbnail " + key };
                    picture.ReadPixels(new Rect(0, 0, Size, Size), 0, 0);
                    picture.Apply(false);
                }
                finally
                {
                    RenderTexture.active = active;
                    RenderTexture.ReleaseTemporary(target);
                }
                pictures.Add(key, picture);
                return picture;
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        private void Render(Bounds bounds, RenderTexture target)
        {
            // A render culls Entities Graphics at once: no transform job may run.
            foreach (Unity.Entities.World world in Unity.Entities.World.All)
                world.EntityManager.CompleteAllTrackedJobs();
            if (camera == null)
            {
                camera = new GameObject("C3 Thumbnail Camera").AddComponent<Camera>();
                camera.enabled = false;
                camera.orthographic = true;
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = Color.clear;
                camera.allowHDR = false;
                // Only the object: the sky's stars and clouds reach every camera.
                camera.cullingMask = 1 << Layer;
                // Post-processing would fill the clear background.
                var cameraData = camera.gameObject.AddComponent<UnityEngine.Rendering.Universal.UniversalAdditionalCameraData>();
                cameraData.renderPostProcessing = false;
                cameraData.renderShadows = false;
            }
            float radius = Mathf.Max(bounds.extents.magnitude, 0.1f);
            camera.transform.rotation = Quaternion.Euler(40f, 135f, 0f);
            camera.transform.position = bounds.center - camera.transform.forward * radius * 4f;
            camera.orthographicSize = radius;
            camera.nearClipPlane = radius;
            camera.farClipPlane = radius * 8f;
            var request = new RenderPipeline.StandardRequest { destination = target };
            if (RenderPipeline.SupportsRenderRequest(camera, request)) RenderPipeline.SubmitRenderRequest(camera, request);
            else
            {
                camera.targetTexture = target;
                camera.Render();
                camera.targetTexture = null;
            }
        }

        public void Dispose()
        {
            foreach (Texture2D picture in pictures.Values)
                if (picture != blank) UnityEngine.Object.Destroy(picture);
            pictures.Clear();
            if (blank != null) UnityEngine.Object.Destroy(blank);
            if (camera != null) UnityEngine.Object.DestroyImmediate(camera.gameObject);
        }
    }
}
