// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Decals;
using C3Terrain;
using C3Water;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3Presentation
{
    internal sealed class C3StaticEntitiesGraphicsPresentation : IDisposable
    {
        private readonly EntityManager entityManager;
        private readonly EntitiesGraphicsSystem graphics;
        private readonly List<Entity> entities = new();
        private readonly List<BatchMaterialID> materialIds = new();
        private readonly List<BatchMeshID> meshIds = new();
        // The water's material and its meshes' entities, which editor water edits reshape.
        private BatchMaterialID? waterMaterial;
        private readonly List<(Entity Entity, Mesh Mesh)> waterEntities = new();
        private int minimapLayer;
        // The first decal's entity.
        private int decalFirst;

        public C3StaticEntitiesGraphicsPresentation(
            EntityManager entityManager,
            EntitiesGraphicsSystem entitiesGraphics,
            C3TerrainInstance terrain,
            C3DecalInstance? decals = null,
            C3WaterInstance? water = null)
        {
            this.entityManager = entityManager;
            graphics = entitiesGraphics;
            minimapLayer = Math.Max(0, LayerMask.NameToLayer(C3MinimapTerrainCapture.MinimapLayerName));
            try
            {
                AddSharedMaterialMeshes(
                    "C3 Terrain",
                    terrain.Meshes,
                    terrain.Material,
                    ShadowCastingMode.Off,
                    receiveShadows: true,
                    renderingLayerMask: uint.MaxValue,
                    minimapLayer);
                if (decals != null)
                {
                    decalFirst = entities.Count;
                    AddPerMeshMaterials(
                        "C3 Decal",
                        decals.Meshes,
                        decals.MeshMaterials,
                        decals.MeshNonEnvironment,
                        ShadowCastingMode.Off,
                        receiveShadows: true,
                        renderingLayerMask: uint.MaxValue,
                        minimapLayer);
                }

                if (water?.HasWater == true)
                {
                    IReadOnlyList<Mesh> waterMeshes = water.Meshes ?? throw new InvalidOperationException(
                        "Water meshes are unavailable.");
                    Material waterMaterial = water.Material ?? throw new InvalidOperationException(
                        "Water material is unavailable.");
                    int first = entities.Count;
                    AddSharedMaterialMeshes(
                        "C3 Water",
                        waterMeshes,
                        waterMaterial,
                        ShadowCastingMode.Off,
                        receiveShadows: true,
                        water.RenderingLayerMask,
                        minimapLayer);
                    this.waterMaterial = materialIds[^1];
                    for (int index = 0; index < waterMeshes.Count; index++)
                        waterEntities.Add((entities[first + index], waterMeshes[index]));
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        // Terrain chunks a patch touched (C3TerrainInstance.RebuildArea):
        // their entities, the first ones, draw a replaced chunk's new mesh,
        // and every touched chunk in its new bounds.
        public void PatchTerrain(IReadOnlyList<(int Chunk, Mesh? Old)> chunks, IReadOnlyList<Mesh> meshes)
        {
            foreach ((int chunk, Mesh? old) in chunks)
            {
                Entity entity = entities[chunk];
                if (old != null)
                {
                    BatchMeshID mesh = graphics.RegisterMesh(meshes[chunk]);
                    graphics.UnregisterMesh(meshIds[chunk]);
                    meshIds[chunk] = mesh;
                    MaterialMeshInfo info = entityManager.GetComponentData<MaterialMeshInfo>(entity);
                    entityManager.SetComponentData(entity, new MaterialMeshInfo(info.MaterialID, mesh));
                }
                entityManager.SetComponentData(entity, new RenderBounds { Value = meshes[chunk].bounds.ToAABB() });
            }
        }

        // Map decals whose material changed (C3DecalInstance.Reseason).
        public void PatchDecals(C3DecalInstance decals, IReadOnlyList<int> changed)
        {
            foreach (int index in changed)
            {
                Entity entity = entities[decalFirst + index];
                BatchMaterialID material = graphics.RegisterMaterial(decals.MeshMaterials[index]);
                materialIds.Add(material);
                MaterialMeshInfo info = entityManager.GetComponentData<MaterialMeshInfo>(entity);
                entityManager.SetComponentData(entity, new MaterialMeshInfo(material, info.MeshID));
            }
        }

        // The water after an editor water edit (C3WaterInstance.SetFields):
        // new meshes get their entities, drawn at once; every water entity
        // takes its mesh's new bounds.
        public void PatchWater(C3WaterInstance water, IReadOnlyList<Mesh> added)
        {
            if (water.Material == null) return;
            waterMaterial ??= graphics.RegisterMaterial(water.Material);
            if (!materialIds.Contains(waterMaterial.Value)) materialIds.Add(waterMaterial.Value);
            foreach (Mesh mesh in added)
            {
                BatchMeshID meshId = graphics.RegisterMesh(mesh);
                meshIds.Add(meshId);
                AddEntity("C3 Water", new MaterialMeshInfo(waterMaterial.Value, meshId), ShadowCastingMode.Off,
                    receiveShadows: true, water.RenderingLayerMask, minimapLayer);
                entityManager.SetComponentEnabled<MaterialMeshInfo>(entities[^1], true);
                waterEntities.Add((entities[^1], mesh));
            }
            foreach ((Entity entity, Mesh mesh) in waterEntities)
                entityManager.SetComponentData(entity, new RenderBounds { Value = mesh.bounds.ToAABB() });
        }

        public void Dispose()
        {
            if (entityManager.World.IsCreated)
            {
                entityManager.CompleteAllTrackedJobs();
                foreach (Entity entity in entities)
                {
                    if (entityManager.Exists(entity))
                    {
                        entityManager.DestroyEntity(entity);
                    }
                }
            }

            entities.Clear();
            foreach (BatchMeshID meshId in meshIds)
            {
                graphics.UnregisterMesh(meshId);
            }

            foreach (BatchMaterialID materialId in materialIds)
            {
                graphics.UnregisterMaterial(materialId);
            }

            meshIds.Clear();
            materialIds.Clear();
        }

        private void AddSharedMaterialMeshes(
            string name,
            IReadOnlyList<Mesh> meshes,
            Material material,
            ShadowCastingMode shadowCastingMode,
            bool receiveShadows,
            uint renderingLayerMask,
            int layer)
        {
            if (meshes.Count == 0)
            {
                return;
            }

            Mesh[] meshArray = new Mesh[meshes.Count];
            for (int index = 0; index < meshArray.Length; index++)
            {
                meshArray[index] = meshes[index];
            }

            BatchMaterialID materialId = graphics.RegisterMaterial(material);
            materialIds.Add(materialId);
            for (int index = 0; index < meshArray.Length; index++)
            {
                BatchMeshID meshId = graphics.RegisterMesh(meshArray[index]);
                meshIds.Add(meshId);
                AddEntity(
                    name,
                    new MaterialMeshInfo(materialId, meshId),
                    shadowCastingMode,
                    receiveShadows,
                    renderingLayerMask,
                    layer);
            }
        }

        private void AddPerMeshMaterials(
            string name,
            IReadOnlyList<Mesh> meshes,
            IReadOnlyList<Material> materials,
            IReadOnlyList<bool> nonEnvironment,
            ShadowCastingMode shadowCastingMode,
            bool receiveShadows,
            uint renderingLayerMask,
            int minimapLayer)
        {
            if (meshes.Count != materials.Count || meshes.Count != nonEnvironment.Count)
            {
                throw new InvalidOperationException(
                    $"{name} mesh, material and owner counts differ.");
            }


            if (meshes.Count == 0)
            {
                return;
            }

            Mesh[] meshArray = new Mesh[meshes.Count];
            Material[] materialArray = new Material[materials.Count];
            for (int index = 0; index < meshArray.Length; index++)
            {
                meshArray[index] = meshes[index];
                materialArray[index] = materials[index];
            }

            for (int index = 0; index < meshArray.Length; index++)
            {
                BatchMaterialID materialId = graphics.RegisterMaterial(
                    materialArray[index]);
                BatchMeshID meshId = graphics.RegisterMesh(meshArray[index]);
                materialIds.Add(materialId);
                meshIds.Add(meshId);
                AddEntity(
                    name,
                    new MaterialMeshInfo(materialId, meshId),
                    shadowCastingMode,
                    receiveShadows,
                    renderingLayerMask,
                    nonEnvironment[index] ? 0 : minimapLayer);
            }
        }

        private void AddEntity(
            string name,
            MaterialMeshInfo materialMeshInfo,
            ShadowCastingMode shadowCastingMode,
            bool receiveShadows,
            uint renderingLayerMask,
            int layer)
        {
            Entity entity = entityManager.CreateEntity();
            RenderMeshDescription description = new(
                shadowCastingMode,
                receiveShadows,
                layer: layer,
                renderingLayerMask: renderingLayerMask);
            RenderMeshUtility.AddComponents(
                entity,
                entityManager,
                description,
                materialMeshInfo);
            entityManager.SetComponentEnabled<MaterialMeshInfo>(entity, false);
            if (!entityManager.HasComponent<LocalTransform>(entity))
            {
                entityManager.AddComponent<LocalTransform>(entity);
            }

            if (!entityManager.HasComponent<LocalToWorld>(entity))
            {
                entityManager.AddComponent<LocalToWorld>(entity);
            }

            entityManager.SetComponentData(entity, LocalTransform.Identity);
            entityManager.AddComponent<C3PresentationRenderEntity>(entity);
            entityManager.SetName(entity, name);
            entities.Add(entity);
        }
    }
}
