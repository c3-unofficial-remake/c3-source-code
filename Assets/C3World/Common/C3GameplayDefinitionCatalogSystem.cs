// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Collections;
using Unity.Entities;
using Unity.Entities.Serialization;
using Unity.Mathematics;
using System;
using System.Collections.Generic;
using System.Linq;
using C3World;

namespace C3Gameplay
{
    // Holds the world's share of its catalog blob and gives it back when the
    // world goes. It never updates.
    [DisableAutoCreation]
    public sealed partial class C3WorldCatalogLifetimeSystem : SystemBase
    {
        private C3NationUnitCatalog? held;

        internal BlobAssetReference<C3NationUnitCatalogBlob> Hold(C3NationUnitCatalog catalog)
        {
            if (held != null)
            {
                throw new InvalidOperationException("The world already holds a catalog blob.");
            }

            BlobAssetReference<C3NationUnitCatalogBlob> blob = C3NationUnitCatalogBlobs.Acquire(catalog);
            held = catalog;
            return blob;
        }

        protected override void OnCreate() => Enabled = false;

        protected override void OnDestroy()
        {
            if (held != null)
            {
                C3NationUnitCatalogBlobs.Release(held);
                held = null;
            }
        }

        protected override void OnUpdate()
        {
        }
    }

    // Worlds of one catalog share its blob: it is immutable, and its hit
    // meshes make it large enough that a build per world cost each world
    // seconds. A root catalog's blob is built once and kept, and its
    // definitions drop their combat geometry then, so the hit meshes live
    // only in it. A renumbered catalog's blob is a copy of its root's with
    // its own numbering; the newest one outlives its worlds, so the next
    // match or test reuses it, and an older one goes with its last world.
    internal static class C3NationUnitCatalogBlobs
    {
        private sealed class Entry
        {
            public BlobAssetReference<C3NationUnitCatalogBlob> Blob;
            public int Users;
        }

        [C3Runtime.C3ProcessShared("refcounted immutable blobs by catalog, which worlds share")]
        private static readonly Dictionary<C3NationUnitCatalog, Entry> entries = new();
        [C3Runtime.C3ProcessShared("which renumbered catalog's blob the shared blobs keep between worlds")]
        private static C3NationUnitCatalog? newest;

        static C3NationUnitCatalogBlobs() =>
            AppDomain.CurrentDomain.DomainUnload += (_, _) => DisposeAll();

        public static BlobAssetReference<C3NationUnitCatalogBlob> Acquire(C3NationUnitCatalog catalog)
        {
            lock (entries)
            {
                BlobAssetReference<C3NationUnitCatalogBlob> root = RootBlob(catalog.Root ?? catalog);
                if (catalog.Root == null) return root;
                if (!ReferenceEquals(newest, catalog))
                {
                    C3NationUnitCatalog? previous = newest;
                    newest = catalog;
                    if (previous != null && entries.TryGetValue(previous, out Entry? stale) && stale.Users == 0)
                    {
                        stale.Blob.Dispose();
                        entries.Remove(previous);
                    }
                }

                if (!entries.TryGetValue(catalog, out Entry? entry))
                {
                    entry = new Entry { Blob = Renumbered(root, catalog) };
                    entries.Add(catalog, entry);
                }

                entry.Users++;
                return entry.Blob;
            }
        }

        public static void Release(C3NationUnitCatalog catalog)
        {
            lock (entries)
            {
                // Domain unload may free every blob before it disposes the worlds.
                if (catalog.Root == null || !entries.TryGetValue(catalog, out Entry? entry))
                {
                    return;
                }

                entry.Users--;
                if (entry.Users == 0 && !ReferenceEquals(newest, catalog))
                {
                    entry.Blob.Dispose();
                    entries.Remove(catalog);
                }
            }
        }

        // Call under the entries lock.
        private static BlobAssetReference<C3NationUnitCatalogBlob> RootBlob(C3NationUnitCatalog root)
        {
            if (entries.TryGetValue(root, out Entry? entry)) return entry.Blob;
            BlobAssetReference<C3NationUnitCatalogBlob> blob = C3NationUnitCatalogBlobBuilder.Build(root);
            for (int offset = 0; offset < root.Count; offset++) root.DefinitionAt(offset).Definition.DropCombatGeometry();
            entries.Add(root, new Entry { Blob = blob });
            return blob;
        }

        private static unsafe BlobAssetReference<C3NationUnitCatalogBlob> Renumbered(
            BlobAssetReference<C3NationUnitCatalogBlob> root, C3NationUnitCatalog catalog)
        {
            using var writer = new MemoryBinaryWriter();
            writer.Write(root);
            using var reader = new MemoryBinaryReader(writer.Data, writer.Length);
            BlobAssetReference<C3NationUnitCatalogBlob> blob = reader.Read<C3NationUnitCatalogBlob>();
            for (int offset = 0; offset < catalog.Count; offset++)
            {
                catalog.Root!.TryResolve(catalog.DefinitionAt(offset).Id, out C3NationUnitIndex index, out _);
                blob.Value.NationUnits[offset + 1] = root.Value.NationUnits[index.BlobArrayIndex];
            }
            return blob;
        }

        private static void DisposeAll()
        {
            lock (entries)
            {
                foreach (Entry entry in entries.Values)
                {
                    entry.Blob.Dispose();
                }

                entries.Clear();
                newest = null;
            }
        }
    }

    public static class C3NationUnitCatalogBlobBuilder
    {
        public static BlobAssetReference<C3NationUnitCatalogBlob> Build(
            C3NationUnitCatalog catalog)
        {
            if (catalog == null)
            {
                throw new ArgumentNullException(nameof(catalog));
            }

            using BlobBuilder builder = new(Allocator.Temp);
            ref C3NationUnitCatalogBlob root =
                ref builder.ConstructRoot<C3NationUnitCatalogBlob>();
            root.Hits = catalog.Hits;
            root.Combat = catalog.Combat;
            root.Death = catalog.Death;
            Dictionary<string, int> projectileIndices =
                C3ProjectileGraphBlobBuilder.Write(builder, ref root.Projectiles, catalog);
            if (catalog.Explosions != null)
            {
                root.ExplosionParameters = catalog.Explosions.Parameters;
                var building = builder.Allocate(ref root.BuildingDeathNodes, catalog.Explosions.BuildingNodes.Count);
                for (int index = 0; index < building.Length; index++)
                    building[index] = projectileIndices[catalog.Explosions.Graph[catalog.Explosions.BuildingNodes[index]].Sid];
                var ship = builder.Allocate(ref root.ShipDeathNodes, catalog.Explosions.ShipNodes.Count);
                for (int index = 0; index < ship.Length; index++)
                    ship[index] = projectileIndices[catalog.Explosions.Graph[catalog.Explosions.ShipNodes[index]].Sid];
            }
            var shared = new List<C3GameplayDefinition>();
            var definitionIndices = new Dictionary<DefinitionKey, int>();
            var units = builder.Allocate(ref root.NationUnits, catalog.Count + 1);
            units[0] = 0;
            for (int offset = 0; offset < catalog.Count; offset++)
            {
                C3GameplayDefinition definition = catalog.DefinitionAt(offset).Definition;
                if (!definitionIndices.TryGetValue(definition.Key, out int index))
                {
                    index = shared.Count + 1;
                    definitionIndices.Add(definition.Key, index);
                    shared.Add(definition);
                }
                units[offset + 1] = index;
            }
            var weaponSources = shared.SelectMany(definition => definition.Combat.Weapons)
                .Select(mount => mount.Definition).GroupBy(weapon => weapon.Key).Select(group => group.First()).ToArray();
            var weaponIndices = weaponSources.Select((weapon, index) => (weapon.Key, Index: index + 1))
                .ToDictionary(pair => pair.Key, pair => pair.Index);
            var weaponDefinitions = builder.Allocate(ref root.Weapons, weaponSources.Length + 1);
            weaponDefinitions[0] = default;
            for (int index = 0; index < weaponSources.Length; index++)
            {
                C3Weapon source = weaponSources[index];
                weaponDefinitions[index + 1] = new C3WeaponDefinitionBlob
                {
                    Kind = source.Kind, Damage = source.Damage,
                    RecoveryTicks = source.RecoveryTicks, Volley = source.Volley,
                    MinimumRange = source.MinimumRange, MaximumRange = source.MaximumRange,
                    DetectMinimumRange = source.DetectMinimumRange, DetectMaximumRange = source.DetectMaximumRange,
                    AddedRange = source.AddedRange, Dispersion = source.Dispersion
                };
            }
            var definitions = builder.Allocate(ref root.GameplayDefinitions, shared.Count + 1);
            definitions[0] = default;
            for (int offset = 0; offset < shared.Count; offset++)
            {
                C3GameplayDefinition source = shared[offset];
                root.MaximumExplosionRadius = math.max(root.MaximumExplosionRadius, source.ExplosionRadius);
                C3ShotObstacleBounds obstacle = !source.Wall && (source.Building || source.Medium == C3ObjectMedium.Water)
                    ? source.ShotObstacleBounds : default;
                root.MaximumShotObstacleRadius = math.max(root.MaximumShotObstacleRadius,
                    math.length(math.max(math.abs(obstacle.Minimum.xz), math.abs(obstacle.Maximum.xz))));
                ref C3GameplayDefinitionBlob output = ref definitions[offset + 1];
                output = new C3GameplayDefinitionBlob
                {
                    ObjectSid = source.ObjectSid,
                    Capabilities = Capabilities(source),
                    MovementClassification = source.MovementClassification,
                    Capture = source.Capture ? (byte)1 : (byte)0,
                    CanCapture = source.CanCapture ? (byte)1 : (byte)0,
                    Protector = source.Protector ? (byte)1 : (byte)0,
                    SlowDeath = source.SlowDeath ? (byte)1 : (byte)0,
                    RequiresGoldToAttack = source.RequiresGoldToAttack ? (byte)1 : (byte)0,
                    CheckBuildingTargetLineOfFire = source.CheckBuildingTargetLineOfFire ? (byte)1 : (byte)0,
                    Usage = source.Usage,
                    MaxHitPoints = source.MaxHitPoints,
                    Score = source.Score,
                    Shield = source.Shield,
                    WalkAnimationRate =
                        source.WalkAnimationRate,
                    FormationRadiusTiles = source.FormationRadiusTiles,
                    Medium = source.Medium,
                    MaterialMask = source.MaterialMask,
                    KillMask = source.KillMask,
                    SearchRadius = source.Combat.SearchRadius,
                    VisionRadius = source.VisionRadius,
                    BoundingRadius = source.BoundingRadius,
                    ContactBounds = source.ContactBounds,
                    ExplosionRadius = source.ExplosionRadius,
                    ExplosionMedium = source.ExplosionMedium,
                    AimBoundsMinimum = source.CombatGeometry?.Minimum ?? default,
                    AimBoundsMaximum = source.CombatGeometry?.Maximum ?? default,
                    HitBoundsMinimum = source.CombatGeometry?.HitMinimum ?? default,
                    HitBoundsMaximum = source.CombatGeometry?.HitMaximum ?? default,
                    ShotObstacleBounds = obstacle,
                    DecisionIntervalMilliseconds =
                        source.Combat.DecisionIntervalMilliseconds,
                    CorpseProfile = source.Combat.CorpseProfile,
                    ShotSides = source.Combat.ShotSides,
                    AimTurnRadiansPerSecond = source.Combat.AimTurnRadiansPerSecond,
                    WeaponCount = checked((byte)source.Combat.Weapons.Count)
                };
                source.AnimationCycles?.Bake(builder, ref output.AnimationCycles);
                if (source.CombatGeometry != null)
                {
                    WriteMeshGrid(builder, ref output.HitTriangleGrid, source.CombatGeometry);
                    root.MaximumHitRadius = math.max(root.MaximumHitRadius,
                        math.length(math.max(math.abs(source.CombatGeometry.HitMinimum.xz),
                            math.abs(source.CombatGeometry.HitMaximum.xz))));
                    var triangles = builder.Allocate(ref output.HitTriangles, source.CombatGeometry.Triangles.Count);
                    for (int triangle = 0; triangle < triangles.Length; triangle++)
                    {
                        triangles[triangle] = source.CombatGeometry.Triangles[triangle];
                        root.MaximumHitRadius = math.max(root.MaximumHitRadius, math.length(triangles[triangle].xz));
                    }
                    var variants = builder.Allocate(ref output.WallGeometry, source.CombatGeometry.Variants.Count);
                    for (int sprite = 0; sprite < variants.Length; sprite++)
                    {
                        var geometry = source.CombatGeometry.Variants[sprite];
                        if (geometry == null) continue;
                        variants[sprite].Minimum = geometry.Minimum;
                        variants[sprite].Maximum = geometry.Maximum;
                        variants[sprite].HitMinimum = geometry.HitMinimum;
                        variants[sprite].HitMaximum = geometry.HitMaximum;
                        WriteMeshGrid(builder, ref variants[sprite].Grid, geometry);
                        root.MaximumHitRadius = math.max(root.MaximumHitRadius,
                            math.length(math.max(math.abs(geometry.HitMinimum.xz), math.abs(geometry.HitMaximum.xz))));
                        var mesh = builder.Allocate(ref variants[sprite].Triangles, geometry.Triangles.Count);
                        for (int triangle = 0; triangle < mesh.Length; triangle++)
                        {
                            mesh[triangle] = geometry.Triangles[triangle];
                            root.MaximumHitRadius = math.max(root.MaximumHitRadius, math.length(mesh[triangle].xz));
                        }
                    }
                }
                var builderPoints = builder.Allocate(ref output.AuthoredBuilderPoints, source.AuthoredBuilderPoints.Count);
                for (int point = 0; point < builderPoints.Length; point++)
                    builderPoints[point] = source.AuthoredBuilderPoints[point];
                var wallBuilderPoints = builder.Allocate(ref output.WallBuilderPoints, source.WallBuilderPoints.Count);
                for (int sprite = 0; sprite < wallBuilderPoints.Length; sprite++)
                {
                    IReadOnlyList<float2> piece = source.WallBuilderPoints[sprite];
                    var points = builder.Allocate(ref wallBuilderPoints[sprite].Points, piece.Count);
                    for (int point = 0; point < points.Length; point++) points[point] = piece[point];
                }
                foreach (int protection in source.Combat.Protection)
                {
                    output.Protection.Add(protection);
                }

                WriteWeapon(builder, ref output.Weapon0, source.Combat, projectileIndices, 0, weaponDefinitions, weaponIndices);
                WriteWeapon(builder, ref output.Weapon1, source.Combat, projectileIndices, 1, weaponDefinitions, weaponIndices);
                WriteWeapon(builder, ref output.Weapon2, source.Combat, projectileIndices, 2, weaponDefinitions, weaponIndices);
                WriteWeapon(builder, ref output.Weapon3, source.Combat, projectileIndices, 3, weaponDefinitions, weaponIndices);
                BlobBuilderArray<C3ShotPointBlob> shotPoints = builder.Allocate(
                    ref output.ShotPoints,
                    source.Combat.ShotPoints.Count);
                for (int pointIndex = 0; pointIndex < shotPoints.Length;
                    pointIndex++)
                {
                    C3ShotPointDefinition point = source.Combat.ShotPoints[
                        pointIndex];
                    shotPoints[pointIndex] = new C3ShotPointBlob
                    {
                        LocalPosition = new Unity.Mathematics.float3(
                            point.X,
                            point.Y,
                            point.Z),
                        MinimumAngle = point.MinimumAngle,
                        MaximumAngle = point.MaximumAngle,
                        WeaponSlot = point.WeaponSlot,
                        UsesCustomDirection = point.UsesCustomDirection
                            ? (byte)1
                            : (byte)0
                    };
                }
            }

            return builder.CreateBlobAssetReference<
                C3NationUnitCatalogBlob>(Allocator.Persistent);
        }

        private static void WriteMeshGrid(BlobBuilder builder, ref C3CombatMeshGridBlob output,
            C3CombatGeometry geometry)
        {
            output.Dimensions = geometry.GridDimensions;
            var cells = builder.Allocate(ref output.Cells, geometry.TriangleCells.Count);
            for (int index = 0; index < cells.Length; index++) cells[index] = geometry.TriangleCells[index];
            var triangles = builder.Allocate(ref output.Triangles, geometry.CellTriangles.Count);
            for (int index = 0; index < triangles.Length; index++) triangles[index] = geometry.CellTriangles[index];
        }

        private static C3GameplayCapabilityFlags Capabilities(
            C3GameplayDefinition definition)
        {
            C3GameplayCapabilityFlags flags =
                C3GameplayCapabilityFlags.None;
            if (definition.MovementEnabled)
            {
                flags |= C3GameplayCapabilityFlags.Movement;
            }

            if (definition.FastUnit)
            {
                flags |= C3GameplayCapabilityFlags.FastUnit;
            }

            if (definition.Building)
            {
                flags |= C3GameplayCapabilityFlags.Building;
            }

            if (definition.Market)
            {
                flags |= C3GameplayCapabilityFlags.Market;
            }

            if (definition.Wall)
            {
                flags |= C3GameplayCapabilityFlags.Wall;
            }

            if (definition.Gate)
            {
                flags |= C3GameplayCapabilityFlags.Gate;
            }

            if (definition.Artillery)
            {
                flags |= C3GameplayCapabilityFlags.Artillery;
            }

            if (definition.ArtPrepare)
            {
                flags |= C3GameplayCapabilityFlags.GroundFire;
            }

            return flags;
        }

        private static void WriteWeapon(
            BlobBuilder builder,
            ref C3WeaponMountBlob output,
            C3GameplayCombatDefinition combat,
            Dictionary<string, int> projectileIndices,
            int index,
            BlobBuilderArray<C3WeaponDefinitionBlob> definitions,
            IReadOnlyDictionary<DefinitionKey, int> weaponIndices)
        {
            if (index >= combat.Weapons.Count)
            {
                output = default;
                return;
            }

            C3WeaponMountDefinition source = combat.Weapons[index];
            output = new C3WeaponMountBlob
            {
                Propagation = source.Propagation,
                ProjectileDamage = source.ProjectileDamage,
                ProjectileUsesOwnerDamage = source.ProjectileUsesOwnerDamage ? (byte)1 : (byte)0,
                ProjectileLifetimeSeconds = source.ProjectileLifetimeSeconds,
                ProjectileRootIndex = source.ProjectileGraph.Count == 0
                    ? -1
                    : projectileIndices[source.ProjectileGraph[0].Sid],
                ReleaseKind = source.ReleaseKind,
                AnimationIntervalMilliseconds =
                    source.AnimationIntervalMilliseconds,
                ProjectileSpeed = source.ProjectileSpeed,
                Gravity = source.Gravity,
                ProjectileLaunchAngle = source.ProjectileLaunchAngle,
                ProjectileLaunchHeight = source.ProjectileLaunchHeight,
                ProjectileCollisionRadius = source.ProjectileCollisionRadius,
                ProjectileCollisionPolicy = source.ProjectileCollisionPolicy,
                CheckFriendlyBuildings = source.CheckFriendlyBuildings ? (byte)1 : (byte)0,
                AttackMask = source.AttackMask,
                UsesCustomShotPoints = source.UsesCustomShotPoints
                    ? (byte)1
                    : (byte)0,
                SourceSlot = checked((byte)source.SourceSlot),
                ChargeIntervalMilliseconds = source.ChargeIntervalMilliseconds,
                KeepsReadyStance = source.KeepsReadyStance ? (byte)1 : (byte)0
            };
            builder.SetPointer(ref output.Definition, ref definitions[weaponIndices[source.Definition.Key]]);
        }
    }
}
