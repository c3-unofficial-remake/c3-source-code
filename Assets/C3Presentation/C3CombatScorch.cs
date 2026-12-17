// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using C3Decals;
using C3Objects;
using C3Runtime;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Presentation
{
    internal sealed class C3CombatScorch : IDisposable
    {
        private readonly Dictionary<string, (Material Material, Texture2D Texture, Mesh Shape, Vector2 Size)> assets = new();
        private readonly List<(string Name, Vector3 Position, float Angle, float Started)> stamps = new();
        private readonly MaterialPropertyBlock properties = new();

        public int Count => stamps.Count;

        public void Clear() => stamps.Clear();

        private C3CombatScorch() { }

        public static async ValueTask<C3CombatScorch> CreateAsync(C3Process process, string gameRoot,
            IEnumerable<string> names, int season, C3FrameBudget? budget, CancellationToken cancellationToken)
        {
            var result = new C3CombatScorch();
            try { await result.PrepareAsync(process, gameRoot, names, season, budget, cancellationToken); return result; }
            catch { result.Dispose(); throw; }
        }

        private async ValueTask PrepareAsync(C3Process process, string gameRoot, IEnumerable<string> names, int season,
            C3FrameBudget? budget, CancellationToken cancellationToken)
        {
            var catalog = budget == null ? new C3DecalCatalog(process, gameRoot) :
                await Task.Run(() => new C3DecalCatalog(process, gameRoot), cancellationToken);
            C3SettingsValues settings = process.Settings.Current;
            foreach (string name in names)
            {
                if (assets.ContainsKey(name)) continue;
                C3DecalMaterialDefinition definition = catalog.Resolve(name, season);
                Texture2D? texture = null;
                Material? material = null;
                Mesh? shape = null;
                try
                {
                    texture = budget == null
                        ? C3ObjectTextureReader.Read(settings, catalog.ResolveTexturePath(definition),
                            TextureWrapMode.Clamp, definition.FilterMode, ignoreDetailLevel: false)
                        : await C3ObjectTextureReader.ReadAsync(settings, catalog.ResolveTexturePath(definition),
                            TextureWrapMode.Clamp, definition.FilterMode, false, budget, cancellationToken);
                    if (budget != null) await budget.YieldIfExceededAsync(cancellationToken);
                    material = C3GeneratedObject.Mark(new Material(Shader.Find("C3/Decal"))
                    {
                        name = "C3 scorch " + name,
                        renderQueue = (int)RenderQueue.Transparent - 10
                    });
                    C3DecalBuilder.ApplyMaterialDefinition(material, definition, texture);
                    material.SetFloat("_C3Drape", 1);
                    material.SetFloat("_C3DrapeLift", 0.01f);
                    Vector2 size = catalog.Size(name);
                    shape = C3TerrainIndicator.Quad(name, Mathf.Max(size.x, size.y));
                    assets.Add(name, (material, texture, shape, size));
                }
                catch
                {
                    C3GeneratedObject.Destroy(shape);
                    C3GeneratedObject.Destroy(material);
                    C3GeneratedObject.Destroy(texture);
                    throw;
                }
            }
        }

        public void Add(string name, Vector3 position, float angle, float now) =>
            stamps.Add((name, position, angle, now));

        public void Render(float now)
        {
            for (int index = stamps.Count - 1; index >= 0; index--)
            {
                var stamp = stamps[index];
                float alpha = 1f - (now - stamp.Started) / 20f;
                if (alpha <= 0)
                {
                    stamps.RemoveAt(index);
                    continue;
                }
                var asset = assets[stamp.Name];
                Vector4 diffuse = asset.Material.GetVector("_DiffuseColor");
                diffuse.w *= alpha;
                properties.SetVector("_DiffuseColor", diffuse);
                var parameters = new RenderParams(asset.Material)
                {
                    matProps = properties, shadowCastingMode = ShadowCastingMode.Off,
                    receiveShadows = false, lightProbeUsage = LightProbeUsage.Off
                };
                Graphics.RenderMesh(parameters, asset.Shape, 0, Matrix4x4.TRS(
                    new Vector3(stamp.Position.x, 0, stamp.Position.z),
                    Quaternion.Euler(0, stamp.Angle, 0), new Vector3(asset.Size.x, 1, asset.Size.y)));
            }
        }

        public void Dispose()
        {
            foreach (var asset in assets.Values)
            {
                C3GeneratedObject.Destroy(asset.Material);
                C3GeneratedObject.Destroy(asset.Texture);
                C3GeneratedObject.Destroy(asset.Shape);
            }
            assets.Clear();
            stamps.Clear();
        }
    }
}
