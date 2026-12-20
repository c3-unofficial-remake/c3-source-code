// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Runtime;
using C3Terrain;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine;

namespace C3Presentation
{
    // Runs a storm's strikes for the view (C3Lightning) before the sky's light
    // takes their flash (C3EnvironmentEntitiesGraphicsSystem).
    [DisableAutoCreation]
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [UpdateBefore(typeof(C3EnvironmentEntitiesGraphicsSystem))]
    internal sealed partial class C3LightningSystem : SystemBase
    {
        private C3Heightmap heightmap = null!;
        private C3EnvironmentEntitiesGraphicsSystem environment = null!;
        private C3Settings settings = null!;
        private C3Lightning? lightning;
        private bool flashes = true;
        // No strike before the match shows: its first passes run behind the
        // loading screen, the camera still where the menu left it.
        private bool active;

        // The scene's flash now (C3Lightning.Flash).
        public float Flash => lightning?.Flash ?? 0f;

        internal void Configure(C3Heightmap ground, C3EnvironmentEntitiesGraphicsSystem sky, C3Settings playerSettings)
        {
            heightmap = ground;
            environment = sky;
            settings = playerSettings;
            lightning = new C3Lightning();
            settings.Changed += ReadSettings;
            ReadSettings();
            sky.Lightning = this;
        }

        private void ReadSettings() => flashes = settings.Current.Enhancement(C3Enhancements.LightningFlashes);

        // The thunders owed since the last take (C3Lightning.TakeThunder).
        public void TakeThunder(List<C3Lightning.Thunder> into) => lightning?.TakeThunder(into);

        internal void SetPresentationActive(bool value) => active = value;

        protected override void OnUpdate()
        {
            if (lightning == null || !active) return;
            Camera? camera = Camera.main;
            float2 view = camera != null ? ViewCentre(camera, heightmap) : float2.zero;
            lightning.Update(environment.ShownSky, environment.PresentedSeconds, environment.TicksPerSecond, view,
                heightmap.Width, heightmap.Height, flashes, camera, heightmap.SampleHeight);
        }

        protected override void OnDestroy()
        {
            if (settings != null) settings.Changed -= ReadSettings;
            lightning?.Dispose();
        }

        // Where the view's centre meets the ground, on the world's x and z.
        internal static float2 ViewCentre(Camera camera, C3Heightmap ground)
        {
            Transform view = camera.transform;
            float down = -view.forward.y;
            if (down < 0.05f) return new float2(view.position.x, view.position.z);
            float height = ground.SampleHeight(view.position.x, view.position.z);
            float distance = math.max(view.position.y - height, 1f) / down;
            Vector3 centre = view.position + view.forward * distance;
            return new float2(centre.x, centre.z);
        }
    }
}
