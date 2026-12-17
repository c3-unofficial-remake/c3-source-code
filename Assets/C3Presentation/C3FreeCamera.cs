// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Terrain;
using C3World;
using UnityEngine;

namespace C3Presentation
{
    internal static class C3FreeCamera
    {
        internal static bool Allowed(C3ClientSession client) => client.State != WorldSessionState.Disposed &&
            (client.IsEditorMode || client.CheatsEnabled);
        internal static bool Enabled(Camera? camera) => camera != null &&
            camera.TryGetComponent(out C3TerrainCameraController controller) && controller.Unrestricted;

        internal static void Set(C3ClientSession client, Camera? camera, bool enabled)
        {
            if (Allowed(client) && camera != null && camera.TryGetComponent(out C3TerrainCameraController controller))
                controller.Unrestricted = enabled;
        }
    }
}
