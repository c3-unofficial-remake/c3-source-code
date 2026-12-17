// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine;

namespace C3EdgeWorld
{
    // Drives the instance each frame while the edge world shows.
    internal sealed class C3EdgeWorldView : MonoBehaviour
    {
        internal C3EdgeWorldInstance? Instance { get; set; }

        private void LateUpdate()
        {
            Camera camera = Camera.main;
            if (Instance != null && camera != null)
            {
                Instance.Update(camera);
            }
        }
    }
}
