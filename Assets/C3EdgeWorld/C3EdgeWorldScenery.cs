// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Gameplay;
using C3Objects;
using C3Presentation;
using C3Terrain;
using UnityEngine;
using UnityEngine.Rendering;

namespace C3EdgeWorld
{
    // The map's own scenery past the edge: each tree, bush, stone and mine
    // near a side stands again where the skirt mirrors its ground, with the
    // same model, season and scale. GPU instanced draws of the map's own
    // meshes and materials, culled by cell on the CPU: no entities, no
    // selection, no minimap, no gameplay. Mine deposits and the ground marks
    // around them are left out: their models suit the camera's side of their
    // hole, so a mirror image shows the cut, and copies of mines no one can
    // reach would only mislead; the skirt leaves out their stamps too
    // (StampedVertices). Copies next to the map cast shadows as the map's do.
    // Copies follow the map's scenery as it is edited: each object's copies
    // come and go with it, and nothing else is recomputed.
    internal sealed class C3EdgeWorldScenery
    {
        // How far past the edge scenery stands; it thins out past Dense.
        // Small plants (grass, flowers) only fill the near band.
        internal const float Reach = 128f;
        private const float Dense = 24f;
        private const float FarDensity = 0.3f;
        private const float SmallReach = 16f;
        private const float SmallHeight = 2.5f;
        // Copies cull in square cells of this size.
        private const float CullingCell = 32f;
        // Copies cast shadows this close to the map; farther out they cost
        // more than the rest of the edge world together.
        private const float ShadowReach = 24f;

        // A stamp reaches this far around its object's model.
        private const float StampMargin = 2f;

        private readonly C3EdgeWorldShape shape;
        private readonly Dictionary<(C3RenderResourceGroup, int, int, bool), int> kindIndices = new();
        private readonly List<(Mesh Mesh, Material Material, bool Shadows)> kinds = new();
        private readonly Dictionary<long, Cell> cells = new();
        private readonly Dictionary<ulong, List<(Cell Cell, int Kind, Matrix4x4 Matrix)>> copies = new();
        private readonly List<List<Matrix4x4>> visible = new();
        private readonly Plane[] planes = new Plane[6];

        internal C3EdgeWorldScenery(C3EdgeWorldShape shape) => this.shape = shape;

        // Copies, counting each part of a model.
        internal int Count { get; private set; }

        // Whether an object at this point can have copies: within reach of a side.
        internal bool Near(float x, float z) => Near(x, z, Inner);

        // The half sizes of the part of the map whose objects have no copies.
        internal Vector2 Inner => new(shape.HalfWidth - Reach, shape.HalfHeight - Reach);

        internal static bool Near(float x, float z, Vector2 inner) => Mathf.Abs(x) >= inner.x || Mathf.Abs(z) >= inner.y;

        // Whether this object stands again past the edge: scenery that is no
        // mine and no stamp. A map record naming a player is that player's
        // object, whatever its race; placed objects carry their owner's name.
        // Fields are a mill's own wheat; the edge never grows any.
        internal static bool Copied(C3Gameplay.C3Scenery scenery, C3ReplicaRenderTemplate template, bool fromMap) =>
            template.Instance.Kind == C3MapObjectKind.Environment &&
            !(fromMap && C3MinimapTerrainCapture.NamesNonEnvironmentPlayer(template.Instance.Record)) &&
            !template.Instance.Record.BaseName.Equals(scenery.FieldModel, System.StringComparison.OrdinalIgnoreCase) &&
            !Stamps(scenery, template);

        // Replaces the object's copies with those of this template and pose.
        internal void Set(ulong id, C3ReplicaRenderTemplate template, Vector3 origin, float yaw)
        {
            Remove(id);
            var added = new List<(Cell, int, Matrix4x4)>();
            C3MapObjectBuilder.ObjectInstance instance = template.Instance;
            float reach = Height(template) < SmallHeight ? SmallReach : Reach;
            foreach ((float x, bool flipX) in Images(origin.x, shape.HalfWidth))
            {
                foreach ((float z, bool flipZ) in Images(origin.z, shape.HalfHeight))
                {
                    if (!flipX && !flipZ && x == origin.x && z == origin.z) continue;
                    float distance = shape.SquareDistance(x, z);
                    if (distance <= 0f || distance > reach) continue;
                    int seedX = Mathf.RoundToInt(x * 8f);
                    int seedZ = Mathf.RoundToInt(z * 8f);
                    float keep = distance <= Dense ? 1f : Mathf.Lerp(1f, FarDensity, (distance - Dense) / (Reach - Dense));
                    // Past a corner an object would stand four times
                    // over, too plainly a reflection.
                    if (flipX && flipZ) keep *= 0.5f;
                    if (C3EdgeWorldShape.Hash(seedX, seedZ) > keep) continue;
                    // The ground's mirror wanders (C3EdgeWorldShape.Mirror);
                    // scenery follows it, and strays a little more, so
                    // neither reads as a reflection.
                    (float warpX, float warpZ) = shape.Warp(x, z, shape.Distance(x, z));
                    float stray = Mathf.Min(distance * 0.6f, 8f);
                    float placedX = x - warpX + (C3EdgeWorldShape.Hash(seedX + 7, seedZ) - 0.5f) * 2f * stray;
                    float placedZ = z - warpZ + (C3EdgeWorldShape.Hash(seedX, seedZ + 7) - 0.5f) * 2f * stray;
                    if (shape.SquareDistance(placedX, placedZ) <= 0f) continue;
                    float y = shape.Height(placedX, placedZ);
                    // Mirrored land the open sea has taken keeps no scenery.
                    if (shape.WaterLevel is float level && y < level) continue;
                    float heading = flipX || flipZ ? 360f * C3EdgeWorldShape.Hash(seedZ, seedX) : yaw;
                    bool shadows = shape.SquareDistance(placedX, placedZ) <= ShadowReach;
                    Matrix4x4 root = Matrix4x4.TRS(new Vector3(placedX, y, placedZ),
                        Quaternion.Euler(0f, heading, 0f), Vector3.one);
                    long cellKey = CellOf(placedX, placedZ);
                    if (!cells.TryGetValue(cellKey, out Cell? cell)) cells[cellKey] = cell = new Cell();
                    foreach (C3MapObjectBuilder.PartInstance part in instance.Parts)
                    {
                        if (part.GatheringToolVariant != C3GatheringToolVariant.None) continue;
                        var key = (template.Resources, part.Asset.MeshIndex, part.Asset.MaterialIndex, shadows);
                        if (!kindIndices.TryGetValue(key, out int kind))
                        {
                            kind = kinds.Count;
                            kindIndices.Add(key, kind);
                            Material material = template.Resources.Materials[part.Asset.MaterialIndex];
                            material.enableInstancing = true;
                            kinds.Add((template.Resources.Meshes[part.Asset.MeshIndex], material, shadows));
                            visible.Add(new List<Matrix4x4>());
                        }

                        Matrix4x4 matrix = root * part.LocalMatrix;
                        if (!cell.Kinds.TryGetValue(kind, out List<Matrix4x4>? matrices))
                            cell.Kinds[kind] = matrices = new List<Matrix4x4>();
                        matrices.Add(matrix);
                        // A removed copy leaves its cell's bounds as they were: culling
                        // only draws a little more.
                        Bounds world = GeometryUtility.CalculateBounds(Corners(kinds[kind].Mesh.bounds), matrix);
                        if (cell.Bounds.size == Vector3.zero) cell.Bounds = world;
                        else cell.Bounds.Encapsulate(world);
                        added.Add((cell, kind, matrix));
                        Count++;
                    }
                }
            }

            if (added.Count != 0) copies[id] = added;
        }

        internal void Remove(ulong id)
        {
            if (!copies.Remove(id, out var removed)) return;
            foreach ((Cell cell, int kind, Matrix4x4 matrix) in removed)
            {
                cell.Kinds[kind].Remove(matrix);
                Count--;
            }
        }

        // Draws what the camera can see, this frame, in every camera.
        internal void Draw(Camera camera)
        {
            GeometryUtility.CalculateFrustumPlanes(camera, planes);
            foreach (List<Matrix4x4> list in visible) list.Clear();
            Bounds drawn = default;
            bool any = false;
            foreach (Cell cell in cells.Values)
            {
                if (cell.Bounds.size == Vector3.zero || !GeometryUtility.TestPlanesAABB(planes, cell.Bounds)) continue;
                foreach ((int kind, List<Matrix4x4> matrices) in cell.Kinds) visible[kind].AddRange(matrices);
                if (!any) drawn = cell.Bounds;
                else drawn.Encapsulate(cell.Bounds);
                any = true;
            }

            for (int kind = 0; kind < visible.Count; kind++)
            {
                if (visible[kind].Count == 0) continue;
                (Mesh mesh, Material material, bool shadows) = kinds[kind];
                RenderParams parameters = new(material)
                {
                    worldBounds = drawn,
                    shadowCastingMode = shadows ? ShadowCastingMode.On : ShadowCastingMode.Off,
                    receiveShadows = true,
                    layer = 0,
                    lightProbeUsage = LightProbeUsage.Off
                };
                for (int subMesh = 0; subMesh < mesh.subMeshCount; subMesh++)
                {
                    Graphics.RenderMeshInstanced(parameters, mesh, subMesh, visible[kind]);
                }
            }
        }

        // The map's terrain vertices under the objects left out and their
        // stamps: past the edge the skirt lays plain ground there, neither
        // the stamp nor the hole the map leaves for the model (alphanull).
        // Indexed as the heightmap's vertices, x by y.
        internal static bool[] StampedVertices(
            C3Gameplay.C3Scenery scenery, IEnumerable<(C3ReplicaRenderTemplate Template, Matrix4x4 Root)> objects,
            C3Heightmap heightmap)
        {
            bool[] stamped = new bool[(heightmap.Width + 1) * (heightmap.Height + 1)];
            foreach ((C3ReplicaRenderTemplate template, Matrix4x4 root) in objects)
            {
                C3MapObjectBuilder.ObjectInstance instance = template.Instance;
                if (!Stamps(scenery, template)) continue;
                Bounds bounds = default;
                bool any = false;
                foreach (C3MapObjectBuilder.PartInstance part in instance.Parts)
                {
                    Bounds world = GeometryUtility.CalculateBounds(
                        Corners(template.Resources.Meshes[part.Asset.MeshIndex].bounds),
                        root * part.LocalMatrix);
                    if (!any) bounds = world;
                    else bounds.Encapsulate(world);
                    any = true;
                }
                if (!any) continue;
                bounds.Expand(2f * StampMargin);
                int fromX = Mathf.Max(Mathf.FloorToInt(bounds.min.x + heightmap.Width * 0.5f), 0);
                int toX = Mathf.Min(Mathf.CeilToInt(bounds.max.x + heightmap.Width * 0.5f), heightmap.Width);
                int fromY = Mathf.Max(Mathf.FloorToInt(heightmap.Height * 0.5f - bounds.max.z), 0);
                int toY = Mathf.Min(Mathf.CeilToInt(heightmap.Height * 0.5f - bounds.min.z), heightmap.Height);
                for (int x = fromX; x <= toX; x++)
                {
                    for (int y = fromY; y <= toY; y++) stamped[x * (heightmap.Height + 1) + y] = true;
                }
            }

            return stamped;
        }

        // A mine deposit, or a mesh laid on the ground (the stamps around
        // mines among them).
        internal static bool Stamps(C3Gameplay.C3Scenery scenery, C3ReplicaRenderTemplate template) =>
            Stamps(scenery, template.Instance.Record.BaseName);

        internal static bool Mine(C3Gameplay.C3Scenery scenery, C3ReplicaRenderTemplate template) =>
            scenery.DepositKind(template.Instance.Record.BaseName.ToLowerInvariant()) != default;

        private static bool Stamps(C3Gameplay.C3Scenery scenery, string name) =>
            scenery.DepositKind(name.ToLowerInvariant()) != default ||
            name.Contains("terrainmesh", System.StringComparison.OrdinalIgnoreCase);

        private static long CellOf(float x, float z) =>
            (long)Mathf.Floor(z / CullingCell) * 100000L + (long)Mathf.Floor(x / CullingCell);

        private static Vector3[] Corners(Bounds bounds)
        {
            Vector3[] corners = new Vector3[8];
            for (int corner = 0; corner < 8; corner++)
            {
                corners[corner] = bounds.center + Vector3.Scale(bounds.extents, new Vector3(
                    (corner & 1) == 0 ? -1 : 1, (corner & 2) == 0 ? -1 : 1, (corner & 4) == 0 ? -1 : 1));
            }

            return corners;
        }

        private sealed class Cell
        {
            public Bounds Bounds;
            public readonly Dictionary<int, List<Matrix4x4>> Kinds = new();
        }

        // How tall a template stands, from its parts' mesh bounds.
        private static float Height(C3ReplicaRenderTemplate template)
        {
            float top = 0f;
            foreach (C3MapObjectBuilder.PartInstance part in template.Instance.Parts)
            {
                Bounds bounds = template.Resources.Meshes[part.Asset.MeshIndex].bounds;
                for (int corner = 0; corner < 8; corner++)
                {
                    Vector3 point = bounds.center + Vector3.Scale(bounds.extents, new Vector3(
                        (corner & 1) == 0 ? -1 : 1, (corner & 2) == 0 ? -1 : 1, (corner & 4) == 0 ? -1 : 1));
                    top = Mathf.Max(top, part.LocalMatrix.MultiplyPoint3x4(point).y);
                }
            }

            return top;
        }

        // The positions a coordinate mirrors to past the map's sides within
        // reach, the coordinate itself included: the skirt's ground folds
        // the map back and forth (C3EdgeWorldShape.Fold).
        private static IEnumerable<(float Value, bool Mirrored)> Images(float value, float half)
        {
            float period = 4f * half;
            for (int turn = -1; turn <= 1; turn++)
            {
                float shifted = value + turn * period;
                if (Mathf.Abs(shifted) <= half + Reach) yield return (shifted, false);
                float mirrored = 2f * half - value + turn * period;
                if (Mathf.Abs(mirrored) <= half + Reach) yield return (mirrored, true);
            }
        }
    }
}
