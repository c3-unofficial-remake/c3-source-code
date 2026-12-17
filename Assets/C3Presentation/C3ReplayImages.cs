// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Runtime;
using C3UI.Screens.UnitControl;
using UnityEngine;

namespace C3Presentation
{
    // The screenshot and minimap a saved replay carries for its list.
    internal static class C3ReplayImages
    {
        private const int ScreenshotWidth = 480;

        // The game view without the interface.
        public static byte[]? Screenshot()
        {
            Camera camera = Camera.main;
            if (camera == null || Screen.width <= 0 || Screen.height <= 0)
            {
                return null;
            }

            int height = Mathf.Max(1, ScreenshotWidth * Screen.height / Screen.width);
            RenderTexture target = RenderTexture.GetTemporary(ScreenshotWidth, height, 24,
                RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            RenderTexture previousTarget = camera.targetTexture;
            // A save asks mid-frame (a key, a menu row), and the render culls
            // Entities Graphics at once: no transform job may still run.
            foreach (Unity.Entities.World world in Unity.Entities.World.All)
                world.EntityManager.CompleteAllTrackedJobs();
            try
            {
                camera.targetTexture = target;
                camera.Render();
                return Encode(target, TextureFormat.RGB24);
            }
            finally
            {
                camera.targetTexture = previousTarget;
                RenderTexture.ReleaseTemporary(target);
            }
        }

        // The minimap's terrain as the HUD draws it.
        public static byte[]? Minimap(UnitControlView? view)
        {
            if (view?.Minimap?.Terrain is not { } terrain)
            {
                return null;
            }

            // Files keep the minimap's shown size, not the detail the live
            // capture (C3MinimapTerrainCapture.CreateTarget, mipmapped) holds
            // for its zoom.
            int detail = terrain is RenderTexture { useMipMap: true } ? C3MinimapTerrainCapture.Detail : 1;
            RenderTexture target = RenderTexture.GetTemporary(
                Mathf.Max(1, terrain.width / detail),
                Mathf.Max(1, terrain.height / detail), 0,
                RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            try
            {
                Graphics.Blit(terrain, target);
                return Encode(target, TextureFormat.RGBA32);
            }
            finally
            {
                RenderTexture.ReleaseTemporary(target);
            }
        }

        // The minimap terrain as the small JPEG a room previews a save on
        // (C3MatchContainer.PreviewEntry), which one lobby packet holds.
        public static byte[]? Preview(byte[]? minimap)
        {
            if (minimap == null) return null;
            Texture2D image = new(2, 2);
            try
            {
                return image.LoadImage(minimap) ? image.EncodeToJPG(80) : null;
            }
            finally
            {
                C3GeneratedObject.Destroy(image);
            }
        }

        private static byte[] Encode(RenderTexture source, TextureFormat format)
        {
            RenderTexture previous = RenderTexture.active;
            Texture2D image = new(source.width, source.height, format, mipChain: false, linear: false);
            try
            {
                RenderTexture.active = source;
                image.ReadPixels(new Rect(0, 0, source.width, source.height), 0, 0, false);
                image.Apply(false);
                return image.EncodeToPNG();
            }
            finally
            {
                RenderTexture.active = previous;
                C3GeneratedObject.Destroy(image);
            }
        }
    }
}
