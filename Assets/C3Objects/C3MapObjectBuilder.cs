// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Gameplay;
using C3Decals;
using C3Runtime;
using UnityEngine;

namespace C3Objects
{
    internal static class C3MapObjectBuilder
    {
        // New objects use definition transforms; saved map objects retain their
        // serialized transforms. Facing is gameplay yaw, in Unity degrees.
        internal static C3MapObjectRecord Place(int index, string sid, C3MapObjectKind kind,
            Vector3 position, C3ObjectVisualResolver resolver, string player = "", string? country = null,
            float? facing = null, C3ConstructionDefinition? construction = null,
            bool? selectable = null, string? meshNameOverride = null,
            Func<float, float, float>? terrainHeight = null, C3NationUnit? gameplay = null)
        {
            if (terrainHeight != null)
                position.y = gameplay?.Definition.Medium == C3ObjectMedium.Water ? 0f : terrainHeight(position.x, position.z);
            C3ResolvedObject visual = resolver.Resolve(kind, sid);
            float roll = visual.Basis.RollAngle - (facing ?? 0f);
            Vector2 orientation = facing.HasValue && (kind == C3MapObjectKind.Unit || kind == C3MapObjectKind.Environment)
                ? new Vector2(
                    -Mathf.Sin(facing.Value * Mathf.Deg2Rad), Mathf.Cos(facing.Value * Mathf.Deg2Rad))
                : C3ObjectTransform.RollOrientation(roll);
            C3MapDecalRecord? decal = construction?.Decal.IsDefined == true
                ? C3DecalBuilder.BuildingDecalRecord(construction, position, visual.Basis.Scale.x, roll)
                : null;
            string race = kind switch
            {
                C3MapObjectKind.Unit => "units",
                C3MapObjectKind.Building => "buildings",
                C3MapObjectKind.Environment => "env",
                C3MapObjectKind.Miscellaneous => "misc",
                _ => throw new ArgumentOutOfRangeException(nameof(kind))
            };
            return C3MapObjectRecord.Create(index, ToUnityPosition(position), visual.Basis.Scale,
                orientation, true, null, sid, race, player,
                selectable ?? kind is C3MapObjectKind.Unit or C3MapObjectKind.Building,
                decal: decal, countrySid: country, meshNameOverride: meshNameOverride);
        }

        internal static Shader ResolveShader(Shader? objectShader)
        {
            Shader shader = objectShader != null
                ? objectShader
                : Shader.Find("C3/Map Object");
            return shader != null
                ? shader
                : throw new InvalidOperationException(
                    "The C3 map object shader is not available");
        }

        internal static async ValueTask<PreparedMapObjects> PrepareAsync(
            C3Process process,
            Matrix4x4 parentLocalToWorld,
            string gameRoot,
            string mapPath,
            IReadOnlyList<C3MapObjectRecord> records,
            Shader shader,
            C3ObjectCatalog catalog,
            C3ObjectVisualResolver visualResolver,
            C3ObjectSeason season,
            IReadOnlyDictionary<string, int>? playerIndexOverrides,
            C3FrameBudget? budget,
            CancellationToken cancellationToken,
            C3ObjectRenderResources? resourceSource = null,
            C3ObjectRenderResources? sharedResources = null,
            string? sharedSet = null,
            Func<Vector3, C3ObjectSeason>? seasonAt = null)
        {
            using var timing = C3LoadProfiler.Measure(budget?.Progress, "preload/object preparation");
            // The season of the ground a record stands on, where seasons vary across the map.
            C3ObjectSeason SeasonOf(C3MapObjectRecord record) =>
                seasonAt == null || !record.HasSerializedTransform ? season : seasonAt(ToUnityPosition(record.Position));
            List<C3MapObjectRecord> visible = new(records.Count);
            foreach (C3MapObjectRecord record in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.IsNullOrEmpty(record.BaseName) && record.TryGetKind(out _))
                {
                    visible.Add(record);
                }

                if (budget != null)
                {
                    await budget.YieldIfExceededAsync(cancellationToken);
                }
            }

            // Prepares into the shared set when given; it outlives a failure here.
            C3ObjectRenderResources resources = sharedResources ?? (resourceSource != null
                ? new C3ObjectRenderResources(resourceSource)
                : budget == null
                    ? new C3ObjectRenderResources(process, gameRoot, shader, C3PlayerColors.All(process, catalog.Assets.Addons), catalog.Assets)
                    : await C3ObjectRenderResources.CreateAsync(
                        process,
                        gameRoot,
                        shader,
                        C3PlayerColors.All(process, catalog.Assets.Addons),
                        budget,
                        cancellationToken, catalog.Assets));
            try
            {
                Dictionary<string, C3ResolvedObject> definitions = new(
                    StringComparer.OrdinalIgnoreCase);
                Dictionary<string, int> definitionIndices = new(
                    StringComparer.OrdinalIgnoreCase);
                Dictionary<string, PreparedObject> prepared = new(
                    StringComparer.OrdinalIgnoreCase);
                Dictionary<string, string> failures = new(
                    StringComparer.OrdinalIgnoreCase);
                Dictionary<string, int> playerIndices = new(StringComparer.OrdinalIgnoreCase);
                Dictionary<string, C3UnitMotionDefinition> unitMotions = new(StringComparer.Ordinal);
                List<ObjectInstance> objects = new(visible.Count);

                if (budget != null)
                {
                    using (C3LoadProfiler.Measure(budget.Progress, "preload/actor plan"))
                    {
                        await Task.Run(() =>
                        {
                            foreach (C3MapObjectRecord record in visible)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                record.TryGetKind(out C3MapObjectKind kind);
                                C3ObjectSeason recordSeason = SeasonOf(record);
                                string key = $"{record.RaceName}/{record.BaseName}|{record.VisualMeshNameOverride(visualResolver.Scenery) ?? string.Empty}|{record.VisualMaterialNameOverride(visualResolver.Scenery) ?? string.Empty}|{recordSeason}";
                                if (definitions.ContainsKey(key) || failures.ContainsKey(key)) continue;
                                try
                                {
                                    var definition = visualResolver.Resolve(kind, record.BaseName, recordSeason,
                                        record.VisualMeshNameOverride(visualResolver.Scenery), record.VisualMaterialNameOverride(visualResolver.Scenery), budget.Progress);
                                    definitionIndices.Add(key, definitions.Count);
                                    definitions.Add(key, definition);
                                    if (kind == C3MapObjectKind.Unit && record.IsPlayable && !unitMotions.ContainsKey(record.BaseName))
                                        unitMotions.Add(record.BaseName, catalog.ResolveUnitMotion(record.BaseName));
                                }
                                catch (Exception exception) when (exception is IOException || exception is InvalidDataException || exception is NotSupportedException || exception is OverflowException)
                                {
                                    failures.Add(key, exception.Message);
                                }
                            }
                        }, cancellationToken);
                    }
                    foreach (C3ResolvedObject definition in definitions.Values)
                    foreach (C3ResolvedObjectPart part in definition.Parts)
                    {
                        resources.Prefetch(part, cancellationToken, budget.Progress);
                        await budget.YieldIfExceededAsync(cancellationToken);
                    }
                }

                foreach (C3MapObjectRecord record in visible)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    record.TryGetKind(out C3MapObjectKind kind);
                    int playerIndex = GetPlayerIndex(
                        playerIndices,
                        playerIndexOverrides,
                        record.PlayerName);
                    C3ObjectSeason recordSeason = SeasonOf(record);
                    string definitionKey = $"{record.RaceName}/{record.BaseName}|" +
                        $"{record.VisualMeshNameOverride(visualResolver.Scenery) ?? string.Empty}|" +
                        (record.VisualMaterialNameOverride(visualResolver.Scenery) ?? string.Empty) + "|" + recordSeason;
                    string preparedKey = $"{definitionKey}|{playerIndex}";
                    C3UnitMotionDefinition unitMotion = default;
                    // Once per unit type: an awaited task resumes a frame
                    // later, so one per unit made a capped load frame-bound.
                    if (kind == C3MapObjectKind.Unit && record.IsPlayable &&
                        !unitMotions.TryGetValue(record.BaseName, out unitMotion))
                    {
                        unitMotion = budget == null
                            ? catalog.ResolveUnitMotion(record.BaseName)
                            : await Task.Run(
                                () => catalog.ResolveUnitMotion(record.BaseName),
                                cancellationToken);
                        unitMotions.Add(record.BaseName, unitMotion);
                        if (budget != null)
                        {
                            await budget.YieldIfExceededAsync(
                                cancellationToken);
                        }
                    }
                    if (!prepared.TryGetValue(preparedKey, out PreparedObject visual) &&
                        !failures.ContainsKey(definitionKey))
                    {
                        try
                        {
                            if (!definitions.TryGetValue(
                                    definitionKey,
                                    out C3ResolvedObject definition))
                            {
                                definition = budget == null
                                    ? visualResolver.Resolve(
                                        kind,
                                        record.BaseName,
                                        recordSeason,
                                        record.VisualMeshNameOverride(visualResolver.Scenery),
                                        record.VisualMaterialNameOverride(visualResolver.Scenery))
                                    : await visualResolver.ResolveAsync(
                                        kind,
                                        record.BaseName,
                                        recordSeason,
                                        record.VisualMeshNameOverride(visualResolver.Scenery),
                                        record.VisualMaterialNameOverride(visualResolver.Scenery),
                                        cancellationToken,
                                        budget.Progress);
                                definitionIndices.Add(definitionKey, definitions.Count);
                                definitions.Add(definitionKey, definition);
                            }

                            List<PreparedPart> parts = new(definition.Parts.Count);
                            foreach (C3ResolvedObjectPart part in definition.Parts)
                            {
                                C3ObjectRenderAsset renderAsset;
                                try
                                {
                                    renderAsset = budget == null
                                        ? resources.Resolve(part, playerIndex)
                                        : await resources.ResolveAsync(
                                            part,
                                            playerIndex,
                                            budget,
                                            cancellationToken,
                                            sharedSet);
                                }
                                catch (Exception exception) when (
                                    !part.IsMain && (
                                        exception is IOException ||
                                        exception is InvalidDataException ||
                                        exception is NotSupportedException ||
                                        exception is OverflowException))
                                {
                                    // Only a broken main model replaces the object.
                                    Debug.LogWarning(
                                        $"Cossacks object {definitionKey} skips child model " +
                                        $"{part.Model.Path.Value}: {exception.Message}");
                                    continue;
                                }

                                if (budget != null)
                                {
                                    await budget.YieldIfExceededAsync(
                                        cancellationToken);
                                }

                                parts.Add(new PreparedPart(
                                    renderAsset,
                                    part.IsMain,
                                    part.GatheringToolVariant,
                                    part.ChildName));
                            }

                            visual = new PreparedObject(
                                definitionIndices[definitionKey],
                                definition.Basis,
                                definition.Collision,
                                parts.ToArray());
                            prepared.Add(preparedKey, visual);
                        }
                        catch (Exception exception) when (
                            exception is IOException ||
                            exception is InvalidDataException ||
                            exception is NotSupportedException ||
                            exception is OverflowException)
                        {
                            failures[definitionKey] = exception.Message;
                        }
                    }

                    if (failures.ContainsKey(definitionKey))
                    {
                        Matrix4x4 rootMatrix = RootMatrix(
                            parentLocalToWorld,
                            ToUnityPosition(record.Position),
                            yaw: 0f);
                        if (kind == C3MapObjectKind.Environment)
                        {
                            objects.Add(new ObjectInstance(
                                record,
                                kind,
                                playerIndex,
                                definitionIndex: -1,
                                unitMotion,
                                default,
                                rootMatrix,
                                Matrix4x4.identity,
                                Vector3.one,
                                Array.Empty<PartInstance>()));
                        }
                        else
                        {
                            Matrix4x4 fallbackMatrix = FallbackMatrix(
                                parentLocalToWorld,
                                record,
                                kind);
                            objects.Add(new ObjectInstance(
                                record,
                                kind,
                                playerIndex,
                                definitionIndex: -1,
                                unitMotion,
                                default,
                                rootMatrix,
                                Matrix4x4.identity,
                                Vector3.one,
                                new[]
                                {
                                    new PartInstance(
                                        resources.Fallback(),
                                        rootMatrix.inverse * fallbackMatrix,
                                        isMain: true)
                                }));
                        }
                    }
                    else
                    {
                        Matrix4x4 objectMatrix = ObjectMatrix(
                            parentLocalToWorld,
                            record,
                            kind,
                            visual,
                            out Matrix4x4 rootMatrix);
                        Matrix4x4 objectLocalMatrix = rootMatrix.inverse * objectMatrix;
                        Vector3 selectionScale = record.HasSerializedTransform
                            ? record.Scale
                            : visual.Basis.Scale;
                        PartInstance[] parts = new PartInstance[visual.Parts.Length];
                        bool gate = catalog.TryGetGateDoor(record.BaseName, out string doorName, out float doorRoll);
                        for (int index = 0; index < parts.Length; index++)
                        {
                            PreparedPart part = visual.Parts[index];
                            // A gun's wheel children sit where its initial state puts
                            // them in the parent's model space instead of its origin.
                            bool wheel = catalog.TryGetWheel(record.BaseName, part.ChildName,
                                out Vector3 wheelOffset, out float wheelRadius);
                            bool door = gate && part.ChildName.Equals(doorName, StringComparison.OrdinalIgnoreCase);
                            Matrix4x4 partMatrix = objectLocalMatrix;
                            if (wheel)
                            {
                                partMatrix = objectLocalMatrix * Matrix4x4.Translate(wheelOffset);
                            }
                            else if (catalog.Ships.TryGetFlagOffset(record.BaseName, part.ChildName,
                                         Occurrence(visual.Parts, index), out Vector3 flagOffset))
                            {
                                partMatrix = objectLocalMatrix * Matrix4x4.Translate(flagOffset);
                            }
                            else if (door)
                            {
                                // The door keeps the gate's position and scale
                                // but has its own roll.
                                partMatrix = rootMatrix.inverse * parentLocalToWorld * C3ObjectTransform.ModelToWorld(
                                    ToUnityPosition(record.Position), selectionScale,
                                    C3ObjectTransform.RollOrientation(-doorRoll));
                            }

                            parts[index] = new PartInstance(
                                part.Asset,
                                partMatrix,
                                part.IsMain,
                                part.GatheringToolVariant,
                                wheel ? wheelRadius : 0f,
                                door || catalog.Ships.IsLadder(record.BaseName, part.ChildName));
                        }

                        objects.Add(new ObjectInstance(
                            record,
                            kind,
                            playerIndex,
                            visual.DefinitionIndex,
                            unitMotion,
                            visual.Collision,
                            rootMatrix,
                            objectLocalMatrix,
                            selectionScale,
                            parts));
                    }

                    if (budget != null)
                    {
                        await budget.YieldIfExceededAsync(cancellationToken);
                    }
                }

                foreach ((string asset, string error) in FirstFailures(failures, 20))
                {
                    Debug.LogWarning($"Cossacks object {asset} uses a fallback model: {error}");
                }

                resources.MarkGenerated();
                return new PreparedMapObjects(resources, objects);
            }
            catch
            {
                if (resources != sharedResources) resources.Destroy();
                throw;
            }
        }

        // How many parts before this one share its child's name.
        private static int Occurrence(PreparedPart[] parts, int index)
        {
            int count = 0;
            for (int before = 0; before < index; before++)
                if (string.Equals(parts[before].ChildName, parts[index].ChildName, StringComparison.OrdinalIgnoreCase)) count++;
            return count;
        }

        private static Matrix4x4 ObjectMatrix(
            Matrix4x4 parentLocalToWorld,
            C3MapObjectRecord record,
            C3MapObjectKind kind,
            PreparedObject visual,
            out Matrix4x4 rootMatrix)
        {
            Vector3 scale = record.HasSerializedTransform
                ? record.Scale
                : visual.Basis.Scale;
            Vector2 orientation;
            C3MapObjectEulerTransform? eulerTransform = record.EulerTransform;
            if (eulerTransform.HasValue)
            {
                orientation = EulerRollOrientation(eulerTransform.Value.Roll);
            }
            else if (record.HasSerializedTransform)
            {
                orientation = record.Orientation;
            }
            else
            {
                orientation = visual.Basis.Orientation;
            }

            Vector3 position = ToUnityPosition(record.Position);
            float yaw = -Mathf.Atan2(orientation.x, orientation.y) * Mathf.Rad2Deg;
            rootMatrix = RootMatrix(parentLocalToWorld, position, yaw);
            Matrix4x4 local;
            if (kind == C3MapObjectKind.Unit)
            {
                Matrix4x4 root = Matrix4x4.TRS(
                    position,
                    Quaternion.AngleAxis(yaw, Vector3.up),
                    Vector3.one);
                if (eulerTransform.HasValue)
                {
                    local = root * C3ObjectTransform.ModelToWorld(
                        Vector3.zero,
                        Vector3.one,
                        Vector2.up);
                    local *= EulerTiltRotation(eulerTransform.Value);
                    local *= Matrix4x4.Scale(scale);
                }
                else
                {
                    local = root * C3ObjectTransform.ModelToWorld(
                        Vector3.zero,
                        scale,
                        Vector2.up);
                }
            }
            else if (eulerTransform.HasValue)
            {
                local = C3ObjectTransform.ModelToWorld(
                    position,
                    Vector3.one,
                    Vector2.up) *
                    EulerRotation(eulerTransform.Value) *
                    Matrix4x4.Scale(scale);
            }
            else
            {
                local = C3ObjectTransform.ModelToWorld(position, scale, orientation);
            }

            return parentLocalToWorld * local;
        }

        private static Vector2 EulerRollOrientation(float roll)
        {
            float radians = roll * Mathf.Deg2Rad;
            return new Vector2(
                Mathf.Sin(radians),
                Mathf.Cos(radians));
        }

        private static Matrix4x4 EulerRotation(C3MapObjectEulerTransform euler)
        {
            // The original generator's object basis is local X/Y/Z = left/up/
            // direction. C3's Pitch/Turn/Roll values are applied in that
            // local basis; Roll therefore remains the horizontal C3 angle,
            // rather than Unity's world-forward Z angle.
            return Matrix4x4.Rotate(
                    Quaternion.AngleAxis(euler.Pitch, Vector3.right)) *
                Matrix4x4.Rotate(
                    Quaternion.AngleAxis(euler.Turn, Vector3.up)) *
                Matrix4x4.Rotate(
                    Quaternion.AngleAxis(euler.Roll, Vector3.forward));
        }

        private static Matrix4x4 EulerTiltRotation(C3MapObjectEulerTransform euler)
        {
            return Matrix4x4.Rotate(
                    Quaternion.AngleAxis(euler.Pitch, Vector3.right)) *
                Matrix4x4.Rotate(
                    Quaternion.AngleAxis(euler.Turn, Vector3.up));
        }

        private static Matrix4x4 RootMatrix(
            Matrix4x4 parentLocalToWorld,
            Vector3 localPosition,
            float yaw)
        {
            return parentLocalToWorld * Matrix4x4.TRS(
                localPosition,
                Quaternion.AngleAxis(yaw, Vector3.up),
                Vector3.one);
        }

        private static Matrix4x4 FallbackMatrix(
            Matrix4x4 parentLocalToWorld,
            C3MapObjectRecord record,
            C3MapObjectKind kind)
        {
            Vector3 scale = kind switch
            {
                C3MapObjectKind.Unit => new Vector3(0.55f, 1.1f, 0.55f),
                C3MapObjectKind.Building => new Vector3(2.5f, 2f, 2.5f),
                C3MapObjectKind.Environment => new Vector3(0.45f, 0.9f, 0.45f),
                C3MapObjectKind.Miscellaneous => new Vector3(0.8f, 0.8f, 0.8f),
                _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
            };
            return parentLocalToWorld * Matrix4x4.TRS(
                ToUnityPosition(record.Position),
                Quaternion.identity,
                scale);
        }

        internal static Vector3 ToUnityPosition(Vector3 position)
        {
            // C3 stores the right-handed world position used by the original's renderer.
            return new Vector3(position.x, position.y, -position.z);
        }

        private static int GetPlayerIndex(
            IDictionary<string, int> playerIndices,
            IReadOnlyDictionary<string, int>? playerIndexOverrides,
            string playerName)
        {
            if (playerIndices.TryGetValue(playerName, out int existing))
            {
                return existing;
            }

            int index;
            if (playerIndexOverrides != null &&
                playerIndexOverrides.TryGetValue(playerName, out int overridden))
            {
                index = overridden;
            }
            else if (playerName.StartsWith("player", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(playerName[6..], out int serializedIndex) &&
                serializedIndex >= 0)
            {
                index = serializedIndex;
            }
            else
            {
                index = playerIndices.Count;
            }

            playerIndices.Add(playerName, index);
            return index;
        }

        private static IEnumerable<KeyValuePair<string, string>> FirstFailures(
            IReadOnlyDictionary<string, string> failures,
            int count)
        {
            int index = 0;
            foreach (KeyValuePair<string, string> failure in failures)
            {
                if (index == count)
                {
                    yield break;
                }

                yield return failure;
                index++;
            }
        }

        internal sealed class PreparedMapObjects
        {
            public PreparedMapObjects(
                C3ObjectRenderResources resources,
                List<ObjectInstance> objects)
            {
                Resources = resources;
                Objects = objects;
            }

            public C3ObjectRenderResources Resources { get; }
            public List<ObjectInstance> Objects { get; }
        }

        private readonly struct PreparedObject
        {
            public PreparedObject(
                int definitionIndex,
                C3ObjectBasis basis,
                C3ObjectCollisionDefinition collision,
                PreparedPart[] parts)
            {
                DefinitionIndex = definitionIndex;
                Basis = basis;
                Collision = collision;
                Parts = parts;
            }

            public int DefinitionIndex { get; }
            public C3ObjectBasis Basis { get; }
            public C3ObjectCollisionDefinition Collision { get; }
            public PreparedPart[] Parts { get; }
        }

        private readonly struct PreparedPart
        {
            public PreparedPart(
                C3ObjectRenderAsset asset,
                bool isMain,
                C3GatheringToolVariant gatheringToolVariant,
                string childName)
            {
                Asset = asset;
                IsMain = isMain;
                GatheringToolVariant = gatheringToolVariant;
                ChildName = childName;
            }

            public C3ObjectRenderAsset Asset { get; }
            public bool IsMain { get; }
            public C3GatheringToolVariant GatheringToolVariant { get; }
            public string ChildName { get; }
        }

        internal readonly struct ObjectInstance
        {
            public ObjectInstance(
                C3MapObjectRecord record,
                C3MapObjectKind kind,
                int playerIndex,
                int definitionIndex,
                C3UnitMotionDefinition unitMotion,
                C3ObjectCollisionDefinition collision,
                Matrix4x4 rootMatrix,
                Matrix4x4 selectionLocalMatrix,
                Vector3 selectionScale,
                PartInstance[] parts)
            {
                Record = record;
                Kind = kind;
                PlayerIndex = playerIndex;
                DefinitionIndex = definitionIndex;
                UnitMotion = unitMotion;
                Collision = collision;
                RootMatrix = rootMatrix;
                SelectionLocalMatrix = selectionLocalMatrix;
                SelectionScale = selectionScale;
                Parts = parts;
            }

            public C3MapObjectRecord Record { get; }
            public C3MapObjectKind Kind { get; }
            public int PlayerIndex { get; }
            public int DefinitionIndex { get; }
            public C3UnitMotionDefinition UnitMotion { get; }
            public C3ObjectCollisionDefinition Collision { get; }
            public Matrix4x4 RootMatrix { get; }
            public Matrix4x4 SelectionLocalMatrix { get; }
            public Vector3 SelectionScale { get; }
            public PartInstance[] Parts { get; }
        }

        internal readonly struct PartInstance
        {
            public PartInstance(
                C3ObjectRenderAsset asset,
                Matrix4x4 localMatrix,
                bool isMain,
                C3GatheringToolVariant gatheringToolVariant =
                    C3GatheringToolVariant.None,
                float wheelRadius = 0f,
                bool opening = false)
            {
                Asset = asset;
                LocalMatrix = localMatrix;
                IsMain = isMain;
                GatheringToolVariant = gatheringToolVariant;
                WheelRadius = wheelRadius;
                Opening = opening;
                LoopsIndependently = !isMain && gatheringToolVariant == C3GatheringToolVariant.None && !opening;
                if (LoopsIndependently)
                {
                    C3ObjectAnimationClip idle = asset.Animations.Default;
                    C3ObjectAnimationClip movement = asset.Animations.Movement;
                    LoopsIndependently = movement.StartFrame == idle.StartFrame && movement.FrameCount == idle.FrameCount;
                    foreach (C3NamedObjectAnimationClip clip in asset.Animations.Clips)
                        if (clip.Clip.StartFrame != idle.StartFrame || clip.Clip.FrameCount != idle.FrameCount)
                        {
                            LoopsIndependently = false;
                            break;
                        }
                }
            }

            public C3ObjectRenderAsset Asset { get; }
            public Matrix4x4 LocalMatrix { get; }
            public bool IsMain { get; }
            public C3GatheringToolVariant GatheringToolVariant { get; }
            // Non-zero for the original's rolling wheel; rolls about model X.
            public float WheelRadius { get; }
            // A gate's door or a ferry's ladder, animated by whether its root
            // is open: the gate open, the ferry moored.
            public bool Opening { get; }
            // A child with only its default clip has no activity animations
            // to inherit from its parent, even when its frame table matches.
            public bool LoopsIndependently { get; }
        }
    }

}
