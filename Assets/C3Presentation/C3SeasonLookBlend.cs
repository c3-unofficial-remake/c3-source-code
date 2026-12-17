// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Rendering;
using C3Terrain;
using C3World;
using UnityEngine;

namespace C3Presentation
{
    // The view's colour grading and post effects follow the seasons it sees:
    // where a map's ground shows other seasons than its own (C3Heightmap.Shown),
    // each one's look weighs by its share of the ground around the view's
    // centre, eased over time, so panning from a summer island to a
    // snowy one fades the winter look in instead of switching it. The
    // winter share also lowers the sun on the ground
    // (C3RenderPipelineInstance.SetWinterShare).
    internal sealed class C3SeasonLookBlend : MonoBehaviour
    {
        // The looks of the seasons as the generator lights them (C3MapRenderSelection.ForGenerated).
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly (C3CellSeason Season, C3MapRenderSelection Look)[] Looks =
        {
            (C3CellSeason.Summer, C3MapRenderSelection.ForGenerated(0)),
            (C3CellSeason.Winter, C3MapRenderSelection.ForGenerated(2)),
            (C3CellSeason.Desert, C3MapRenderSelection.ForGenerated(4))
        };

        // The look a season shows: autumn and spring light as summer.
        private static C3CellSeason LookOf(C3CellSeason season) =>
            season is C3CellSeason.Winter or C3CellSeason.Desert ? season : C3CellSeason.Summer;
        // Points sampled a side, the ground they span against the camera's
        // distance (within its bounds, metres), and how long the look takes
        // to settle (seconds).
        private const int Samples = 9;
        private const float SpanFactor = 0.8f, SpanLeast = 24f, SpanMost = 160f;
        private const float Settle = 0.6f;

        private C3Heightmap heightmap = null!;
        private C3RenderPipelineInstance rendering = null!;
        private readonly List<C3CellSeason> blended = new();
        private bool ownWinter;
        private float[] weights = System.Array.Empty<float>(), share = System.Array.Empty<float>();

        internal static void Attach(GameObject root, C3Heightmap heightmap, C3RenderPipelineInstance rendering)
        {
            C3CellSeason own = LookOf(heightmap.Shown(C3CellSeason.Map));
            var blend = root.AddComponent<C3SeasonLookBlend>();
            blend.heightmap = heightmap;
            blend.rendering = rendering;
            blend.ownWinter = own == C3CellSeason.Winter;
            var looks = new List<C3MapRenderSelection>();
            foreach ((C3CellSeason season, C3MapRenderSelection look) in Looks)
            {
                if (season == own) continue;
                blend.blended.Add(season);
                looks.Add(look);
            }
            blend.weights = new float[looks.Count];
            blend.share = new float[looks.Count];
            rendering.SetBlendLooks(looks);
            rendering.SetWinterShare(blend.ownWinter ? 1f : 0f);
        }

        private void Update()
        {
            Camera? camera = Camera.main;
            if (camera == null) return;
            float ease = 1f - Mathf.Exp(-Time.unscaledDeltaTime / Settle);
            if (!heightmap.HasCellSeasons())
            {
                for (int index = 0; index < weights.Length; index++) weights[index] -= weights[index] * ease;
                Apply();
                return;
            }
            // The ground at the view's centre, on the plane at sea level.
            Transform view = camera.transform;
            float down = -view.forward.y;
            if (down < 0.05f) return;
            float distance = view.position.y / down;
            Vector3 centre = view.position + view.forward * distance;
            float span = Mathf.Clamp(distance * SpanFactor, SpanLeast, SpanMost);
            System.Array.Clear(share, 0, share.Length);
            for (int i = 0; i < Samples; i++)
                for (int j = 0; j < Samples; j++)
                {
                    float x = centre.x + (i / (Samples - 1f) - 0.5f) * span;
                    float z = centre.z + (j / (Samples - 1f) - 0.5f) * span;
                    int look = blended.IndexOf(LookOf(heightmap.ShownAt(x, z)));
                    if (look >= 0) share[look] += 1f / (Samples * Samples);
                }
            for (int index = 0; index < weights.Length; index++)
                weights[index] += (share[index] - weights[index]) * ease;
            Apply();
        }

        private void Apply()
        {
            rendering.SetBlendWeights(weights);
            float others = 0f;
            foreach (float weight in weights) others += weight;
            int winter = blended.IndexOf(C3CellSeason.Winter);
            rendering.SetWinterShare(ownWinter ? 1f - others : winter >= 0 ? weights[winter] : 0f);
        }
    }
}
