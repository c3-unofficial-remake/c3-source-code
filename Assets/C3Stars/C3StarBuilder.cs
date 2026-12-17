// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using C3Rendering;
using C3Runtime;
using C3Assets;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Stars
{
    public static class C3StarBuilder
    {
        public static C3StarInstance Build(
            string gameRoot,
            string mapPath,
            C3MapEnvironment environment,
            Shader starShader)
        {
            C3MapStars stars = environment.Skydome.Stars;
            if (!environment.Skydome.Visible || !stars.Visible)
            {
                Debug.Log(
                    $"Cossacks 3 map {Path.GetFileName(mapPath)} has no visible stars");
                return new C3StarInstance(null, Array.Empty<C3StarState>(), stars);
            }

            Shader shader = starShader != null
                ? starShader
                : Shader.Find("C3/Star");
            if (shader == null)
            {
                throw new InvalidOperationException(
                    "The C3 star shader is not available");
            }

            Material? material = null;
            try
            {
                material = new Material(shader)
                {
                    name = "C3 Stars",
                    renderQueue = (int)RenderQueue.Background + 1
                };
                material.SetVector("_C3SkyScale", LoadScale(gameRoot));
                material.SetFloat("_C3StarRadius", stars.Radius);
                material.SetFloat("_C3StarTwinkle", stars.Twinkle ? 1f : 0f);
                C3GeneratedObject.Mark(material);

                List<C3StarState> initialStates = new(stars.MaximumCount);
                foreach (C3MapStar star in stars.Stars)
                {
                    C3StarState state = C3StarState.FromMap(star);
                    if (state.Active != 0)
                    {
                        initialStates.Add(state);
                    }
                }

                foreach (C3MapStar star in stars.Stars)
                {
                    C3StarState state = C3StarState.FromMap(star);
                    if (state.Active == 0)
                    {
                        initialStates.Add(state);
                    }
                }

                while (initialStates.Count < stars.MaximumCount)
                {
                    initialStates.Add(default);
                }

                Debug.Log(
                    $"Loaded {stars.Stars.Count:N0} of {stars.MaximumCount:N0} " +
                    $"Cossacks 3 stars from {Path.GetFileName(mapPath)}");
                return new C3StarInstance(material, initialStates, stars);
            }
            catch
            {
                if (material != null) C3GeneratedObject.Destroy(material);
                throw;
            }
        }

        private static Vector3 LoadScale(string gameRoot)
        {
            Vector3 scale = C3Assets.C3AssetSet.ForGameRoot(gameRoot).Of("environment").SkydomeScale.Vector;
            if (!float.IsFinite(scale.x) || scale.x <= 0f ||
                !float.IsFinite(scale.y) || scale.y <= 0f ||
                !float.IsFinite(scale.z) || scale.z <= 0f)
            {
                throw new InvalidDataException(
                    $"Invalid Cossacks 3 skydome scale: {scale}");
            }

            return scale;
        }
    }

    public sealed class C3StarInstance
    {
        private Material? material;
        private IReadOnlyList<C3StarState>? initialStates;
        private C3MapStars? settings;

        internal C3StarInstance(
            Material? material,
            IReadOnlyList<C3StarState> initialStates,
            C3MapStars? settings)
        {
            this.material = material;
            this.initialStates = initialStates;
            this.settings = settings;
        }

        internal bool HasStars => material != null;
        internal Material? Material => material;
        internal IReadOnlyList<C3StarState>? InitialStates => initialStates;
        internal C3MapStars? Settings => settings;

        public void Destroy()
        {
            if (material != null) C3GeneratedObject.Destroy(material);
            material = null;
            initialStates = null;
            settings = null;
        }
    }
}
