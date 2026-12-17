// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3MapGenerator;
using C3Navigation;
using C3Objects;
using C3Runtime;
using C3Terrain;
using C3Water;
using UnityEngine;

namespace C3Presentation
{
    public static class C3GeneratedMapPresentationBuilder
    {
        internal static C3GeneratedMapPresentationInstance Build(
            C3Process process,
            string gameRoot,
            GeneratedMap generated,
            IReadOnlyList<C3MapObjectRecord> records,
            C3ObjectCatalog objects,
            Shader terrainShader,
            Shader waterShader,
            float waterSurfaceOffset)
        {
            return BuildAsync(process, gameRoot, generated, terrainShader, waterShader,
                objects, null, CancellationToken.None, records, waterSurfaceOffset: waterSurfaceOffset).GetAwaiter().GetResult();
        }

        internal static async ValueTask<C3GeneratedMapPresentationInstance> BuildAsync(
            C3Process process, string gameRoot, GeneratedMap generated, Shader terrainShader, Shader waterShader,
            C3ObjectCatalog objects,
            C3FrameBudget? budget, CancellationToken cancellationToken,
            IReadOnlyList<C3MapObjectRecord>? records = null, bool publishSurface = true, float? waterSurfaceOffset = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(gameRoot))
            {
                throw new ArgumentException(
                    "The Cossacks installation path is empty.",
                    nameof(gameRoot));
            }

            ValidateGeneratedMap(generated);
            GameObject root = new($"[C3 Generated Map] {generated.MaskName}");
            root.SetActive(false);
            C3TerrainInstance? terrain = null;
            C3WaterInstance? water = null;
            try
            {
                C3TerrainMap terrainMap = CreateTerrainMap(generated);
                terrain = await C3TerrainBuilder.BuildAsync(
                    process,
                    gameRoot,
                    objects.Assets.Addons,
                    generated.MaskName,
                    terrainMap,
                    C3TerrainMaterialRegistry.PaletteOf((C3CellSeason)(generated.Season + 1)),
                    terrainShader, budget, cancellationToken);

                records ??= C3GeneratedMapObjectRecords.Create(generated, objects);
                water = await C3WaterBuilder.BuildAsync(
                    process,
                    gameRoot,
                    generated.MaskName,
                    CreateWaterMap(generated),
                    terrain.Heightmap,
                    waterShader, budget, cancellationToken, publishSurface, waterSurfaceOffset);
                C3GeneratedObject.MarkHierarchy(root);
                return new C3GeneratedMapPresentationInstance(
                    root,
                    terrain,
                    records,
                    water);
            }
            catch
            {
                terrain?.Destroy();
                water?.Destroy();
                C3GeneratedObject.Destroy(root);
                throw;
            }
        }

        private static C3TerrainMap CreateTerrainMap(GeneratedMap generated)
        {
            int width = generated.Width;
            int height = generated.Height;
            float[] heights = new float[checked((width + 1) * (height + 1))];
            for (int x = 0; x <= width; x++)
            {
                for (int y = 0; y <= height; y++)
                {
                    heights[x * (height + 1) + y] = generated.Heights[x, y];
                }
            }

            C3TerrainCell[] cells = new C3TerrainCell[checked(width * height)];
            for (int x = 0; x < width; x++)
            {
                for (int y = 0; y < height; y++)
                {
                    TileRecord tile = generated.Tiles[x, y];
                    cells[x * height + y] = C3TerrainCell.Create(
                        MaterialIndex(tile.TopLeft, x, y, "top-left"),
                        MaterialIndex(tile.BottomLeft, x, y, "bottom-left"),
                        MaterialIndex(tile.TopRight, x, y, "top-right"),
                        MaterialIndex(tile.BottomRight, x, y, "bottom-right"),
                        0, (C3CellSeason)(generated.Seasons?[x, y] ?? 0));
                }
            }

            int navigationWidth = width * 2;
            int navigationHeight = height * 2;
            int[] tags = new int[checked(navigationWidth * navigationHeight)];
            for (int row = 0; row < navigationHeight; row++)
            {
                for (int column = 0; column < navigationWidth; column++)
                {
                    tags[row * navigationWidth + column] =
                        generated.Collision[column, row];
                }
            }

            C3Heightmap heightmap = C3Heightmap.Create(
                width,
                height,
                heights,
                cells);
            heightmap.MapSeason = (C3CellSeason)(generated.Season + 1);
            C3NavigationGrid grid = new(
                navigationWidth,
                navigationHeight,
                0.5f,
                C3NavigationGridRowDirection.NegativeZ,
                tags);
            return C3TerrainMap.Create(
                heightmap,
                grid,
                4,
                0.5f,
                0,
                0);
        }

        private static byte MaterialIndex(
            int tile,
            int x,
            int y,
            string corner)
        {
            if ((uint)tile > byte.MaxValue)
            {
                throw new InvalidDataException(
                    $"Generated terrain tile index {tile} at {x},{y} " +
                    $"({corner}) " +
                    "cannot be represented by C3TerrainCell.");
            }

            return (byte)tile;
        }

        private static C3WaterMap CreateWaterMap(GeneratedMap generated)
        {
            List<C3WaterField> fields = new(generated.WaterFields.Count);
            for (int index = 0; index < generated.WaterFields.Count; index++)
            {
                GeneratedWaterField field = generated.WaterFields[index];
                fields.Add(new C3WaterField(
                    $"generated water {index}",
                    field.Height,
                    field.Width,
                    field.Y,
                    field.X,
                    field.Z));
            }

            return new C3WaterMap(
                currentWaterIndex: -1,
                waterFieldsVersion: 0,
                fields);
        }

        private static void ValidateGeneratedMap(GeneratedMap generated)
        {
            if (generated.Parameters == null)
            {
                throw new InvalidDataException(
                    "Generated map parameters are missing.");
            }

            int width = generated.Width;
            int height = generated.Height;
            if (string.IsNullOrWhiteSpace(generated.MaskName))
            {
                throw new InvalidDataException(
                    "Generated map mask name is missing.");
            }

            if (generated.Heights == null ||
                generated.Heights.GetLength(0) != width + 1 ||
                generated.Heights.GetLength(1) != height + 1)
            {
                throw new InvalidDataException(
                    "Generated heightmap must contain width+1 by height+1 samples.");
            }

            if (generated.Tiles == null ||
                generated.Tiles.GetLength(0) != width ||
                generated.Tiles.GetLength(1) != height)
            {
                throw new InvalidDataException(
                    "Generated terrain tiles must contain width by height cells.");
            }

            if (generated.Collision == null ||
                generated.Collision.GetLength(0) != width * 2 ||
                generated.Collision.GetLength(1) != height * 2)
            {
                throw new InvalidDataException(
                    "Generated collision grid must contain 2*width by 2*height cells.");
            }

            if (generated.EnvironmentObjects == null)
            {
                throw new InvalidDataException(
                    "Generated environment objects are missing.");
            }

            if (generated.WaterFields == null)
            {
                throw new InvalidDataException(
                    "Generated water fields are missing.");
            }

            if (generated.PlayerSpawns == null)
            {
                throw new InvalidDataException(
                    "Generated player spawns are missing.");
            }

            if (generated.PlayerSpawns.Count != generated.Parameters.Players)
            {
                throw new InvalidDataException(
                    $"Generated map has {generated.PlayerSpawns.Count} player " +
                    $"spawns, expected {generated.Parameters.Players}.");
            }
        }

    }

    public sealed class C3GeneratedMapPresentationInstance
    {
        private GameObject? root;
        private C3TerrainInstance? terrain;
        private C3WaterInstance? water;

        internal C3GeneratedMapPresentationInstance(
            GameObject root,
            C3TerrainInstance terrain,
            IReadOnlyList<C3MapObjectRecord> objectRecords,
            C3WaterInstance water)
        {
            this.root = root;
            this.terrain = terrain;
            ObjectRecords = objectRecords;
            this.water = water;
        }

        public GameObject Root => root ?? throw new ObjectDisposedException(
            nameof(C3GeneratedMapPresentationInstance));

        public C3TerrainInstance Terrain => terrain ?? throw new ObjectDisposedException(
            nameof(C3GeneratedMapPresentationInstance));

        public IReadOnlyList<C3MapObjectRecord> ObjectRecords { get; }

        public C3WaterInstance Water => water ?? throw new ObjectDisposedException(
            nameof(C3GeneratedMapPresentationInstance));

        public void Destroy()
        {
            terrain?.Destroy();
            terrain = null;
            water?.Destroy();
            water = null;
            C3GeneratedObject.Destroy(root);
            root = null;
        }
    }
}
