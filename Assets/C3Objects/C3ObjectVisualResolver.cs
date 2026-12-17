// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Gameplay;
using C3Assets;
using C3Runtime;
using Unity.Mathematics;
using UnityEngine;

namespace C3Objects
{
    internal enum C3ObjectSeason
    {
        Summer,
        Winter,
        Autumn,
        Spring
    }

    internal static class C3ObjectSeasons
    {
        // A cell's season as its objects show it: desert's are summer's.
        public static C3ObjectSeason Of(C3World.C3CellSeason season) => season switch
        {
            C3World.C3CellSeason.Winter => C3ObjectSeason.Winter,
            C3World.C3CellSeason.Autumn => C3ObjectSeason.Autumn,
            C3World.C3CellSeason.Spring => C3ObjectSeason.Spring,
            _ => C3ObjectSeason.Summer
        };

        // A map's season in the original's numbering: 0 summer, 1 autumn,
        // 2 winter, 3 spring, 4 desert.
        public static C3ObjectSeason OfMap(int season) => Of((C3World.C3CellSeason)(season + 1));

        // The decal season (C3DecalCatalog.Resolve) objects of a season stand on.
        public static int Decal(C3ObjectSeason season) => season switch
        {
            C3ObjectSeason.Winter => 0,
            C3ObjectSeason.Spring => 1,
            C3ObjectSeason.Autumn => 3,
            _ => 2
        };
    }

    // Which of a peasant's tools a part is: its tool child's actor index
    // plus one (C3GatheringTools.Variant), or None for any other part.
    internal enum C3GatheringToolVariant : byte
    {
        None
    }

    internal static class C3GatheringTools
    {
        public static C3GatheringToolVariant Variant(int actor) => (C3GatheringToolVariant)checked((byte)(actor + 1));
        public static int Actor(C3GatheringToolVariant variant) => (int)variant - 1;
    }

    // A flying scenery object's loop, as C3ObjectSkinning.hlsl flies it
    // (C3Fly): Loop is its spread, height, height range (world units) and
    // speed (units a second), Track its point count and extra points,
    // Forward its model's front; Reach how far, in its model's units, it
    // strays from where it stands.
    internal readonly struct C3ObjectFlight
    {
        public C3ObjectFlight(Vector4 loop, Vector2 track, Vector3 forward, float reach)
        {
            Loop = loop;
            Track = track;
            Forward = forward;
            Reach = reach;
        }

        public Vector4 Loop { get; }
        public Vector2 Track { get; }
        public Vector3 Forward { get; }
        public float Reach { get; }
        public bool Flies => Loop.w > 0f;
        public string Key => Flies ? $"|flight {Loop} {Track} {Forward}" : "";

        // A row's flight for an object of this scale: its move step each
        // move step interval.
        public static C3ObjectFlight Of(C3FlightRow row, C3MovePropertyRow move, C3ScalePropertyRow scale)
        {
            if (!row.Flies || move.MoveStepInterval <= 0 || row.MoveStep <= 0f) return default;
            float smallest = Mathf.Max(scale.X * (scale.RandomScale ? Mathf.Min(scale.MinimumScaleFactor, 1f) : 1f), 0.001f);
            // A loop through random points overshoots them a little.
            float reach = 2f * (row.Spread * 1.5f + row.Height + row.HeightRange) / smallest;
            return new C3ObjectFlight(
                new Vector4(row.Spread, row.Height, row.HeightRange, row.MoveStep * 1000f / move.MoveStepInterval),
                new Vector2(row.Points, row.ExtraPoints),
                new Vector3(row.ForwardX, row.ForwardY, row.ForwardZ),
                reach);
        }
    }

    internal readonly struct C3ResolvedObjectPart
    {
        public C3ResolvedObjectPart(
            C3AssetRef<C3ObjectModelAsset> model,
            C3ObjectAnimationLibrary animations,
            string movementAnimationName,
            int animationIntervalMilliseconds,
            C3ObjectMaterialDefinition material,
            C3ObjectShaderDefinition shader,
            C3MapObjectKind kind,
            bool isMain,
            C3GatheringToolVariant gatheringToolVariant =
                C3GatheringToolVariant.None,
            string childName = "",
            IReadOnlyList<C3AssetRef<C3ObjectModelAsset>>? lods = null,
            C3ObjectFlight flight = default,
            IReadOnlyList<Vector3Int>? idleSteps = null,
            bool idleShuffled = false,
            C3Vegetation vegetation = C3Vegetation.None)
        {
            Vegetation = vegetation;
            Flight = flight;
            IdleSteps = idleSteps;
            IdleShuffled = idleShuffled;
            Model = model;
            Animations = animations;
            MovementAnimationName = movementAnimationName;
            AnimationIntervalMilliseconds = animationIntervalMilliseconds;
            Material = material;
            Shader = shader;
            Kind = kind;
            IsMain = isMain;
            GatheringToolVariant = gatheringToolVariant;
            ChildName = childName;
            Lods = lods ?? Array.Empty<C3AssetRef<C3ObjectModelAsset>>();
        }

        public C3AssetRef<C3ObjectModelAsset> Model { get; }
        public IReadOnlyList<C3AssetRef<C3ObjectModelAsset>> Lods { get; }
        public C3ObjectAnimationLibrary Animations { get; }
        public string MovementAnimationName { get; }
        public int AnimationIntervalMilliseconds { get; }
        public C3ObjectMaterialDefinition Material { get; }
        public C3ObjectShaderDefinition Shader { get; }
        public C3MapObjectKind Kind { get; }
        public bool IsMain { get; }
        public C3GatheringToolVariant GatheringToolVariant { get; }
        // The original's child object this part came from; empty for the root.
        public string ChildName { get; }
        public C3ObjectFlight Flight { get; }
        // What of the scenery's plants it is, which decides how it sways
        // (C3TreeSwayModes).
        public C3Vegetation Vegetation { get; }
        // Scenery's idle as its cycle plays it: each step's first frame,
        // frame count and repeats, in order; null for a plain loop.
        public IReadOnlyList<Vector3Int>? IdleSteps { get; }
        // Whether its cycle plays the steps in a random order (the ACL's
        // acoRandomCycle), each loop of each copy its own.
        public bool IdleShuffled { get; }
    }

    internal sealed class C3ResolvedObject
    {
        public C3ResolvedObject(
            C3ObjectBasis basis,
            C3ObjectCollisionDefinition collision,
            IReadOnlyList<C3ResolvedObjectPart> parts,
            IReadOnlyList<string> childWarnings)
        {
            Basis = basis;
            Collision = collision;
            Parts = parts;
            ChildWarnings = childWarnings;
        }

        // Children draw at their root's basis: their own props' scale is
        // not applied.
        public C3ObjectBasis Basis { get; }
        public C3ObjectCollisionDefinition Collision { get; }
        public IReadOnlyList<C3ResolvedObjectPart> Parts { get; }
        // Children skipped because they failed to resolve; the rest of the object stays.
        public IReadOnlyList<string> ChildWarnings { get; }
    }

    internal sealed class C3ObjectVisualResolver
    {
        private const int MaximumChildDepth = 4;
        private readonly C3ObjectCatalog catalog;
        internal C3ShipCatalog Ships => catalog.Ships;
        internal C3Scenery Scenery => catalog.Scenery;
        private readonly Dictionary<string, C3ResolvedObject> cache = new(StringComparer.OrdinalIgnoreCase);
        private readonly object sync = new();

        public C3ObjectVisualResolver(C3ObjectCatalog catalog)
        {
            this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        }

        // The actor's transformation frame list and its frame interval, or
        // null when the actor has none.
        public (string Path, int IntervalMilliseconds)? TransformFrames(C3MapObjectKind kind, string objectName)
        {
            lock (sync)
            {
                string? propertyPath = catalog.PropertyPath(C3ObjectCatalog.KindName(kind), objectName);
                if (propertyPath == null) return null;
                C3ActorPropertyRow actorProperty = catalog.Assets.Object(propertyPath).ActorProperty;
                if (!catalog.Actors.TryGetValue(NonEmpty(actorProperty.LODActorName, objectName),
                        out C3ActorRow actorEntry))
                    return null;
                C3ActorRow actor = actorEntry.Checked();
                return actor.TransformFrames.Path.Value is string path
                    ? (path, actor.Interval)
                    : null;
            }
        }

        // The models the original's scripts switch an object to; none for an
        // object without a prop.
        public C3ObjectModelsRow Models(C3MapObjectKind kind, string objectName)
        {
            lock (sync)
            {
                string objectKind = C3ObjectCatalog.KindName(kind);
                string? propertyPath = catalog.PropertyPath(objectKind, objectName) ??
                    catalog.PropertyPath(objectKind, ObjectLookupName(objectName));
                return propertyPath == null ? default : catalog.Assets.Object(propertyPath).Models;
            }
        }

        // The meshes an object takes one of at random: its actor's meshes its
        // prop marks useable, in the actor's order, else its default mesh.
        public IReadOnlyList<string> UseableMeshes(C3MapObjectKind kind, string objectName)
        {
            lock (sync)
            {
                string propertyPath = catalog.PropertyPath(C3ObjectCatalog.KindName(kind), objectName) ??
                    throw new InvalidDataException($"The original has no {C3ObjectCatalog.KindName(kind)} object {objectName}.");
                C3ActorPropertyRow property = catalog.Assets.Object(propertyPath).ActorProperty;
                var meshes = new List<string>();
                if (property.UseableMeshes is { Count: > 0 } useable &&
                    catalog.Actors.TryGetValue(NonEmpty(property.LODActorName, objectName), out C3ActorRow actor))
                {
                    IReadOnlyList<C3ActorItemRow> items = actor.Checked().Items;
                    for (int index = 0; index < useable.Count && index < items.Count; index++)
                        if (useable[index]) meshes.Add(items[index].Name);
                }
                if (meshes.Count == 0) meshes.Add(property.DefaultMeshName);
                return meshes;
            }
        }

        public C3ResolvedObject Resolve(C3MapObjectKind kind, string objectName, C3ObjectSeason season = C3ObjectSeason.Summer, string? meshNameOverride = null, string? materialNameOverride = null,
            C3Runtime.C3LoadProgress? progress = null)
        {
            using var timing = C3Runtime.C3LoadProfiler.Measure(progress, "preload/worker actor parse");
            lock (sync)
            {
                return Resolve(C3ObjectCatalog.KindName(kind), objectName, season,
                    meshNameOverride, materialNameOverride, 0,
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            }
        }

        public ValueTask<C3ResolvedObject> ResolveAsync(
            C3MapObjectKind kind,
            string objectName,
            C3ObjectSeason season,
            string? meshNameOverride,
            string? materialNameOverride,
            CancellationToken cancellationToken,
            C3Runtime.C3LoadProgress? progress = null)
        {
            return new ValueTask<C3ResolvedObject>(Task.Run(
                () => Resolve(
                    kind,
                    objectName,
                    season,
                    meshNameOverride,
                    materialNameOverride,
                    progress),
                cancellationToken));
        }

        private C3ResolvedObject Resolve(string objectKind, string objectName, C3ObjectSeason season, string? meshNameOverride, string? materialNameOverride, int depth, ISet<string> stack)
        {
            string cacheKey = string.Join("|", objectKind, objectName, season, meshNameOverride ?? string.Empty, materialNameOverride ?? string.Empty);
            if (cache.TryGetValue(cacheKey, out C3ResolvedObject cached)) return cached;
            C3ResolvedObject result = ResolveUncached(objectKind, objectName, season, meshNameOverride, materialNameOverride, depth, stack);
            cache.Add(cacheKey, result);
            return result;
        }

        public string ResolveBuildingConstructionMeshName(
            string objectName,
            int visualStage)
        {
            lock (sync)
            {
                return ResolveBuildingConstructionMeshNameCore(
                    objectName,
                    visualStage);
            }
        }
        private string ResolveBuildingConstructionMeshNameCore(
            string objectName,
            int visualStage)
        {
            if (visualStage is < 0 or > 3)
            {
                throw new ArgumentOutOfRangeException(nameof(visualStage));
            }

            string lookupName = ObjectLookupName(objectName);
            string propertyPath = catalog.PropertyPath("buildings", objectName) ??
                catalog.PropertyPath("buildings", lookupName) ??
                throw new InvalidDataException(
                    $"Unknown Cossacks building {objectName}");
            C3ActorPropertyRow actorProperty = catalog.Assets.Object(propertyPath).ActorProperty;
            string actorName = NonEmpty(actorProperty.LODActorName, objectName);
            if (!catalog.Actors.TryGetValue(
                    actorName,
                    out C3ActorRow actorEntry))
            {
                throw new InvalidDataException(
                    $"Unknown Cossacks actor {actorName}");
            }

            C3ActorRow actor = actorEntry.Checked();
            List<string> constructionMeshes = new(4);
            foreach (C3StageModelRow stage in catalog.Assets.Object(propertyPath).Models.Stages ?? Array.Empty<C3StageModelRow>())
            {
                if (FindActorItem(actor.Items, stage.Model) >= 0)
                {
                    constructionMeshes.Add(stage.Model);
                }
            }

            if (constructionMeshes.Count == 0)
            {
                throw new InvalidDataException(
                    $"Cossacks building {objectName} has no construction meshes.");
            }

            int meshIndex = visualStage * constructionMeshes.Count / 4;
            return constructionMeshes[meshIndex];
        }

        // A destroyed building or a sunk ship: <actor>_death1/2.mesh.
        public bool TryResolveDeathMeshName(
            string objectKind,
            string objectName,
            int deathStage,
            out string meshName)
        {
            lock (sync)
            {
                return TryResolveDeathMeshNameCore(objectKind, objectName, deathStage, out meshName);
            }
        }

        public ValueTask<string?> ResolveDeathMeshNameAsync(
            string objectKind, string objectName, int deathStage, CancellationToken cancellationToken)
        {
            return new ValueTask<string?>(Task.Run(() =>
                TryResolveDeathMeshName(objectKind, objectName, deathStage, out string meshName)
                    ? meshName : null, cancellationToken));
        }

        private bool TryResolveDeathMeshNameCore(
            string objectKind, string objectName, int deathStage, out string meshName)
        {
            if (deathStage is < 1 or > 2)
            {
                throw new ArgumentOutOfRangeException(nameof(deathStage));
            }

            string lookupName = ObjectLookupName(objectName);
            string propertyPath = catalog.PropertyPath(objectKind, objectName) ??
                catalog.PropertyPath(objectKind, lookupName) ??
                throw new InvalidDataException(
                    $"Unknown Cossacks object {objectKind}/{objectName}");
            C3ActorPropertyRow actorProperty = catalog.Assets.Object(propertyPath).ActorProperty;
            string actorName = NonEmpty(actorProperty.LODActorName, objectName);
            if (!catalog.Actors.TryGetValue(
                    actorName,
                    out C3ActorRow actorEntry))
            {
                throw new InvalidDataException(
                    $"Unknown Cossacks actor {actorName}");
            }

            C3ActorRow actor = actorEntry.Checked();
            C3StageModelRow[] deaths = catalog.Assets.Object(propertyPath).Models.Deaths ?? Array.Empty<C3StageModelRow>();
            meshName = deathStage <= deaths.Length ? deaths[deathStage - 1].Model : string.Empty;
            return meshName.Length > 0 && FindActorItem(actor.Items, meshName) >= 0;
        }

        private C3ResolvedObject ResolveUncached(
            string objectKind,
            string objectName,
            C3ObjectSeason season,
            string? meshOverride,
            string? materialOverride,
            int depth,
            ISet<string> stack)
        {
            if (depth > MaximumChildDepth)
            {
                throw new InvalidDataException(
                    $"Cossacks object child nesting exceeds {MaximumChildDepth}: " +
                    $"{objectKind}/{objectName}");
            }

            string cacheKey = string.Join(
                "|",
                objectKind,
                objectName,
                season,
                meshOverride ?? string.Empty,
                materialOverride ?? string.Empty);
            if (!stack.Add(cacheKey))
            {
                throw new InvalidDataException(
                    $"Recursive Cossacks object child: {objectKind}/{objectName}");
            }

            try
            {
                string lookupName = ObjectLookupName(objectName);
                string? exactPropertyPath = catalog.PropertyPath(objectKind, objectName);
                string propertyPath = exactPropertyPath ??
                    catalog.PropertyPath(objectKind, lookupName) ??
                    throw new InvalidDataException(
                        $"Unknown Cossacks object {objectKind}/{objectName}");
                C3ObjectCollisionDefinition collision = catalog.ResolveCollision(
                    propertyPath);

                C3ActorPropertyRow actorProperty = catalog.Assets.Object(propertyPath).ActorProperty;
                if (!actorProperty.Enabled)
                {
                    C3ResolvedObject nonVisual = new(
                        catalog.BasisAt(propertyPath),
                        collision,
                        Array.Empty<C3ResolvedObjectPart>(),
                        Array.Empty<string>());
                    return nonVisual;
                }

                string actorName = NonEmpty(
                    actorProperty.LODActorName,
                    objectName);
                if (!catalog.Actors.TryGetValue(
                        actorName,
                        out C3ActorRow actorEntry))
                {
                    throw new InvalidDataException($"Unknown Cossacks actor {actorName}");
                }

                C3ActorRow actor = actorEntry.Checked();
                string meshName = meshOverride ??
                    (exactPropertyPath == null
                        ? VariantMeshName(actorName, objectName)
                        : null) ??
                    NonEmpty(
                        actorProperty.DefaultMeshName,
                        actorName + ".mesh");
                int meshIndex = FindActorItem(actor.Items, meshName);
                if (meshIndex < 0)
                {
                    string? undotted = UndottedMeshName(meshName);
                    meshIndex = undotted == null
                        ? -1
                        : FindActorItem(actor.Items, undotted);
                }

                if (meshIndex < 0 && meshOverride == null)
                {
                    meshIndex = FirstUseableMesh(
                        actorProperty.UseableMeshes,
                        actor.Items.Count);
                }

                if (meshIndex < 0 && depth > 0)
                {
                    meshIndex = FindActorItemBySuffix(actor.Items, meshName);
                    if (meshIndex >= 0)
                    {
                        Debug.Log(
                            $"Cossacks child {objectKind}/{objectName} mesh {meshName} " +
                            $"resolves to {actor.Items[meshIndex].Name} in actor " +
                            $"{actorEntry.Actor} by name suffix");
                    }
                }

                if (meshIndex < 0)
                {
                    throw new InvalidDataException(
                        $"Mesh {meshName} was not found in actor {actorEntry.Actor}");
                }

                C3AssetRef<C3ObjectModelAsset> model = FindModel(actor.Items[meshIndex], out bool skinned);
                string modelPath = model.Path.Value ??
                    throw new InvalidDataException("Cossacks model asset path is missing");
                C3ResolvedUnitMotion unitMotion = objectKind.Equals(
                    "units",
                    StringComparison.OrdinalIgnoreCase)
                    ? catalog.Animations.ResolveUnitMotion(propertyPath)
                    : C3ResolvedUnitMotion.None;
                C3MapObjectKind partKind = ParseKind(objectKind);
                // Scenery's morph models (a mod's animals) loop their idle.
                // Other morph models keep their first frame: ship sails and
                // building attachments play by state the engine does not
                // model, and the balloon animates its own.
                bool animated = skinned || partKind == C3MapObjectKind.Environment && actor.HasAnimations;
                C3ObjectAnimationLibrary animationLibrary =
                    animated
                    ? this.catalog.Animations.ResolveAnimations(actor)
                    : C3ObjectAnimationLibrary.None;
                // A flying scenery object loops its flight, playing the
                // clip its script flies with.
                C3ObjectFlight flight = default;
                IReadOnlyList<Vector3Int>? idleSteps = null;
                bool idleShuffled = false;
                if (animated && partKind == C3MapObjectKind.Environment)
                {
                    C3ObjectRow row = catalog.Assets.Object(propertyPath);
                    flight = C3ObjectFlight.Of(row.StateMachine.Flight, row.Move, row.Scale);
                    if (flight.Flies) animationLibrary = animationLibrary.WithDefault(row.StateMachine.Flight.Animation);
                    else idleSteps = IdleSteps(this.catalog.Animations.ResolveAnimationCycles(propertyPath, actor), out idleShuffled);
                }
                int animationIntervalMilliseconds =
                    animated
                    ? actor.Interval
                    : 0;
                C3ObjectShaderDefinition objectShader = catalog.Shaders.Resolve(
                    actor,
                    skinned);

                C3MaterialPropertyRow materialProperty = catalog.Assets.Object(propertyPath).MaterialProperty;
                string materialName = materialOverride != null
                    ? SeasonMaterial(materialProperty, meshIndex, season, materialOverride)
                    : SelectMaterial(materialProperty, meshIndex, season);
                C3ObjectMaterialDefinition material = catalog.Materials.Resolve(
                    actorEntry.MaterialLibraryInterfaceName,
                    materialName);
                // Some winter materials a prop lists are missing from the
                // original's library (the decorative trees'): such a prop
                // keeps its summer look in winter rather than none, as in
                // autumn and spring.
                if (ReferenceEquals(material, C3ObjectMaterialDefinition.Default) && season != C3ObjectSeason.Summer)
                {
                    string summer = materialOverride != null
                        ? SeasonMaterial(materialProperty, meshIndex, C3ObjectSeason.Summer, materialOverride)
                        : SelectMaterial(materialProperty, meshIndex, C3ObjectSeason.Summer);
                    if (!summer.Equals(materialName, StringComparison.OrdinalIgnoreCase))
                        material = catalog.Materials.Resolve(actorEntry.MaterialLibraryInterfaceName, summer);
                }

                List<C3ResolvedObjectPart> parts = new()
                {
                    new C3ResolvedObjectPart(
                        model,
                        animationLibrary,
                        unitMotion.AnimationName,
                        animationIntervalMilliseconds,
                        material,
                        objectShader,
                        partKind,
                        isMain: true,
                        lods: actor.Items[meshIndex].Lods.Select(lod => lod.Model).Where(lod => lod.IsValid).ToArray(),
                        flight: flight,
                        idleSteps: idleSteps,
                        idleShuffled: idleShuffled,
                        vegetation: objectShader.Profile == C3ObjectShaderProfile.Tree &&
                            objectKind.Equals("env", StringComparison.OrdinalIgnoreCase)
                            ? catalog.Vegetation(objectName)
                            : C3Vegetation.None)
                };
                List<string> childWarnings = new();
                string owner = $"{objectKind}/{objectName}";

                bool completedBuilding = meshOverride == null &&
                    objectKind.Equals("buildings", StringComparison.OrdinalIgnoreCase) &&
                    objectName.Equals(lookupName, StringComparison.OrdinalIgnoreCase);
                C3CompletedBuildingRow completed = catalog.Assets.Object(propertyPath).Models.Completed;
                AddAutoChildren(
                    parts,
                    childWarnings,
                    owner,
                    propertyPath,
                    meshIndex,
                    season,
                    completedBuilding ? completed : null,
                    objectKind.Equals("units", StringComparison.OrdinalIgnoreCase) &&
                        (catalog.IsPeasant(objectName) || catalog.IsPeasant(lookupName)),
                    depth,
                    stack);
                if (completedBuilding)
                {
                    foreach (string child in completed.Children ?? Array.Empty<string>())
                    {
                        AddCompletedBuildingChild(
                            parts,
                            childWarnings,
                            owner,
                            child,
                            season,
                            depth,
                            stack);
                    }
                }

                if (objectKind.Equals("buildings", StringComparison.OrdinalIgnoreCase) &&
                    catalog.TryGetGateDoor(objectName, out string door, out _))
                {
                    AddChild(parts, childWarnings, owner, "buildings", door, season, null, null, depth, stack);
                }

                // A dead ship's death mesh shows no children.
                if (meshOverride == null && objectKind.Equals("units", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (C3World.C3ShipChild child in Ships.Children(objectName))
                        AddChild(parts, childWarnings, owner, "units", child.Name, season, null, null, depth, stack);
                }

                C3ResolvedObject resolved = new(
                    catalog.BasisAt(propertyPath),
                    collision,
                    parts,
                    childWarnings);
                return resolved;
            }
            finally
            {
                stack.Remove(cacheKey);
            }
        }

        private void AddAutoChildren(
            ICollection<C3ResolvedObjectPart> destination,
            List<string> warnings,
            string owner,
            string propertyPath,
            int meshIndex,
            C3ObjectSeason season,
            C3CompletedBuildingRow? completedBuilding,
            bool peasant,
            int depth,
            ISet<string> stack)
        {
            C3AutoChildrenPropertyRow autoChildren;
            try
            {
                autoChildren = catalog.Assets.Object(propertyPath).AutoChildrenProperty;
            }
            catch (InvalidDataException)
            {
                return;
            }

            if (!autoChildren.Enabled)
            {
                return;
            }

            if (autoChildren.Mesh == null || meshIndex < 0)
            {
                return;
            }

            // Each group contains child mesh tables indexed by the parent's actor mesh.
            foreach (C3MeshChildrenRow mesh in autoChildren.Mesh)
            {
                if (!mesh.Enabled || mesh.Children == null)
                {
                    continue;
                }

                foreach (C3ChildPropertyRow child in mesh.Children)
                {
                    if (!child.Enabled || !child.Useable)
                    {
                        continue;
                    }

                    string childName = child.BaseName;
                    if (string.IsNullOrEmpty(childName))
                    {
                        continue;
                    }

                    // A peasant's first child is its tool, which the
                    // original switches to the actor of what it does.
                    if (peasant)
                    {
                        peasant = false;
                        AddGatheringTools(
                            destination,
                            warnings,
                            owner,
                            child,
                            childName,
                            season,
                            depth,
                            stack);
                        continue;
                    }

                    string childKind = NonEmpty(
                        child.RaceName,
                        "buildings");
                    string childMesh = ListString(child.Mesh, meshIndex) ??
                        NonEmpty(child.DefaultMeshName, childName);
                    if (!childMesh.EndsWith(".mesh", StringComparison.OrdinalIgnoreCase))
                    {
                        childMesh += ".mesh";
                    }

                    string childMaterial = ListString(child.Materials, meshIndex) ??
                        NonEmpty(child.DefaultMaterialName, childName);
                    // The original's essential_none finishes the first scaffold attachment.
                    // Gate attachments have no scaffold and keep their authored visuals.
                    if (completedBuilding is { } completed &&
                        childMaterial.Equals(completed.Replaces, StringComparison.OrdinalIgnoreCase))
                    {
                        childMesh = completed.Attachment;
                        // Match miscext's seasonal refresh, including markets: the
                        // completion script's Easter-only eurmara material is not shipped.
                        childMaterial = season == C3ObjectSeason.Winter ? completed.WinterMaterial : completed.Material;
                    }

                    completedBuilding = null;
                    AddChild(
                        destination,
                        warnings,
                        owner,
                        childKind,
                        childName,
                        season,
                        childMesh,
                        childMaterial,
                        depth,
                        stack);
                }
            }
        }

        private void AddGatheringTools(
            ICollection<C3ResolvedObjectPart> destination,
            List<string> warnings,
            string owner,
            C3ChildPropertyRow child,
            string childName,
            C3ObjectSeason season,
            int depth,
            ISet<string> stack)
        {
            SortedSet<int> actors = new();
            foreach (C3World.C3PeasantTool tool in catalog.AnimationNames.PeasantTools ?? Array.Empty<C3World.C3PeasantTool>())
                actors.Add(tool.Actor);
            foreach (int actorIndex in actors)
            {
                C3GatheringToolVariant variant = C3GatheringTools.Variant(actorIndex);
                string? childMesh = ListString(child.Mesh, actorIndex);
                if (childMesh == null)
                {
                    string warning =
                        $"Cossacks object {owner} skips gathering attachment " +
                        $"{childName}: no mesh at native actor index {actorIndex}";
                    warnings.Add(warning);
                    Debug.LogWarning(warning);
                    continue;
                }

                string childMaterial = ListString(child.Materials, actorIndex) ??
                    NonEmpty(child.DefaultMaterialName, childName);
                AddChild(
                    destination,
                    warnings,
                    owner,
                    "units",
                    childName,
                    season,
                    childMesh,
                    childMaterial,
                    depth,
                    stack,
                    variant);
            }
        }

        private void AddCompletedBuildingChild(
            ICollection<C3ResolvedObjectPart> destination,
            List<string> warnings,
            string owner,
            string childName,
            C3ObjectSeason season,
            int depth,
            ISet<string> stack)
        {
            if (catalog.PropertyPath("buildings", childName) == null)
            {
                return;
            }

            AddChild(
                destination,
                warnings,
                owner,
                "buildings",
                childName,
                season,
                null,
                null,
                depth,
                stack);
        }

        private void AddChild(
            ICollection<C3ResolvedObjectPart> destination,
            List<string> warnings,
            string owner,
            string childKind,
            string childName,
            C3ObjectSeason season,
            string? childMesh,
            string? childMaterial,
            int depth,
            ISet<string> stack,
            C3GatheringToolVariant gatheringToolVariant =
                C3GatheringToolVariant.None)
        {
            C3ResolvedObject child;
            try
            {
                child = Resolve(
                    childKind,
                    childName,
                    season,
                    childMesh,
                    childMaterial,
                    depth + 1,
                    stack);
            }
            catch (Exception exception) when (
                exception is IOException ||
                exception is InvalidDataException ||
                exception is NotSupportedException ||
                exception is OverflowException)
            {
                // The original attaches children as separate game objects, so a broken
                // child never hides its parent: the parent draws without it.
                string warning =
                    $"Cossacks object {owner} skips child {childKind}/{childName} " +
                    $"mesh {childMesh ?? "(default)"}: {exception.Message}";
                warnings.Add(warning);
                Debug.LogWarning(warning);
                return;
            }

            warnings.AddRange(child.ChildWarnings);
            // The original's nested objects skip their standalone scale/orientation
            // properties and reset their local matrix to identity on attachment.
            foreach (C3ResolvedObjectPart childPart in child.Parts)
            {
                destination.Add(new C3ResolvedObjectPart(
                    childPart.Model,
                    childPart.Animations,
                    childPart.MovementAnimationName,
                    childPart.AnimationIntervalMilliseconds,
                    childPart.Material,
                    childPart.Shader,
                    childPart.Kind,
                    isMain: false,
                    gatheringToolVariant,
                    childName,
                    childPart.Lods,
                    vegetation: childPart.Vegetation));
            }
        }

        // The idle cycle's clips, in the order the unit path plays a cycle
        // (C3AnimationCycles): each clip its number of times, then the next;
        // null where it has fewer than two. The shader shuffles at most
        // C3_IDLE_STEPS of them (C3ObjectSkinning.hlsl).
        private const int MaximumIdleSteps = 8;
        private static IReadOnlyList<Vector3Int>? IdleSteps(C3Gameplay.C3AnimationCyclesDefinition? cycles, out bool shuffled)
        {
            shuffled = false;
            if (cycles == null) return null;
            C3Gameplay.C3AnimationCycleDefinition? idle = null;
            foreach (C3Gameplay.C3AnimationCycleDefinition cycle in cycles.Cycles)
                if (cycle.Name == C3Gameplay.C3AnimationCycleState.Idle &&
                    (idle == null || cycle.From == C3Gameplay.C3AnimationCycleState.Idle))
                    idle = cycle;
            if (idle is not { } found) return null;
            var steps = new List<Vector3Int>();
            for (int index = found.FirstStep; index < found.FirstStep + found.StepCount; index++)
            {
                C3Gameplay.C3AnimationStepDefinition step = cycles.Steps[index];
                if (step.Kind == C3Gameplay.C3AnimationStepKind.Clip && step.Clip.y > 0 && step.Repeat > 0 &&
                    steps.Count < MaximumIdleSteps)
                    steps.Add(new Vector3Int(step.Clip.x, step.Clip.y, step.Repeat));
            }

            shuffled = (found.Flags & C3Gameplay.C3AnimationCycleFlags.RandomCycle) != 0;
            return steps.Count > 1 ? steps : null;
        }

        private static C3AssetRef<C3ObjectModelAsset> FindModel(
            C3ActorItemRow actorItem, out bool skinned)
        {
            skinned = false;
            if (actorItem.Lods == null)
            {
                throw new InvalidDataException(
                    $"Cossacks actor item {actorItem.Name} has no LODs");
            }

            for (int index = actorItem.Lods.Count - 1; index >= 0; index--)
            {
                C3ActorLodRow lod = actorItem.Lods[index];
                if (lod.Format != C3ObjectModelFormat.None)
                {
                    skinned = lod.Format == C3ObjectModelFormat.Skinned;
                    return lod.Model;
                }
            }

            throw new InvalidDataException("Cossacks actor item has no OSM or OSS model");
        }

        private static int FindActorItem(
            IReadOnlyList<C3ActorItemRow> actorItems,
            string meshName)
        {
            for (int index = 0; index < actorItems.Count; index++)
            {
                if (actorItems[index].Name.Equals(
                        meshName,
                        StringComparison.OrdinalIgnoreCase))
                {
                    return index;
                }
            }

            return -1;
        }

        // Stock copied actors keep the source nation's item names
        // (peasco_tools.actor lists peaaus_axe.mesh), so peasco_axe.mesh
        // matches the single item named *_axe.mesh.
        internal static int FindActorItemBySuffix(
            IReadOnlyList<C3ActorItemRow> actorItems,
            string meshName)
        {
            int separator = meshName.IndexOf('_');
            if (separator < 0 || separator == meshName.Length - 1)
            {
                return -1;
            }

            string suffix = meshName[separator..];
            int meshIndex = -1;
            for (int index = 0; index < actorItems.Count; index++)
            {
                if (!actorItems[index].Name.EndsWith(
                        suffix,
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (meshIndex >= 0)
                {
                    return -1;
                }

                meshIndex = index;
            }

            return meshIndex;
        }

        private static int FirstUseableMesh(
            IReadOnlyList<bool> useableMeshes,
            int actorItemCount)
        {
            if (useableMeshes == null)
            {
                return -1;
            }

            int count = Math.Min(useableMeshes.Count, actorItemCount);
            for (int index = 0; index < count; index++)
            {
                if (!useableMeshes[index])
                {
                    continue;
                }

                return index;
            }

            return -1;
        }

        private static string SelectMaterial(
            C3MaterialPropertyRow materialProperty,
            int meshIndex,
            C3ObjectSeason season)
        {
            if (materialProperty.Mesh == null ||
                meshIndex < 0 ||
                meshIndex >= materialProperty.Mesh.Count)
            {
                throw new InvalidDataException(
                    $"Cossacks object has no material entry for mesh {meshIndex}");
            }

            C3MeshMaterialRow mesh = materialProperty.Mesh[meshIndex];
            // A prop without autumn or spring materials shows its summer ones then.
            string? seasonalMaterial = mesh.UseSeasonMaterial
                ? ListString(SeasonList(mesh, season), 0) ?? ListString(mesh.UseableSummerMaterials, 0)
                : null;
            return seasonalMaterial ?? ListString(mesh.UseableMaterials, 0) ??
                mesh.DefaultMaterialName;
        }

        // A map saves the material its editor rolled; the match's season
        // picks the same entry of that season's list.
        private static string SeasonMaterial(
            C3MaterialPropertyRow materialProperty,
            int meshIndex,
            C3ObjectSeason season,
            string saved)
        {
            if (materialProperty.Mesh == null || meshIndex < 0 || meshIndex >= materialProperty.Mesh.Count)
                return saved;
            C3MeshMaterialRow mesh = materialProperty.Mesh[meshIndex];
            if (!mesh.UseSeasonMaterial) return saved;
            int index = -1;
            foreach (C3ObjectSeason each in new[] { C3ObjectSeason.Summer, C3ObjectSeason.Winter, C3ObjectSeason.Autumn, C3ObjectSeason.Spring })
                if (index < 0) index = IndexOf(SeasonList(mesh, each), saved);
            if (index < 0) return saved;
            return ListString(SeasonList(mesh, season), index) ?? ListString(mesh.UseableSummerMaterials, index) ?? saved;
        }

        private static IReadOnlyList<string>? SeasonList(C3MeshMaterialRow mesh, C3ObjectSeason season) => season switch
        {
            C3ObjectSeason.Winter => mesh.UseableWinterMaterials,
            C3ObjectSeason.Autumn => mesh.UseableAutumnMaterials,
            C3ObjectSeason.Spring => mesh.UseableSpringMaterials,
            _ => mesh.UseableSummerMaterials
        };

        private static int IndexOf(IReadOnlyList<string>? values, string value)
        {
            if (values == null) return -1;
            for (int index = 0; index < values.Count; index++)
                if (string.Equals(values[index], value, StringComparison.OrdinalIgnoreCase)) return index;
            return -1;
        }

        private static string? ListString(IReadOnlyList<string>? values, int index)
        {
            return values != null &&
                index >= 0 &&
                index < values.Count &&
                !string.IsNullOrEmpty(values[index])
                ? values[index]
                : null;
        }

        private static string? VariantMeshName(string actorName, string objectName)
        {
            int separator = objectName.LastIndexOf('.');
            if (separator < 0 ||
                !int.TryParse(
                    objectName[(separator + 1)..],
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out int variant))
            {
                return null;
            }

            return $"{actorName}{variant}.mesh";
        }

        private static string ObjectLookupName(string objectName)
        {
            int separator = objectName.LastIndexOf('.');
            return separator >= 0 && int.TryParse(
                objectName[(separator + 1)..],
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out _)
                ? objectName[..separator]
                : objectName;
        }

        private static string? UndottedMeshName(string meshName)
        {
            if (!meshName.EndsWith(".mesh", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            string baseName = meshName[..^5];
            return baseName.Contains(".", StringComparison.Ordinal)
                ? baseName.Replace(".", string.Empty) + ".mesh"
                : null;
        }

        private static string NonEmpty(string value, string fallback)
        {
            return string.IsNullOrEmpty(value) ? fallback : value;
        }
        private static C3MapObjectKind ParseKind(string kind)
        {
            return kind.ToLowerInvariant() switch
            {
                "units" => C3MapObjectKind.Unit,
                "buildings" => C3MapObjectKind.Building,
                "env" => C3MapObjectKind.Environment,
                "misc" => C3MapObjectKind.Miscellaneous,
                _ => throw new InvalidDataException($"Unknown Cossacks object kind {kind}")
            };
        }

    }
}
