// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3MapGenerator;
using C3Objects;
using C3Rendering;
using C3Runtime;
using C3Assets;
using C3Terrain;
using C3Water;
using C3World;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Presentation
{
    internal static class C3GeneratedMapPreview
    {
        // addons: a running match's, so the preview shares its object
        // set; another content key would release that set while it draws.
        // shown: that match's presentation, whose surface shaders read again
        // after the preview's render.
        public static async Task<Texture2D> CreateAsync(
            C3Process process, string gameRoot, GeneratedMap map, CancellationToken cancellationToken,
            C3Runtime.C3AddonSet? addons = null, C3PresentationAttachment? shown = null)
        {
            C3FrameBudget? budget = Application.isPlaying ? new C3FrameBudget(8) : null;
            C3GeneratedMapPresentationInstance? geometry = null;
            C3MapObjectBuilder.PreparedMapObjects? objects = null;
            C3ObjectRenderResources? shared = null;
            GameObject? renderers = null;
            C3MinimapCaptureStage stage = C3MinimapCaptureStage.Geometry;
            try
            {
                // The first set in a process runs the asset stage: seconds, off the menu's frame.
                C3AssetSet assets = await Task.Run(() => addons == null
                    ? C3AssetSet.ForGameRoot(gameRoot)
                    : C3AssetSet.ForContent(gameRoot, addons), cancellationToken);
                C3ObjectCatalog catalog = await Task.Run(() => C3World.C3WorldCatalogLoader.LoadObjectsAsync(
                    gameRoot, assets, cancellationToken), cancellationToken);
                geometry = await C3GeneratedMapPresentationBuilder.BuildAsync(process, gameRoot, map,
                    Shader.Find("C3/Terrain Layers"), Shader.Find("C3/Water"), catalog, budget, cancellationToken,
                    publishSurface: false);
                C3ObjectVisualResolver visualResolver = new(catalog);
                // The match this setup starts finds these objects prepared.
                C3ObjectSeason season = C3ObjectSeasons.OfMap(map.Season);
                string set = C3SharedObjectResources.SetKey(Array.Empty<string>(), season);
                shared = budget == null ? null
                    : await process.ObjectResources.AcquireAsync(process, gameRoot, set, budget, cancellationToken, assets);
                objects = await C3MapObjectBuilder.PrepareAsync(process, Matrix4x4.identity, gameRoot,
                    map.MaskName, geometry.ObjectRecords, C3MapObjectBuilder.ResolveShader(null),
                    catalog, visualResolver, season,
                    null, budget, cancellationToken, sharedResources: shared, sharedSet: set,
                    seasonAt: C3EntitiesGraphicsWorldPresentation.ObjectSeasons(geometry.Terrain.Heightmap, season));
                // A renderer for each terrain and water mesh and each object
                // part: thousands of objects, made over frames under an
                // inactive parent, as one frame held the menu for them.
                renderers = C3GeneratedObject.Mark(new GameObject("C3 Minimap Renderers"));
                renderers.SetActive(false);
                renderers.layer = C3MinimapTerrainCapture.PreviewLayer;
                Transform parent = renderers.transform;
                foreach (Mesh mesh in geometry.Terrain.Meshes)
                    CreateRenderer(parent, mesh, geometry.Terrain.Material, Matrix4x4.identity);
                if (geometry.Water.Meshes != null && geometry.Water.Material != null)
                {
                    foreach (Mesh mesh in geometry.Water.Meshes)
                        CreateRenderer(parent, mesh, geometry.Water.Material, Matrix4x4.identity);
                }
                foreach (C3MapObjectBuilder.ObjectInstance instance in objects.Objects)
                {
                    foreach (C3MapObjectBuilder.PartInstance part in instance.Parts)
                    {
                        CreateRenderer(parent, objects.Resources.Meshes[part.Asset.MeshIndex],
                            objects.Resources.Materials[part.Asset.MaterialIndex],
                            instance.RootMatrix * part.LocalMatrix);
                        if (budget != null) await budget.YieldIfExceededAsync(cancellationToken);
                    }
                }

                stage = C3MinimapCaptureStage.Lighting;
                var environment = C3DefaultEnvironmentReader.Read(gameRoot);
                var settings = C3SceneRenderSettings.Load(process, gameRoot, environment,
                    C3MapRenderSelection.ForGenerated(map.Season));
                cancellationToken.ThrowIfCancellationRequested();

                GameObject prepared = renderers;
                renderers = null;
                return C3MinimapTerrainCapture.Capture(
                    geometry.Terrain.Heightmap, settings, root =>
                    {
                        // The capture's root owns them from here and destroys them with it.
                        prepared.transform.SetParent(root, false);
                        prepared.SetActive(true);
                    },
                    // Detailed for the room preview's zoom.
                    C3MinimapTerrainCapture.DetailedSize(new Vector2Int(240, 240)).x, cancellationToken,
                    geometry.Water.Surface, shown?.TerrainSurface);
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not C3MinimapCaptureException)
            {
                throw new C3MinimapCaptureException(stage, exception);
            }
            finally
            {
                C3GeneratedObject.Destroy(renderers);
                if (shared != null) C3SharedObjectResources.Return(shared);
                else objects?.Resources.Destroy();
                geometry?.Destroy();
            }
        }


        private static void CreateRenderer(Transform parent, Mesh mesh, Material material, Matrix4x4 matrix)
        {
            var gameObject = C3GeneratedObject.Mark(new GameObject(mesh.name));
            gameObject.layer = parent.gameObject.layer;
            Transform transform = gameObject.transform;
            transform.SetParent(parent, false);
            transform.localPosition = matrix.GetColumn(3);
            transform.localRotation = Quaternion.LookRotation(matrix.GetColumn(2), matrix.GetColumn(1));
            transform.localScale = new Vector3(
                matrix.GetColumn(0).magnitude * Mathf.Sign(matrix.determinant),
                matrix.GetColumn(1).magnitude, matrix.GetColumn(2).magnitude);
            gameObject.AddComponent<MeshFilter>().sharedMesh = mesh;
            MeshRenderer renderer = gameObject.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = material;
            renderer.shadowCastingMode = ShadowCastingMode.On;
            renderer.receiveShadows = true;
        }
    }
}
