// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using C3Gameplay;
using C3Navigation;
using C3Objects;
using C3Rendering;
using C3Runtime;
using Unity.Mathematics;
using UnityEngine;

namespace C3World
{
    internal static class C3CanonicalWorldImport
    {
        internal const string NeutralParticipantName = "neutral";
        private const float CollisionCellSize = 0.5f;

        internal static WorldEnvironmentBlueprint ImportEnvironment(
            C3MapEnvironment source)
        {
            C3MapDateTime sourceClock = source.DateTime;
            return new WorldEnvironmentBlueprint(
                sourceClock.ToDateTime(),
                sourceClock.Enabled,
                sourceClock.IntervalFactor,
                ImportOrbit(source.Core.Sun),
                ImportOrbit(source.Core.Moon));
        }

        private static CelestialOrbitBlueprint ImportOrbit(
            C3MapCelestialOrbit source)
        {
            return new CelestialOrbitBlueprint(
                checked((byte)source.SunriseHour),
                checked((byte)source.DawnHour),
                source.Radius,
                source.ZOffset,
                source.Angle);
        }

        internal static ImportedGenesis ImportGenesis(
            IReadOnlyList<C3MapObjectRecord> sourceObjects,
            C3ObjectCatalog objectCatalog,
            C3NationUnitCatalog gameplayCatalog,
            C3ConstructionCatalog constructionCatalog,
            C3RuleCatalog rules,
            CancellationToken cancellationToken,
            IReadOnlyDictionary<int, WorldSquadMembership>? squadMembership = null,
            IReadOnlyList<WorldParticipant>? declaredParticipants = null,
            WorldParticipant? reservedFirstParticipant = null,
            IReadOnlyDictionary<int, int>? hosts = null)
        {
            Dictionary<string, string> playerCountries =
                declaredParticipants == null
                    ? C3MapGameplayDefinitionAdapter.InferPlayerCountries(
                        sourceObjects,
                        gameplayCatalog)
                    : new Dictionary<string, string>(
                        StringComparer.OrdinalIgnoreCase);
            List<ImportedObject> objects = new(sourceObjects.Count);
            SortedSet<DefinitionKey> definitionKeys = new(
                DefinitionKeyComparer.Instance);
            SortedSet<ContentKey> contentKeys = new(
                ContentKeyComparer.Instance);
            Dictionary<int, DefinitionKey> definitionsBySerializedIndex = new();
            Dictionary<int, PlayerSlotId> ownersBySerializedIndex = new();
            Dictionary<int, WorldUnitLocomotion> locomotionBySerializedIndex =
                new();
            Dictionary<int, WorldUnitCollision> collisionBySerializedIndex =
                new();
            Dictionary<int, WorldUnitTraversal> traversalBySerializedIndex =
                new();
            Dictionary<int, WorldNavigationObstacle>
                obstaclesBySerializedIndex = new();
            HashSet<int> openGates = new();
            Dictionary<int, int> hitPointsBySerializedIndex = new();
            Dictionary<string, WorldNavigationObstacle?> obstaclesByObjectName =
                new(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, PlayerSlotId> slotsBySourceName = new(
                StringComparer.OrdinalIgnoreCase);
            List<WorldParticipant> participants = new();
            // Match setups declare every player up front, including players
            // whose nation has no starting units for the chosen start option.
            foreach (WorldParticipant participant in
                     declaredParticipants ?? Array.Empty<WorldParticipant>())
            {
                slotsBySourceName.Add(participant.DisplayName, participant.SlotId);
                playerCountries.Add(participant.DisplayName, participant.CountrySid);
                participants.Add(participant);
            }
            if (declaredParticipants == null && reservedFirstParticipant != null)
            {
                slotsBySourceName.Add(reservedFirstParticipant.DisplayName, reservedFirstParticipant.SlotId);
                if (!playerCountries.ContainsKey(reservedFirstParticipant.DisplayName))
                    playerCountries.Add(reservedFirstParticipant.DisplayName, reservedFirstParticipant.CountrySid);
                participants.Add(reservedFirstParticipant);
            }

            foreach (C3ConstructionDefinition definition in
                     constructionCatalog.Definitions)
            {
                definitionKeys.Add(definition.DefinitionKey);
                contentKeys.Add(definition.ContentKey);
                // Walls are laid and converted to gates as piece objects.
                if (definition.Wall != null)
                    foreach (C3WallPieceDefinition piece in definition.Wall.Pieces)
                        contentKeys.Add(piece.ContentKey);
            }
            // Units can be created after the map is imported. Give every
            // exported gameplay definition stable IDs up front so a producer
            // never needs an object catalog or a client-side lookup at spawn.
            for (int definitionIndex = 0;
                 definitionIndex < gameplayCatalog.Count;
                 definitionIndex++)
            {
                C3NationUnit definition = gameplayCatalog.DefinitionAt(
                    definitionIndex);
                definitionKeys.Add(DefinitionKeyFor(definition.Id));
                contentKeys.Add(new ContentKey(
                    $"c3.object:{definition.Id.NationSid}/{definition.Id.ObjectSid}"));
            }
            contentKeys.Add(constructionCatalog.Scenery.FieldContent);
            // The balloon an academy launches (C3BalloonLaunch).
            contentKeys.Add(new ContentKey(rules.Balloon.Content));

            foreach (C3MapObjectRecord source in sourceObjects)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(source.BaseName) ||
                    !source.TryGetKind(out C3MapObjectKind sourceKind))
                {
                    continue;
                }

                if (!IsPersistentMapObject(source, sourceKind))
                {
                    continue;
                }

                ContentKey contentKey = ContentKeyFor(source);
                contentKeys.Add(contentKey);
                C3ResourceKind? surfaceResourceKind = null;
                bool isResource = sourceKind == C3MapObjectKind.Environment &&
                    IsSceneryResource(objectCatalog, source.BaseName, out surfaceResourceKind);
                objects.Add(new ImportedObject(
                    source,
                    sourceKind,
                    contentKey,
                    isResource,
                    surfaceResourceKind));
                if (sourceKind != C3MapObjectKind.Unit &&
                    sourceKind != C3MapObjectKind.Building)
                {
                    continue;
                }

                string? objectCountry = source.CountrySid;
                if (objectCountry == null && !string.IsNullOrWhiteSpace(source.PlayerName))
                    playerCountries.TryGetValue(source.PlayerName, out objectCountry);
                if (!C3MapGameplayDefinitionAdapter.TryRuntimeDefinition(
                        sourceKind,
                        source.BaseName,
                        objectCountry,
                        gameplayCatalog,
                        out _,
                        out _,
                        out C3NationUnit? gameplayDefinition))
                {
                    if (objectCatalog.IsGameplayStateInactive(
                            sourceKind,
                            source.BaseName))
                    {
                        continue;
                    }

                    throw new InvalidDataException(
                        $"No canonical gameplay definition exists for active " +
                        $"{source.RaceName}/{source.BaseName} at object " +
                        $"{source.SerializedIndex}.");
                }

                DefinitionKey definitionKey = DefinitionKeyFor(
                    gameplayDefinition.Id);
                definitionKeys.Add(definitionKey);
                definitionsBySerializedIndex.Add(
                    source.SerializedIndex,
                    definitionKey);
                // A map saves every object's hit points, at its owner's
                // researched maximum when whole: only fewer than the base
                // maximum are damage the object starts with. A building
                // site's follow its progress instead.
                bool site = sourceKind == C3MapObjectKind.Building && source.BuildProgress < 1f;
                if (source.HitPoints > 0 && !site &&
                    source.HitPoints < gameplayDefinition.Definition.MaxHitPoints)
                    hitPointsBySerializedIndex.Add(source.SerializedIndex, source.HitPoints);
                // A unit a map marks unplayable still moves: a mission makes it
                // playable or orders it itself.
                if (sourceKind == C3MapObjectKind.Unit &&
                    TryTraversal(gameplayDefinition, out WorldUnitTraversal traversal))
                {
                    C3UnitMotionDefinition motion =
                        objectCatalog.ResolveUnitMotion(source.BaseName);
                    C3ObjectCollisionBodyDefinition collision =
                        objectCatalog.ResolveUnitCollision(source.BaseName);
                    locomotionBySerializedIndex.Add(
                        source.SerializedIndex,
                        ImportLocomotion(motion));
                    collisionBySerializedIndex.Add(
                        source.SerializedIndex,
                        ImportCollision(collision));
                    traversalBySerializedIndex.Add(
                        source.SerializedIndex,
                        traversal);
                }
                else if (sourceKind == C3MapObjectKind.Building)
                {
                    bool gate = constructionCatalog.TryGetWallPiece(
                        source.BaseName, out C3WallPieceDefinition? piece) && piece.IsGate;
                    bool open = gate && source.GateOpen;
                    if (open) openGates.Add(source.SerializedIndex);
                    string obstacleKey = open ? source.BaseName + ":open" : source.BaseName;
                    if (!obstaclesByObjectName.TryGetValue(
                            obstacleKey,
                            out WorldNavigationObstacle? obstacle))
                    {
                        C3ObjectCollisionMaskDefinition mask =
                            objectCatalog.ResolveBuildingNavigationMask(
                                source.BaseName);
                        // A gate's mask holds only its posts; it starts as
                        // the map saved it, closed with its door drawn
                        // over them or open.
                        IReadOnlyList<int2>? gateCells = gate
                            ? open ? piece!.OpenFootprint : piece!.Footprint
                            : null;
                        obstacle = gateCells == null
                            ? mask.IsValid ? ImportNavigationObstacle(mask) : null
                            : gateCells.Count == 0
                                ? null
                                : new WorldNavigationObstacle(piece!.Priority, CollisionCellSize,
                                    new List<int2>(gateCells).ToArray());
                        obstaclesByObjectName.Add(obstacleKey, obstacle);
                    }

                    if (obstacle != null)
                    {
                        obstaclesBySerializedIndex.Add(
                            source.SerializedIndex,
                            obstacle);
                    }
                }

                string participantName = ParticipantName(source.PlayerName);
                if (!slotsBySourceName.TryGetValue(
                        participantName,
                        out PlayerSlotId slotId))
                {
                    if (declaredParticipants != null)
                    {
                        throw new InvalidDataException(
                            $"Object {source.SerializedIndex} belongs to " +
                            $"undeclared player '{participantName}'.");
                    }

                    slotId = new PlayerSlotId(
                        checked((uint)participants.Count + 1));
                    slotsBySourceName.Add(participantName, slotId);
                    string countrySid = playerCountries.TryGetValue(
                        source.PlayerName,
                        out string? inferredCountry)
                        ? inferredCountry
                        : gameplayDefinition.Id.NationSid.ToString();
                    participants.Add(new WorldParticipant(
                        slotId,
                        participantName,
                        countrySid,
                        team: 0,
                        Color(participantName, slotId)));
                }

                ownersBySerializedIndex.Add(source.SerializedIndex, slotId);
            }

            NamedIdCatalog catalog = new(
                Copy(definitionKeys),
                Copy(contentKeys));
            WorldEntityIdAllocator entityIds = new(new WorldEntityId(1));
            List<GenesisEntityDeclaration> entities = new(objects.Count);
            Dictionary<int, WorldEntityId> entitiesBySerializedIndex = new(objects.Count);
            Dictionary<int, WorldEntityId> entitiesByUid = new();
            foreach (ImportedObject imported in objects)
            {
                WorldEntityId entityId = entityIds.Allocate();
                entitiesBySerializedIndex[imported.Source.SerializedIndex] = entityId;
                if (imported.Source.ImportedUid != 0 && definitionsBySerializedIndex.ContainsKey(imported.Source.SerializedIndex))
                    entitiesByUid.TryAdd(imported.Source.ImportedUid, entityId);
            }

            foreach (ImportedObject imported in objects)
            {
                cancellationToken.ThrowIfCancellationRequested();
                C3MapObjectRecord source = imported.Source;
                WorldEntityId entityId = entitiesBySerializedIndex[source.SerializedIndex];
                ContentId contentId = catalog.Resolve(imported.ContentKey);
                WorldPose pose = ImportPose(source);
                if (definitionsBySerializedIndex.TryGetValue(
                        source.SerializedIndex,
                        out DefinitionKey definitionKey))
                {
                    DefinitionId definitionId = catalog.Resolve(definitionKey);
                    PlayerSlotId owner =
                        ownersBySerializedIndex[source.SerializedIndex];
                    entities.Add(imported.Kind switch
                    {
                        C3MapObjectKind.Unit => new UnitGenesisEntity(
                            entityId,
                            contentId,
                            pose,
                            owner,
                            definitionId,
                            // A unit inside a ferry or a mine is saved
                            // unplayable only while it is inside: it comes
                            // out playable.
                            source.IsPlayable || Host(source).Value != 0,
                            traversalBySerializedIndex.GetValueOrDefault(
                                source.SerializedIndex),
                            locomotionBySerializedIndex.GetValueOrDefault(
                                source.SerializedIndex),
                            collisionBySerializedIndex.GetValueOrDefault(
                                source.SerializedIndex),
                            squadMembership?.GetValueOrDefault(source.ImportedUid) ?? default,
                            hitPointsBySerializedIndex.GetValueOrDefault(source.SerializedIndex),
                            source.StandGround,
                            source.UpgradeLevel,
                            Host(source)),
                        C3MapObjectKind.Building => new BuildingGenesisEntity(
                            entityId,
                            contentId,
                            pose,
                            owner,
                            definitionId,
                            source.IsPlayable,
                            obstaclesBySerializedIndex.GetValueOrDefault(
                                source.SerializedIndex),
                            openGates.Contains(source.SerializedIndex),
                            hitPointsBySerializedIndex.GetValueOrDefault(source.SerializedIndex),
                            source.BuildProgress,
                            source.UpgradeLevel),
                        _ => throw new InvalidDataException(
                            "A scenery object has a gameplay definition.")
                    });
                }
                else
                {
                    entities.Add(new SceneryGenesisEntity(
                        entityId,
                        contentId,
                        ImportKind(imported.Kind),
                        pose,
                        imported.IsResource,
                        imported.SurfaceResourceKind,
                        imported.SurfaceResourceKind == C3ResourceKind.Wood ? source.FelledStumpVariant(objectCatalog.Scenery) : (byte)0));
                }
            }

            // A unit the map saved inside a ferry or mine starts there; one whose
            // host was left out stands where it was saved.
            WorldEntityId Host(C3MapObjectRecord unit) =>
                unit.ImportedUid != 0 && hosts != null && hosts.TryGetValue(unit.ImportedUid, out int host) &&
                entitiesByUid.TryGetValue(host, out WorldEntityId hostId)
                    ? hostId
                    : default;

            return new ImportedGenesis(
                catalog,
                participants,
                entities,
                entityIds.Next,
                entitiesBySerializedIndex);
        }

        // Wood and stone are surface resources; the catalog's resources
        // category names the rest (deposits among them).
        internal static bool IsSceneryResource(C3ObjectCatalog objects, string sid, out C3ResourceKind? surface)
        {
            surface = objects.TryGetEnvironmentResourceKind(sid, out C3EnvironmentResourceKind kind)
                ? kind switch
                {
                    C3EnvironmentResourceKind.Wood => C3ResourceKind.Wood,
                    C3EnvironmentResourceKind.Stone => C3ResourceKind.Stone,
                    _ => throw new ArgumentOutOfRangeException()
                }
                : null;
            return surface.HasValue || objects.IsEnvironmentResource(sid);
        }

        internal static bool IsPersistentMapObject(
            C3MapObjectRecord source,
            C3MapObjectKind sourceKind)
        {
            // The original's maps may serialize runtime pool prototypes. The
            // move arrow is created on demand, plays once, and returns to its
            // pool; it is not persistent map scenery. Peace-time border
            // markers a map saved during peace still holds come from the
            // territory instead (C3PeaceBorderSystem).
            return sourceKind != C3MapObjectKind.Miscellaneous ||
                !(string.Equals(source.BaseName, "movearrow", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(source.BaseName, "ptborder", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(source.BaseName, "ptborderwater", StringComparison.OrdinalIgnoreCase));
        }

        private static bool TryTraversal(
            C3NationUnit definition,
            out WorldUnitTraversal traversal)
        {
            traversal = default;
            if (!definition.Definition.MovementEnabled ||
                definition.Definition.MovementClassification !=
                C3GameplayMovementClassification.Mover)
            {
                return false;
            }

            switch (definition.Definition.Medium)
            {
                case C3ObjectMedium.Land:
                    traversal = WorldUnitTraversal.Land;
                    return true;
                case C3ObjectMedium.Water:
                    traversal = WorldUnitTraversal.Water;
                    return true;
                default:
                    return false;
            }
        }

        internal static WorldUnitLocomotion ImportLocomotion(
            C3UnitMotionDefinition source)
        {
            if (!source.IsValid)
            {
                throw new InvalidDataException(
                    "A movable unit has no valid locomotion definition.");
            }

            return new WorldUnitLocomotion(
                source.MoveDistancePerStep,
                source.MoveStepIntervalMilliseconds,
                source.TurnRadiansPerStep,
                source.TurnStepIntervalMilliseconds,
                source.ArrivalDistance,
                source.DirectionSnapCosineThreshold);
        }

        internal static WorldUnitCollision ImportCollision(
            C3ObjectCollisionBodyDefinition source)
        {
            if (!source.IsValid)
            {
                throw new InvalidDataException(
                    "A movable unit has no valid collision definition.");
            }

            return new WorldUnitCollision(
                source.Movable,
                source.Mass,
                source.BroadphaseRadius,
                source.Radius,
                source.MaximumSeparationStep,
                source.SeparationEpsilon,
                source.MaximumAvoidDistanceFactor,
                source.AvoidRotationStepRadians,
                source.StuckDirectionCosineThreshold,
                source.RetryDirectionCosineThreshold,
                source.StuckMovementEpsilon,
                source.ExternalPointDistanceEpsilon,
                source.AvoidPointCosineThreshold,
                source.MaximumCollideCounter);
        }

        internal static WorldNavigationObstacle ImportNavigationObstacle(
            C3ObjectCollisionMaskDefinition source)
        {
            if (Mathf.Abs(source.ScaleFactor - 1f) > 0.000001f)
            {
                throw new NotSupportedException(
                    $"Building collision-mask scale {source.ScaleFactor} is " +
                    "not supported.");
            }

            if (source.UsesObjectRotation)
            {
                throw new NotSupportedException(
                    "Object-rotated building collision masks are not supported.");
            }

            return new WorldNavigationObstacle(
                source.Priority,
                CollisionCellSize,
                C3NavigationObstacleStamping.CreateCellOffsets(source.Rows));
        }

        internal static WorldPose ImportPose(C3MapObjectRecord source)
        {
            Vector2 sourceOrientation = source.Orientation;
            float yaw = -math.atan2(
                sourceOrientation.x,
                sourceOrientation.y);
            return new WorldPose(
                new float3(
                    source.Position.x,
                    source.Position.y,
                    -source.Position.z),
                quaternion.RotateY(yaw));
        }

        private static WorldObjectKind ImportKind(C3MapObjectKind source)
        {
            return source switch
            {
                C3MapObjectKind.Unit => WorldObjectKind.Unit,
                C3MapObjectKind.Building => WorldObjectKind.Building,
                C3MapObjectKind.Environment => WorldObjectKind.Environment,
                C3MapObjectKind.Miscellaneous => WorldObjectKind.Miscellaneous,
                _ => throw new InvalidDataException(
                    "The map contains an unknown object kind.")
            };
        }

        private static DefinitionKey DefinitionKeyFor(
            C3NationUnitId source)
        {
            return new DefinitionKey(
                $"c3.country-unit:{source.NationSid}/{source.ObjectSid}");
        }

        private static ContentKey ContentKeyFor(C3MapObjectRecord source)
        {
            return new ContentKey(
                $"c3.object:{source.RaceName.Trim().ToLowerInvariant()}/" +
                source.BaseName.Trim().ToLowerInvariant());
        }

        // The original's map player names keep their player index, which is also the
        // player's colour. Other names fall back to the slot order.
        internal static byte Color(string participantName, PlayerSlotId slot)
        {
            const string prefix = "player";
            return participantName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                byte.TryParse(participantName.AsSpan(prefix.Length),
                    System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out byte index)
                ? index
                : (byte)Math.Min(slot.Value - 1, byte.MaxValue);
        }

        private static string ParticipantName(string source)
        {
            return string.IsNullOrWhiteSpace(source)
                ? NeutralParticipantName
                : source.Trim();
        }

        private static T[] Copy<T>(IEnumerable<T> source)
        {
            List<T> copy = new();
            foreach (T value in source)
            {
                copy.Add(value);
            }

            return copy.ToArray();
        }

        private readonly struct ImportedObject
        {
            public ImportedObject(
                C3MapObjectRecord source,
                C3MapObjectKind kind,
                ContentKey contentKey,
                bool isResource,
                C3ResourceKind? surfaceResourceKind)
            {
                Source = source;
                Kind = kind;
                ContentKey = contentKey;
                IsResource = isResource;
                SurfaceResourceKind = surfaceResourceKind;
            }

            public C3MapObjectRecord Source { get; }
            public C3MapObjectKind Kind { get; }
            public ContentKey ContentKey { get; }
            public bool IsResource { get; }
            public C3ResourceKind? SurfaceResourceKind { get; }
        }

        internal sealed class ImportedGenesis
        {
            public ImportedGenesis(
                NamedIdCatalog catalog,
                IReadOnlyList<WorldParticipant> participants,
                IReadOnlyList<GenesisEntityDeclaration> entities,
                WorldEntityId nextEntityId,
                IReadOnlyDictionary<int, WorldEntityId> entitiesBySerializedIndex)
            {
                Catalog = catalog;
                Participants = participants;
                Entities = entities;
                NextEntityId = nextEntityId;
                EntitiesBySerializedIndex = entitiesBySerializedIndex;
            }

            public NamedIdCatalog Catalog { get; }
            public IReadOnlyList<WorldParticipant> Participants { get; }
            public IReadOnlyList<GenesisEntityDeclaration> Entities { get; }
            public WorldEntityId NextEntityId { get; }
            public IReadOnlyDictionary<int, WorldEntityId> EntitiesBySerializedIndex { get; }
        }

        private sealed class DefinitionKeyComparer : IComparer<DefinitionKey>
        {
            public static readonly DefinitionKeyComparer Instance = new();

            public int Compare(DefinitionKey left, DefinitionKey right) =>
                string.CompareOrdinal(left.Value, right.Value);
        }

        private sealed class ContentKeyComparer : IComparer<ContentKey>
        {
            public static readonly ContentKeyComparer Instance = new();

            public int Compare(ContentKey left, ContentKey right) =>
                string.CompareOrdinal(left.Value, right.Value);
        }
    }
}
