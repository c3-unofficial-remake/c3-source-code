// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Gameplay;
using C3Assets;
using C3Runtime;
using C3World;
using Unity.Mathematics;
using UnityEngine;

namespace C3Objects
{
    internal readonly struct C3ObjectCollisionMaskDefinition
    {
        public C3ObjectCollisionMaskDefinition(
            int priority,
            float scaleFactor,
            bool usesObjectRotation,
            string[] rows)
        {
            Priority = priority;
            ScaleFactor = scaleFactor;
            UsesObjectRotation = usesObjectRotation;
            Rows = rows;
        }

        public int Priority { get; }
        public float ScaleFactor { get; }
        public bool UsesObjectRotation { get; }
        public string[] Rows { get; }
        public bool IsValid => Rows is { Length: > 0 };
    }

    internal readonly struct C3ObjectCollisionBodyDefinition
    {
        public C3ObjectCollisionBodyDefinition(
            bool movable,
            float mass,
            float broadphaseRadius,
            float radius,
            float maximumSeparationStep,
            float separationEpsilon,
            float maximumAvoidDistanceFactor,
            float avoidRotationStepRadians,
            float stuckDirectionCosineThreshold,
            float retryDirectionCosineThreshold,
            float stuckMovementEpsilon,
            float externalPointDistanceEpsilon,
            float avoidPointCosineThreshold,
            int maximumCollideCounter)
        {
            Movable = movable;
            Mass = mass;
            BroadphaseRadius = broadphaseRadius;
            Radius = radius;
            MaximumSeparationStep = maximumSeparationStep;
            SeparationEpsilon = separationEpsilon;
            MaximumAvoidDistanceFactor = maximumAvoidDistanceFactor;
            AvoidRotationStepRadians = avoidRotationStepRadians;
            StuckDirectionCosineThreshold = stuckDirectionCosineThreshold;
            RetryDirectionCosineThreshold = retryDirectionCosineThreshold;
            StuckMovementEpsilon = stuckMovementEpsilon;
            ExternalPointDistanceEpsilon = externalPointDistanceEpsilon;
            AvoidPointCosineThreshold = avoidPointCosineThreshold;
            MaximumCollideCounter = maximumCollideCounter;
        }

        public bool Movable { get; }
        public float Mass { get; }
        public float BroadphaseRadius { get; }
        public float Radius { get; }
        public float MaximumSeparationStep { get; }
        public float SeparationEpsilon { get; }
        public float MaximumAvoidDistanceFactor { get; }
        public float AvoidRotationStepRadians { get; }
        public float StuckDirectionCosineThreshold { get; }
        public float RetryDirectionCosineThreshold { get; }
        public float StuckMovementEpsilon { get; }
        public float ExternalPointDistanceEpsilon { get; }
        public float AvoidPointCosineThreshold { get; }
        public int MaximumCollideCounter { get; }
        public bool IsValid =>
            BroadphaseRadius > 0f &&
            Radius > 0f &&
            Mass > 0f &&
            MaximumSeparationStep >= 0f &&
            MaximumAvoidDistanceFactor > 0f &&
            AvoidRotationStepRadians >= 0f &&
            StuckMovementEpsilon >= 0f &&
            ExternalPointDistanceEpsilon >= 0f &&
            MaximumCollideCounter >= 0;

    }

    internal readonly struct C3ObjectCollisionDefinition
    {
        public C3ObjectCollisionDefinition(
            C3ObjectCollisionMaskDefinition navigationMask,
            C3ObjectCollisionBodyDefinition body,
            C3ObjectSelectionBoundsDefinition selectionBounds,
            bool collisionDetectionEnabled)
        {
            NavigationMask = navigationMask;
            Body = body;
            SelectionBounds = selectionBounds;
            CollisionDetectionEnabled = collisionDetectionEnabled;
        }

        public C3ObjectCollisionMaskDefinition NavigationMask { get; }
        public C3ObjectCollisionBodyDefinition Body { get; }
        public C3ObjectSelectionBoundsDefinition SelectionBounds { get; }
        public bool CollisionDetectionEnabled { get; }
    }

    internal readonly struct C3ObjectSelectionBoundsDefinition
    {
        public C3ObjectSelectionBoundsDefinition(
            bool useCustomAabbInSpacePartition,
            bool useCustomTransformed,
            string boundingData,
            string boundingSpace,
            Vector3 minimum,
            Vector3 maximum)
        {
            UseCustomAabbInSpacePartition = useCustomAabbInSpacePartition;
            UseCustomTransformed = useCustomTransformed;
            BoundingData = boundingData ?? string.Empty;
            BoundingSpace = boundingSpace ?? string.Empty;
            Minimum = minimum;
            Maximum = maximum;
        }

        public bool UseCustomAabbInSpacePartition { get; }
        public bool UseCustomTransformed { get; }
        public string BoundingData { get; }
        public string BoundingSpace { get; }
        public Vector3 Minimum { get; }
        public Vector3 Maximum { get; }
        public bool IsValid =>
            Minimum.x <= Maximum.x &&
            Minimum.y <= Maximum.y &&
            Minimum.z <= Maximum.z;
        public bool UsesCustomRayBounds =>
            string.Equals(BoundingData, "cbdCustom", StringComparison.OrdinalIgnoreCase) &&
            IsValid;
    }

    internal sealed class C3ObjectCatalog : IC3ObjectCatalog
    {
        private readonly HashSet<string> missingCombatMeshes = new(StringComparer.OrdinalIgnoreCase);

        private readonly C3AssetSet assets;
        // By kind, then by each name an object answers to: its key.
        private readonly Dictionary<string, Dictionary<string, string>> objectPaths = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, C3ActorRow> actors = new(StringComparer.OrdinalIgnoreCase);
        private readonly C3ObjectAnimationCatalog animations;
        private readonly C3ObjectMaterialCatalog materials;
        private readonly C3ObjectShaderCatalog shaders;
        private readonly List<C3ConstructionAssetMetadata> constructionAssetMetadata = new();
        private readonly Dictionary<string, IReadOnlyList<C3ShotPointDefinition>> combatShotPoints =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, float2> resourcePoints = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (float3 Minimum, float3 Maximum)> hullBoxes =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (string Door, float Roll)> gateDoors = new(StringComparer.OrdinalIgnoreCase);
        // By the gun's alias, then the wheel child's name.
        private readonly Dictionary<string, Dictionary<string, (Vector3 Offset, float Radius)>> wheels =
            new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<int, float2[]> wallBuilderPoints = new();
        // The wall piece variation each raster sprite draws, and a gate's door masks by variation.
        private readonly Dictionary<int, int> wallVariations = new();
        private readonly Dictionary<int, (string[] Open, string[] Closed)> gateDoorMasks = new();
        // By object key.
        private readonly Dictionary<string, C3ObjectBasis> bases = new(StringComparer.OrdinalIgnoreCase);

        internal C3ShipCatalog Ships { get; }
        // What the gameplay data says of scenery by its names.
        public C3Scenery Scenery { get; }
        // The clip and state names the original's scripts use.
        internal C3AnimationNames AnimationNames { get; }
        private readonly HashSet<string> peasants = new(StringComparer.OrdinalIgnoreCase);
        // Whether an object, by its alias, is a peasant, whose first child
        // carries its tools.
        internal bool IsPeasant(string alias) => peasants.Contains(alias);
        private readonly float unitCollisionRadius;
        internal C3AssetSet Assets => assets;
        internal IReadOnlyDictionary<string, C3ActorRow> Actors => actors;
        internal C3ObjectAnimationCatalog Animations => animations;
        internal C3ObjectMaterialCatalog Materials => materials;
        internal C3ObjectShaderCatalog Shaders => shaders;

        // The catalog over what the asset stage built for these roots, and
        // the points and hulls the gameplay data's definitions hold, and what
        // its scenery yields.
        // unitCollisionRadius: the rules' land unit collision radius, which a
        // ship's inertia radius is a factor of.
        internal C3ObjectCatalog(C3AssetSet assets, IReadOnlyList<C3ObjectDefinition> objects,
            float unitCollisionRadius, IReadOnlyList<C3SceneryYieldDefinition>? yields = null,
            C3Scenery? scenery = null, C3AnimationNames animationNames = default)
        {
            if (!(unitCollisionRadius > 0f))
                throw new InvalidDataException("The rules give units no collision radius.");
            this.unitCollisionRadius = unitCollisionRadius;
            Scenery = scenery ?? new C3Scenery();
            this.assets = assets;
            AnimationNames = animationNames;
            foreach (C3ObjectDefinition definition in objects)
                if (definition.Usage == C3ObjectUsage.Peasant) peasants.Add(definition.Alias);
            foreach (C3SceneryYieldDefinition yield in yields ?? Array.Empty<C3SceneryYieldDefinition>())
                this.yields[yield.Name] = yield.Resource;
            C3AssetData data = assets.Of("objects");
            Ships = new C3ShipCatalog(objects);
            LoadPoints(objects);
            foreach (C3ObjectNameRow name in data.ObjectNames)
            {
                if (!objectPaths.TryGetValue(name.Kind, out Dictionary<string, string> paths))
                    objectPaths.Add(name.Kind, paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
                paths.TryAdd(name.FileName, name.Key);
                paths[name.Name] = name.Key;
            }

            foreach (C3ObjectRow row in data.Objects)
            {
                C3ScalePropertyRow scale = row.ScaleProperty;
                C3OffsetPropertyRow offset = row.OffsetProperty;
                bases.Add(row.Key, new C3ObjectBasis(scale.DefaultScale, row.DirectionUpProperty.DefaultRollAngle,
                    scale.RandomScale, scale.MinimumScaleFactor, scale.MaximumScaleFactor,
                    offset.Offset, offset.CollideWater));
            }

            foreach (C3ActorRow actor in data.Actors) actors[actor.LODActorName] = actor;
            animations = new C3ObjectAnimationCatalog(assets, animationNames);
            materials = new C3ObjectMaterialCatalog(assets.Of("materials").Materials);
            shaders = new C3ObjectShaderCatalog(data.Shaders);
            // Builder slots per wall variation; like objcustom points they are
            // the original's offsets that cross into Unity axes by reflecting Z.
            foreach (C3WallCustomRow entry in data.Walls)
            {
                float2[] points = new float2[entry.BuilderPoints.Count];
                for (int index = 0; index < points.Length; index++)
                    points[index] = new float2(entry.BuilderPoints[index].X, -entry.BuilderPoints[index].Y);
                if (!wallBuilderPoints.TryAdd(entry.Variation, points))
                    throw new InvalidDataException($"Wall custom metadata duplicates variation {entry.Variation}.");
                if (entry.Sprite < 0 || entry.Sprite >= C3WallLayout.SpriteCount || !wallVariations.TryAdd(entry.Sprite, entry.Variation))
                    throw new InvalidDataException($"Wall variation {entry.Variation} draws sprite {entry.Sprite}, which is no free sprite.");
                bool gate = entry.Sprite >= C3WallLayout.GateSpriteFirst;
                if (gate != (entry.DoorOpen.Length != 0 && entry.DoorClosed.Length != 0))
                    throw new InvalidDataException(gate
                        ? $"Gate variation {entry.Variation} has no door."
                        : $"Wall variation {entry.Variation} has a door but draws no gate.");
                if (gate) gateDoorMasks.Add(entry.Variation, (entry.DoorOpen, entry.DoorClosed));
            }
        }

        // A deposit's summer and desert looks.
        internal static IEnumerable<C3DepositModel> Deposit(C3DepositDefinition deposit)
        {
            C3ResourceDepositKind kind = deposit.Resource switch
            {
                C3ResourceKind.Gold => C3ResourceDepositKind.Gold,
                C3ResourceKind.Iron => C3ResourceDepositKind.Iron,
                C3ResourceKind.Coal => C3ResourceDepositKind.Coal,
                _ => throw new InvalidDataException($"Deposit '{deposit.Model}' yields {deposit.Resource}, which no mine takes.")
            };
            yield return new C3DepositModel(deposit.Model, kind, false, deposit.Model,
                Array.AsReadOnly(deposit.Patterns ?? Array.Empty<string>()));
            if (!string.IsNullOrEmpty(deposit.DesertModel))
                yield return new C3DepositModel(deposit.DesertModel, kind, true, deposit.Model,
                    Array.AsReadOnly(deposit.DesertPatterns ?? Array.Empty<string>()));
        }

        public IReadOnlyList<C3ConstructionAssetMetadata>
            ConstructionAssetMetadata => constructionAssetMetadata;

        // Builder slots of a wall piece by its variation, the object suffix
        // (eurswa_02 is variation 2).
        public IReadOnlyList<float2> WallBuilderPoints(int variation) =>
            wallBuilderPoints.TryGetValue(variation, out float2[] points)
                ? points
                : throw new InvalidDataException($"Wall variation {variation} has no builder points.");

        // Whether a raster sprite draws a wall piece, and the piece's variation.
        public bool IsWallSprite(int sprite) => wallVariations.ContainsKey(sprite);

        public int WallVariation(int sprite) =>
            wallVariations.TryGetValue(sprite, out int variation)
                ? variation
                : throw new InvalidDataException($"Wall sprite {sprite} draws no piece.");

        // A gate piece's door cells (C3WallCustomRow.DoorOpen/DoorClosed) by its variation.
        public string[] GateDoor(int variation, bool open) =>
            gateDoorMasks.TryGetValue(variation, out var door)
                ? open ? door.Open : door.Closed
                : throw new InvalidDataException($"Wall variation {variation} has no gate door.");

        // What the definitions say of where an object's points are, by its
        // alias; balance variants share an alias and its points.
        private void LoadPoints(IEnumerable<C3ObjectDefinition> objects)
        {
            HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
            foreach (C3ObjectDefinition definition in objects)
            {
                string sid = definition.Alias;
                if (!seen.Add(sid)) continue;
                if (definition.Building is { } building)
                {
                    C3ConstructionDecalDefinition decal = building.Decal is { Scale: > 0f } source
                        ? new C3ConstructionDecalDefinition(source.Scale, new float2(source.OffsetX, source.OffsetY), source.Angle,
                            source.Name ?? string.Empty)
                        : default;
                    float2? delivery = building.DeliveryPoint is { } point ? new float2(point.X, point.Z) : null;
                    constructionAssetMetadata.Add(new C3ConstructionAssetMetadata(sid,
                        building.BuilderPoints.Select(point => new float2(point.X, point.Z)),
                        building.Exits.Select(point => new float3(point.X, point.Y, point.Z)), delivery, decal));
                    if (delivery.HasValue) resourcePoints.Add(sid, delivery.Value);
                    if (building.Door is { } door)
                    {
                        foreach (C3GateSprite sprite in door.Sprites)
                        {
                            if (string.IsNullOrWhiteSpace(door.Name) || string.IsNullOrWhiteSpace(sprite.Name) ||
                                !float.IsFinite(sprite.Roll) || !gateDoors.TryAdd(sprite.Name, (door.Name, sprite.Roll)))
                                throw new InvalidDataException($"Gate '{definition.Id}' has an invalid door.");
                        }
                    }
                }
                else if (definition.Transport is { } transport)
                {
                    constructionAssetMetadata.Add(new C3ConstructionAssetMetadata(sid, null,
                        transport.Exits.Select(point => new float3(point.X, point.Y, point.Z)), null, default));
                }

                if (definition.Artillery is { } artillery && artillery.Wheels is { Length: > 0 })
                {
                    Dictionary<string, (Vector3, float)> rolled = new(StringComparer.OrdinalIgnoreCase);
                    foreach (C3ArtilleryWheel wheel in artillery.Wheels)
                    {
                        if (string.IsNullOrWhiteSpace(wheel.Name) || !float.IsFinite(wheel.X) || !float.IsFinite(wheel.Y) ||
                            !float.IsFinite(wheel.Z) || !(wheel.Radius > 0f) ||
                            !rolled.TryAdd(wheel.Name, (new Vector3(wheel.X, wheel.Y, wheel.Z), wheel.Radius)))
                            throw new InvalidDataException($"A wheel of '{definition.Id}' is invalid.");
                    }

                    wheels.Add(sid, rolled);
                }

                // The box as the original's files hold it, in their axes.
                if (definition.Ship?.Hull is { } box)
                    hullBoxes.Add(sid, (new float3(box.MinimumX, box.MinimumY, box.MinimumZ),
                        new float3(box.MaximumX, box.MaximumY, box.MaximumZ)));

                C3ShotPoint[] shots = definition.Combat.ShotPoints;
                if (shots.Length == 0) continue;
                C3ShotPointDefinition[] points = new C3ShotPointDefinition[shots.Length];
                for (int index = 0; index < shots.Length; index++)
                {
                    C3ShotPoint point = shots[index];
                    bool turns = point.MinimumAngle.HasValue || point.MaximumAngle.HasValue;
                    if (!float.IsFinite(point.X) || !float.IsFinite(point.Y) || !float.IsFinite(point.Z) ||
                        turns && (!point.MinimumAngle.HasValue || !point.MaximumAngle.HasValue ||
                            !float.IsFinite(point.MinimumAngle.Value) || !float.IsFinite(point.MaximumAngle.Value) ||
                            point.MinimumAngle.Value >= point.MaximumAngle.Value ||
                            point.MaximumAngle.Value - point.MinimumAngle.Value > 360f) ||
                        point.Slot is < 0 or > 3)
                    {
                        throw new InvalidDataException($"A shot point of '{definition.Id}' is invalid.");
                    }

                    points[index] = new C3ShotPointDefinition(point.X, point.Y, point.Z,
                        point.MinimumAngle ?? 0f, point.MaximumAngle ?? 0f, point.Slot ?? -1, turns);
                }

                combatShotPoints.Add(sid, Array.AsReadOnly(points));
            }
        }

        internal IReadOnlyList<C3ShotPointDefinition> CombatShotPoints(
            string objectSid)
        {
            return combatShotPoints.TryGetValue(
                objectSid,
                out IReadOnlyList<C3ShotPointDefinition> points)
                ? points
                : Array.Empty<C3ShotPointDefinition>();
        }

        internal C3CombatPresentationMetadata ResolveCombatPresentation(
            string objectSid,
            int sourceSlot,
            float walkAnimationRate = 1f)
        {
            string lookupName = ObjectLookupName(objectSid);
            string propertyPath = PropertyPath("units", objectSid) ??
                PropertyPath("units", lookupName) ??
                throw new InvalidDataException(
                    $"Unknown Cossacks combat unit {objectSid}.");
            C3ActorPropertyRow actorProperty = assets.Object(propertyPath).ActorProperty;
            string actorName = NonEmpty(actorProperty.LODActorName, objectSid);
            if (!actors.TryGetValue(
                    actorName,
                    out C3ActorRow actorEntry))
            {
                throw new InvalidDataException(
                    $"Unknown Cossacks actor {actorName}.");
            }

            C3ActorRow actor = actorEntry.Checked();
            return animations.ResolveCombatPresentation(
                objectSid,
                propertyPath,
                actor,
                sourceSlot, walkAnimationRate);
        }

        internal C3AnimationCyclesDefinition? ResolveAnimationCycles(string objectSid)
        {
            string propertyPath = PropertyPath("units", objectSid) ??
                PropertyPath("units", ObjectLookupName(objectSid));
            if (propertyPath == null) return null;
            string actorName = NonEmpty(assets.Object(propertyPath).ActorProperty.LODActorName, objectSid);
            return actors.TryGetValue(actorName, out C3ActorRow actor) && actor.Checked().HasAnimations
                ? animations.ResolveAnimationCycles(propertyPath, actor.Checked())
                : null;
        }

        public C3UnitMotionDefinition ResolveUnitMotion(string objectName)
        {
            string lookupName = ObjectLookupName(objectName);
            string propertyPath = PropertyPath("units", objectName) ??
                PropertyPath("units", lookupName) ??
                throw new InvalidDataException(
                    $"Unknown Cossacks unit {objectName}");
            C3UnitMotionDefinition definition = animations.ResolveUnitMotion(
                propertyPath).Definition;
            return definition.IsValid
                ? definition
                : throw new InvalidDataException(
                    $"Cossacks unit {objectName} has no locomotion definition");
        }

        // A gun's wheel child: where it sits in the gun's model, in the
        // original's axes, and the radius it rolls with.
        internal bool TryGetWheel(string objectName, string childName, out Vector3 sourceOffset, out float radius)
        {
            if (wheels.TryGetValue(objectName, out Dictionary<string, (Vector3 Offset, float Radius)> rolled) &&
                rolled.TryGetValue(childName, out (Vector3 Offset, float Radius) wheel))
            {
                sourceOffset = wheel.Offset;
                radius = wheel.Radius;
                return true;
            }

            sourceOffset = default;
            radius = 0f;
            return false;
        }

        // A gate's door is an object of its own, parented to the gate and
        // turned by its own roll. That roll runs opposite to
        // DefaultRollAngle, so it is the door's orientation as is.
        internal bool TryGetGateDoor(string gateName, out string door, out float roll)
        {
            bool found = gateDoors.TryGetValue(gateName, out (string Door, float Roll) gate);
            door = found ? gate.Door : string.Empty;
            roll = gate.Roll;
            return found;
        }

        public C3ObjectCollisionBodyDefinition ResolveUnitCollision(string objectName) =>
            ResolveUnitCollision(objectName, out _);

        internal C3ObjectCollisionBodyDefinition ResolveUnitCollision(string objectName, out float4 contactBounds)
        {
            string lookupName = ObjectLookupName(objectName);
            string propertyPath = PropertyPath("units", objectName) ??
                PropertyPath("units", lookupName) ??
                throw new InvalidDataException(
                    $"Unknown Cossacks unit {objectName}");
            C3ObjectCollisionDefinition collision = ResolveCollision(propertyPath);
            C3ObjectSelectionBoundsDefinition bounds = collision.SelectionBounds;
            contactBounds = bounds.UseCustomAabbInSpacePartition
                ? new float4(bounds.Maximum.x, -bounds.Minimum.z, -bounds.Minimum.x, bounds.Maximum.z)
                : default;
            C3ObjectCollisionBodyDefinition body = collision.Body;
            return Ships.TryGet(objectName, out C3ShipBlock ship)
                ? ShipCollision(body, unitCollisionRadius * ship.Inertia.Radius, ship.Inertia.Mass)
                : body;
        }

        // radius: the ship's inertia radius, a factor of the rules' unit
        // collision radius. Every ship passes a delta step factor of 0.1.
        private static C3ObjectCollisionBodyDefinition ShipCollision(
            C3ObjectCollisionBodyDefinition body, float radius, float massFactor)
        {
            return new C3ObjectCollisionBodyDefinition(
                movable: true,
                mass: massFactor,
                broadphaseRadius: 2f * radius,
                radius: radius,
                maximumSeparationStep: 0.005f / 0.1f,
                separationEpsilon: 0.001f,
                maximumAvoidDistanceFactor: 2f,
                avoidRotationStepRadians: 5f * Mathf.Deg2Rad,
                stuckDirectionCosineThreshold: 1f,
                retryDirectionCosineThreshold: Mathf.Cos(4f * Mathf.Deg2Rad),
                stuckMovementEpsilon: 0.02f,
                externalPointDistanceEpsilon: 0.005f,
                avoidPointCosineThreshold: Mathf.Cos(180f * Mathf.Deg2Rad),
                maximumCollideCounter: 7 * 3);
        }

        public C3ObjectCollisionMaskDefinition ResolveBuildingNavigationMask(
            string objectName)
        {
            string lookupName = ObjectLookupName(objectName);
            string propertyPath = PropertyPath("buildings", objectName) ??
                PropertyPath("buildings", lookupName) ??
                throw new InvalidDataException(
                    $"Unknown Cossacks building {objectName}");
            return ResolveCollision(propertyPath).NavigationMask;
        }

        internal C3ObjectBasis Basis(C3MapObjectKind kind, string objectName)
        {
            string kindName = KindName(kind);
            return BasisAt(PropertyPath(kindName, objectName) ??
                PropertyPath(kindName, ObjectLookupName(objectName)) ??
                throw new InvalidDataException($"Unknown Cossacks object {kindName}/{objectName}"));
        }

        internal C3ObjectBasis BasisAt(string propertyPath) => bases[propertyPath];

        // The largest absolute component of a building's custom bounding
        // AABB (GetGameObjectCustomBoundingAABBByHandle as the balloon launch
        // reads it); 0 for an object without building properties.
        public float ResolveBuildingBoundingRadius(string objectName)
        {
            string? propertyPath = PropertyPath("buildings", objectName) ??
                PropertyPath("buildings", ObjectLookupName(objectName));
            if (propertyPath == null) return 0f;
            C3ObjectSelectionBoundsDefinition bounds = ResolveCollision(propertyPath).SelectionBounds;
            Vector3 low = bounds.Minimum, high = bounds.Maximum;
            return Mathf.Max(Mathf.Max(Mathf.Abs(low.x), Mathf.Abs(low.y), Mathf.Abs(low.z)),
                Mathf.Max(Mathf.Abs(high.x), Mathf.Abs(high.y), Mathf.Abs(high.z)));
        }

        internal C3CombatGeometry? ResolveCombatGeometry(string objectName, bool building)
        {
            string kind = building ? "buildings" : "units";
            if (PropertyPath(kind, objectName) == null &&
                PropertyPath(kind, ObjectLookupName(objectName)) == null)
            {
                LogMissingCombatMesh(objectName, "no property path; using the legacy sphere");
                return null;
            }
            var resolved = new C3ObjectVisualResolver(this).Resolve(
                building ? C3MapObjectKind.Building : C3MapObjectKind.Unit, objectName);
            var models = new C3ObjectModelCatalog(assets);
            var triangles = new List<float3>();
            Matrix4x4 basis = resolved.Basis.ModelToWorld(Vector3.zero, Vector2.up);
            foreach (C3ResolvedObjectPart part in resolved.Parts)
            {
                if (!part.IsMain) continue;
                var model = models.Parse(part);
                foreach (int index in model.Indices)
                    triangles.Add((float3)basis.MultiplyPoint3x4(model.Vertices[index]));
            }
            var bounds = resolved.Collision.SelectionBounds;
            if (triangles.Count == 0)
                LogMissingCombatMesh(objectName, "no main mesh; using the selection bbox");
            return new C3CombatGeometry(
                new float3(bounds.Minimum.x, bounds.Minimum.y, -bounds.Maximum.z),
                new float3(bounds.Maximum.x, bounds.Maximum.y, -bounds.Minimum.z), triangles.ToArray());
        }

        // Catalog builds resolve combat geometry on several workers.
        internal void LogMissingCombatMesh(string objectName, string reason)
        {
            bool first;
            lock (missingCombatMeshes) first = missingCombatMeshes.Add(objectName);
            if (first) Debug.Log($"Combat geometry '{objectName}': {reason}.");
        }

        // Water plants float (C3ObjectRow.Floats): they stand at the water's
        // surface over water (C3CombatMath.StandHeight).
        public bool Floats(string objectName)
        {
            lock (floats)
            {
                if (floats.TryGetValue(objectName, out bool known)) return known;
                string? propertyPath = PropertyPath("env", objectName) ?? PropertyPath("env", ObjectLookupName(objectName));
                bool floating = propertyPath != null && assets.Object(propertyPath).Floats;
                floats.Add(objectName, floating);
                return floating;
            }

        }

        private readonly Dictionary<string, bool> floats = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, C3ResourceKind> yields = new(StringComparer.OrdinalIgnoreCase);

        public bool IsEnvironmentResource(string objectName) =>
            string.Equals(EnvironmentCategory(objectName), "resources", StringComparison.OrdinalIgnoreCase);

        // What of the scenery's plants an object is, by its category: the
        // resources are wood, the decor grass, bushes, flowers and reeds.
        // A mod's ruins, wells and fences take the tree shader too, in a
        // category of their own, and are no plant.
        public C3Vegetation Vegetation(string objectName)
        {
            string category = EnvironmentCategory(objectName);
            if (string.Equals(category, "resources", StringComparison.OrdinalIgnoreCase)) return C3Vegetation.Wood;
            if (string.Equals(category, "decor", StringComparison.OrdinalIgnoreCase)) return C3Vegetation.Plant;
            return C3Vegetation.None;
        }

        private string EnvironmentCategory(string objectName)
        {
            string lookupName = ObjectLookupName(objectName);
            string propertyPath = PropertyPath("env", objectName) ??
                PropertyPath("env", lookupName) ??
                throw new InvalidDataException(
                    $"Unknown Cossacks environment object {objectName}");
            return assets.Object(propertyPath).StringProperty.CategorieName;
        }

        // Wood and stone are what the original's scenery script yields for
        // an object (the gameplay data's scenery yields); its mines and
        // fields are gathered otherwise.
        public bool TryGetEnvironmentResourceKind(
            string objectName,
            out C3EnvironmentResourceKind kind)
        {
            C3ResourceKind resource = default;
            bool yields = this.yields.TryGetValue(objectName, out resource) ||
                this.yields.TryGetValue(ObjectLookupName(objectName), out resource);
            kind = resource == C3ResourceKind.Stone ? C3EnvironmentResourceKind.Stone : C3EnvironmentResourceKind.Wood;
            return yields && resource is C3ResourceKind.Wood or C3ResourceKind.Stone;
        }

        public bool TryGetResourcePoint(string objectSid, out float2 point) =>
            resourcePoints.TryGetValue(objectSid, out point);

        public bool TryGetHullBox(string objectSid, out (float3 Minimum, float3 Maximum) box) =>
            hullBoxes.TryGetValue(objectSid, out box);

        internal C3ShotObstacleBounds ResolveShotObstacleBounds(string sid, bool building)
        {
            string kind = building ? "buildings" : "units";
            string? path = PropertyPath(kind, sid) ?? PropertyPath(kind, ObjectLookupName(sid));
            bool hullBox = TryGetHullBox(sid, out var hull);
            if (!hullBox && (!building || path == null)) return default;
            C3ObjectSelectionBoundsDefinition? bounds = path == null ? null : ResolveCollision(path).SelectionBounds;
            Vector3 low = hullBox ? hull.Minimum : bounds!.Value.Minimum;
            Vector3 high = hullBox ? hull.Maximum : bounds!.Value.Maximum;
            // The original's transformed ray box uses the object's left/up/direction
            // basis, a galley's hull box too. Its uniform scene scale cancels
            // against the box's scale.
            if (bounds?.UseCustomTransformed == true)
                return new C3ShotObstacleBounds(new float3(-high.x, low.y, -high.z),
                    new float3(-low.x, high.y, -low.z), transformed: true);
            return new C3ShotObstacleBounds(new float3(low.x, low.y, -high.z),
                new float3(high.x, high.y, -low.z));
        }

        // How often the original runs an object's state machine: its prop's
        // statemachineproperty.StateMachineInterval, inherited from the ref
        // prop (refunit, refbuilding) unless the object's own sets it. Zero
        // for a building without a prop of its own, which runs none.
        // A sown field is scenery: its prop is among the environment's.
        internal int StateMachineIntervalMilliseconds(string objectSid, bool building = false, bool scenery = false)
        {
            string kind = scenery ? "env" : building ? "buildings" : "units";
            string? propertyPath = PropertyPath(kind, objectSid) ?? PropertyPath(kind, ObjectLookupName(objectSid));
            if (propertyPath == null)
                return building ? 0 : throw new InvalidDataException($"Unknown Cossacks {(scenery ? "scenery" : "unit")} {objectSid}.");
            int interval = assets.Object(propertyPath).StateMachineProperty.StateMachineInterval;
            if (interval <= 0)
                throw new InvalidDataException($"Object '{objectSid}' has an invalid state-machine interval.");
            return interval;
        }

        // Whether a map object's saved body opens with its state machine:
        // its prop's statemachineproperty.Enabled.
        internal bool HasStateMachine(string kind, string objectName)
        {
            string propertyPath = PropertyPath(kind, objectName) ??
                PropertyPath(kind, ObjectLookupName(objectName)) ??
                throw new InvalidDataException($"Unknown Cossacks object {kind}/{objectName}");
            return assets.Object(propertyPath).StateMachineProperty.Enabled;
        }

        public bool IsGameplayStateInactive(
            C3MapObjectKind kind,
            string objectName)
        {
            if (kind != C3MapObjectKind.Unit &&
                kind != C3MapObjectKind.Building)
            {
                throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
            }

            string objectKind = KindName(kind);
            string lookupName = ObjectLookupName(objectName);
            string propertyPath = PropertyPath(objectKind, objectName) ??
                PropertyPath(objectKind, lookupName) ??
                throw new InvalidDataException(
                    $"Unknown Cossacks object {objectKind}/{objectName}");
            C3StateMachinePropertyRow stateMachine = assets.Object(propertyPath).StateMachineProperty;
            return !stateMachine.Enabled || !stateMachine.Active;
        }

        internal C3ObjectCollisionDefinition ResolveCollision(string propertyPath)
        {
            C3CollisionMaskPropertyRow maskProperty = assets.Object(propertyPath).CollisionMaskProperty;
            C3ObjectCollisionMaskDefinition mask = default;
            if (maskProperty.Enabled &&
                maskProperty.WritesCollision &&
                maskProperty.Mask != null)
            {
                string[] rows = new string[maskProperty.Mask.Count];
                int width = -1;
                for (int row = 0; row < rows.Length; row++)
                {
                    string cells = maskProperty.Mask[row];
                    if (string.IsNullOrEmpty(cells))
                    {
                        throw new InvalidDataException(
                            $"Collision mask row {row} in {propertyPath} is empty");
                    }

                    width = width < 0 ? cells.Length : width;
                    if (cells.Length != width)
                    {
                        throw new InvalidDataException(
                            $"Collision mask rows in {propertyPath} have different widths");
                    }

                    foreach (char cell in cells)
                    {
                        if (cell != '0' && cell != '1')
                        {
                            throw new InvalidDataException(
                                $"Collision mask in {propertyPath} contains '{cell}'");
                        }
                    }

                    rows[row] = cells;
                }

                float scaleFactor = maskProperty.ScaleFactor;
                if (scaleFactor <= 0f)
                {
                    throw new InvalidDataException(
                        $"Collision mask scale in {propertyPath} must be positive");
                }

                if (maskProperty.UsesObjectScale)
                {
                    throw new NotSupportedException(
                        $"Object-scaled collision mask in {propertyPath} is not supported");
                }

                mask = new C3ObjectCollisionMaskDefinition(
                    maskProperty.Priority,
                    scaleFactor,
                    maskProperty.UsesObjectRotation,
                    rows);
            }

            C3CollisionMeshPropertyRow meshProperty = assets.Object(propertyPath).CollisionMeshProperty;
            C3ObjectSelectionBoundsDefinition selectionBounds = new(
                meshProperty.UseCustomInSpacePartition,
                meshProperty.UseCustomTransformed,
                meshProperty.BoundingData,
                meshProperty.BoundingSpace,
                meshProperty.CustomBoundingAABBMin,
                meshProperty.CustomBoundingAABBMax);
            if (selectionBounds.UseCustomAabbInSpacePartition &&
                !selectionBounds.IsValid)
            {
                throw new InvalidDataException(
                    $"Invalid custom selection AABB in {propertyPath}");
            }

            C3ObjectCollisionBodyDefinition body = default;
            if (meshProperty.Enabled && meshProperty.CIEnabled)
            {
                float radius = meshProperty.CIIntersectRadius;
                float mass = meshProperty.CIMass;
                float maximumStep = meshProperty.CIDeltaStep;
                if (radius <= 0f || mass <= 0f || maximumStep < 0f)
                {
                    throw new InvalidDataException(
                        $"Invalid collision-inertia values in {propertyPath}");
                }

                body = new C3ObjectCollisionBodyDefinition(
                    meshProperty.CIMovable,
                    mass,
                    meshProperty.CustomBoundingSphere ?? radius * 2f,
                    radius,
                    maximumStep,
                    meshProperty.CIEpsilonShift,
                    meshProperty.CIMaxDistKoef,
                    meshProperty.CIRotationSpeed * Mathf.Deg2Rad,
                    Mathf.Cos(meshProperty.CIStuckAngle * Mathf.Deg2Rad),
                    Mathf.Cos(meshProperty.CIEpsilonAngle * Mathf.Deg2Rad),
                    meshProperty.CIEpsilonMove,
                    meshProperty.CIDistExtPointEpsilon,
                    Mathf.Cos(meshProperty.CIAvoidPointMaxAngle * Mathf.Deg2Rad),
                    meshProperty.CIMaxCollideCounter);
            }

            return new C3ObjectCollisionDefinition(
                mask,
                body,
                selectionBounds,
                meshProperty.Detection);
        }

        internal bool HasObject(C3MapObjectKind kind, string name)
        {
            string directory = KindName(kind);
            return PropertyPath(directory, name) != null || PropertyPath(directory, ObjectLookupName(name)) != null;
        }

        internal string? PropertyPath(string kind, string name)
        {
            return objectPaths.TryGetValue(kind, out Dictionary<string, string> paths) &&
                paths.TryGetValue(name, out string path)
                ? path
                : null;
        }

        internal IEnumerable<string> ObjectNames(string kind)
        {
            return objectPaths.TryGetValue(kind, out Dictionary<string, string> paths)
                ? paths.Keys
                : Array.Empty<string>();
        }

        private static string NonEmpty(string value, string fallback) =>
            string.IsNullOrEmpty(value) ? fallback : value;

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

        internal static string KindName(C3MapObjectKind kind)
        {
            return kind switch
            {
                C3MapObjectKind.Unit => "units",
                C3MapObjectKind.Building => "buildings",
                C3MapObjectKind.Environment => "env",
                C3MapObjectKind.Miscellaneous => "misc",
                _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
            };
        }


    }

}
