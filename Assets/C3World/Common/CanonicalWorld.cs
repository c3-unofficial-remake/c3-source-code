// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Mathematics;

namespace C3World
{
    public enum WorldNavigationRowDirection : byte
    {
        NegativeZ,
        PositiveZ
    }

    public enum WorldObjectKind : byte
    {
        Unit,
        Building,
        Environment,
        Miscellaneous
    }

    public enum WorldUnitTraversal : byte
    {
        Land,
        Water
    }

    // A terrain cell's season: the generator's season number
    // (0 summer, 1 autumn, 2 winter, 3 spring, 4 desert) plus one; Map is
    // the map's own. Autumn and spring show summer's art unless a terrain
    // package brings theirs.
    public enum C3CellSeason : byte
    {
        Map,
        Summer,
        Autumn,
        Winter,
        Spring,
        Desert
    }

    // A terrain cell: its corners' tiles, its alpha variant and its season,
    // the map's unless painted or generated otherwise.
    public readonly struct WorldTerrainCell
    {
        // Files and the wire keep the season in the variant byte's top bits,
        // which no terrain uses, so maps saved without seasons read as they were.
        private const int SeasonShift = 5;
        private const byte VariantMask = (1 << SeasonShift) - 1;

        public WorldTerrainCell(
            byte material0,
            byte material1,
            byte material2,
            byte material3,
            byte variant,
            C3CellSeason season = C3CellSeason.Map)
        {
            Material0 = material0;
            Material1 = material1;
            Material2 = material2;
            Material3 = material3;
            Variant = (byte)(variant & VariantMask);
            Season = season;
        }

        public byte Material0 { get; }
        public byte Material1 { get; }
        public byte Material2 { get; }
        public byte Material3 { get; }
        public byte Variant { get; }
        public C3CellSeason Season { get; }

        public byte StoredVariant => (byte)(Variant | (byte)Season << SeasonShift);

        public static WorldTerrainCell Stored(byte material0, byte material1, byte material2, byte material3, byte stored) =>
            new(material0, material1, material2, material3, stored, (C3CellSeason)(stored >> SeasonShift));

        public WorldTerrainCell WithSeason(C3CellSeason season) =>
            new(Material0, Material1, Material2, Material3, Variant, season);

        public WorldTerrainCell WithTiles(byte material0, byte material1, byte material2, byte material3) =>
            new(material0, material1, material2, material3, Variant, Season);
    }

    public readonly struct WorldWaterField
    {
        public WorldWaterField(float4 bounds, float height)
        {
            if (!math.all(math.isfinite(bounds)) || !float.IsFinite(height) ||
                bounds.x >= bounds.z || bounds.y >= bounds.w)
                throw new ArgumentException("Invalid water field.");
            Bounds = bounds;
            Height = height;
        }

        public float4 Bounds { get; }
        public float Height { get; }
    }

    public sealed class WorldTerrainBlueprint
    {
        // The surface offset of the default water material.
        public const float DefaultWaterSurfaceOffset = 0.495f;

        private readonly float[] heights;
        private readonly WorldTerrainCell[] cells;
        private readonly int[] navigationTags;

        public WorldTerrainBlueprint(
            int width,
            int height,
            IReadOnlyList<float> heights,
            IReadOnlyList<WorldTerrainCell> cells,
            int navigationWidth,
            int navigationHeight,
            float navigationCellSize,
            WorldNavigationRowDirection navigationRowDirection,
            IReadOnlyList<int> navigationTags,
            IReadOnlyList<WorldWaterField>? waterFields = null,
            float waterSurfaceOffset = DefaultWaterSurfaceOffset)
        {
            if (width <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(width));
            }

            if (height <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(height));
            }

            if (navigationWidth <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(navigationWidth));
            }

            if (navigationHeight <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(navigationHeight));
            }

            if (!float.IsFinite(navigationCellSize) || navigationCellSize <= 0f)
            {
                throw new ArgumentOutOfRangeException(nameof(navigationCellSize));
            }

            if (!Enum.IsDefined(
                    typeof(WorldNavigationRowDirection),
                    navigationRowDirection))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(navigationRowDirection));
            }

            this.heights = CopyFinite(
                heights,
                checked((width + 1) * (height + 1)),
                nameof(heights));
            this.cells = CopyExact(
                cells,
                checked(width * height),
                nameof(cells));
            this.navigationTags = CopyExact(
                navigationTags,
                checked(navigationWidth * navigationHeight),
                nameof(navigationTags));

            if (!float.IsFinite(waterSurfaceOffset))
                throw new ArgumentOutOfRangeException(nameof(waterSurfaceOffset));
            WaterSurfaceOffset = waterSurfaceOffset;
            WaterFields = Array.AsReadOnly(waterFields == null
                ? Array.Empty<WorldWaterField>() : new List<WorldWaterField>(waterFields).ToArray());
            Width = width;
            Height = height;
            NavigationWidth = navigationWidth;
            NavigationHeight = navigationHeight;
            NavigationCellSize = navigationCellSize;
            NavigationRowDirection = navigationRowDirection;
        }

        public IReadOnlyList<WorldWaterField> WaterFields { get; }
        public float WaterSurfaceOffset { get; }
        public int Width { get; }
        public int Height { get; }
        public int NavigationWidth { get; }
        public int NavigationHeight { get; }
        public float NavigationCellSize { get; }
        public WorldNavigationRowDirection NavigationRowDirection { get; }

        public float GetHeight(int x, int y)
        {
            if ((uint)x > (uint)Width)
            {
                throw new ArgumentOutOfRangeException(nameof(x));
            }

            if ((uint)y > (uint)Height)
            {
                throw new ArgumentOutOfRangeException(nameof(y));
            }

            return heights[x * (Height + 1) + y];
        }

        public WorldTerrainCell GetCell(int x, int y)
        {
            if ((uint)x >= (uint)Width)
            {
                throw new ArgumentOutOfRangeException(nameof(x));
            }

            if ((uint)y >= (uint)Height)
            {
                throw new ArgumentOutOfRangeException(nameof(y));
            }

            return cells[x * Height + y];
        }

        public int GetNavigationTag(int column, int row)
        {
            if ((uint)column >= (uint)NavigationWidth)
            {
                throw new ArgumentOutOfRangeException(nameof(column));
            }

            if ((uint)row >= (uint)NavigationHeight)
            {
                throw new ArgumentOutOfRangeException(nameof(row));
            }

            return navigationTags[row * NavigationWidth + column];
        }

        private static float[] CopyFinite(
            IReadOnlyList<float> source,
            int expectedCount,
            string parameterName)
        {
            float[] copy = CopyExact(source, expectedCount, parameterName);
            for (int index = 0; index < copy.Length; index++)
            {
                if (!float.IsFinite(copy[index]))
                {
                    throw new ArgumentException(
                        $"Value {index} is not finite.",
                        parameterName);
                }
            }

            return copy;
        }

        private static T[] CopyExact<T>(
            IReadOnlyList<T> source,
            int expectedCount,
            string parameterName)
        {
            if (source.Count != expectedCount)
            {
                throw new ArgumentException(
                    $"Expected {expectedCount} values, got {source.Count}.",
                    parameterName);
            }

            T[] copy = new T[source.Count];
            for (int index = 0; index < copy.Length; index++)
            {
                copy[index] = source[index];
            }

            return copy;
        }
    }

    public sealed class CelestialOrbitBlueprint
    {
        public CelestialOrbitBlueprint(
            byte sunriseHour,
            byte dawnHour,
            float radius,
            float zOffset,
            float angle)
        {
            if (sunriseHour > 23)
            {
                throw new ArgumentOutOfRangeException(nameof(sunriseHour));
            }

            if (dawnHour > 23)
            {
                throw new ArgumentOutOfRangeException(nameof(dawnHour));
            }

            if (!float.IsFinite(radius) ||
                !float.IsFinite(zOffset) ||
                !float.IsFinite(angle))
            {
                throw new ArgumentException(
                    "Celestial orbit values must be finite.");
            }

            SunriseHour = sunriseHour;
            DawnHour = dawnHour;
            Radius = radius;
            ZOffset = zOffset;
            Angle = angle;
        }

        public byte SunriseHour { get; }
        public byte DawnHour { get; }
        public float Radius { get; }
        public float ZOffset { get; }
        public float Angle { get; }
    }

    public sealed class WorldEnvironmentBlueprint
    {
        public WorldEnvironmentBlueprint(
            DateTime initialDateTime,
            bool clockEnabled,
            float clockRate,
            CelestialOrbitBlueprint sun,
            CelestialOrbitBlueprint moon,
            float? hour = null)
        {
            if (initialDateTime.Kind != DateTimeKind.Unspecified)
            {
                throw new ArgumentException(
                    "World date and time must not carry a time zone.",
                    nameof(initialDateTime));
            }

            if (!float.IsFinite(clockRate) || clockRate < 0f)
            {
                throw new ArgumentOutOfRangeException(nameof(clockRate));
            }

            InitialDateTime = initialDateTime;
            ClockEnabled = clockEnabled;
            ClockRate = clockRate;
            Sun = sun;
            Moon = moon;
            Hour = hour;
        }

        public DateTime InitialDateTime { get; }
        public bool ClockEnabled { get; }
        public float ClockRate { get; }
        // The map's own start hour (the editor's Time of day), which the sky
        // takes over MGraphics' and the start date's. The editor's lives in
        // its sky (C3MapState.Sky); a map saved from it carries it here.
        public float? Hour { get; }

        public WorldEnvironmentBlueprint WithHour(float? hour) =>
            new(InitialDateTime, ClockEnabled, ClockRate, Sun, Moon, hour);
        public CelestialOrbitBlueprint Sun { get; }
        public CelestialOrbitBlueprint Moon { get; }
    }

    public sealed class WorldParticipant
    {
        public WorldParticipant(
            PlayerSlotId slotId,
            string displayName,
            string countrySid,
            byte team,
            byte color,
            ulong friends = 0)
        {
            if (!slotId.IsValid)
            {
                throw new ArgumentException(
                    "The player slot ID is invalid.",
                    nameof(slotId));
            }

            if (string.IsNullOrWhiteSpace(displayName))
            {
                throw new ArgumentException(
                    "The participant display name is empty.",
                    nameof(displayName));
            }

            if (string.IsNullOrWhiteSpace(countrySid))
            {
                throw new ArgumentException(
                    "The participant country SID is empty.",
                    nameof(countrySid));
            }

            SlotId = slotId;
            DisplayName = displayName.Trim();
            CountrySid = countrySid.Trim().ToLowerInvariant();
            Team = team;
            Color = color;
            Friends = friends;
        }

        public PlayerSlotId SlotId { get; }
        public string DisplayName { get; }
        public string CountrySid { get; }
        // Zero means no team: the participant is hostile to every other one.
        public byte Team { get; }
        // The original's player colour index, shared by unit team colour and the minimap.
        public byte Color { get; }
        // The slots it does not fight beyond its team, one bit per slot from
        // slot 1: a map's saved diplomacy, which need not be mutual.
        public ulong Friends { get; }

        public bool IsAlly(WorldParticipant other) =>
            other.SlotId == SlotId || Team != 0 && other.Team == Team;
    }

    public sealed class CanonicalWorldBlueprint
    {
        private readonly WorldParticipant[] participants;
        private readonly IReadOnlyList<WorldParticipant> participantView;

        public CanonicalWorldBlueprint(
            SimulationTimingPolicy timing,
            WorldTerrainBlueprint terrain,
            WorldEnvironmentBlueprint environment,
            IReadOnlyList<WorldParticipant> participants)
        {
            if (!timing.IsValid)
            {
                throw new ArgumentException(
                    "The simulation timing policy is invalid.",
                    nameof(timing));
            }

            Timing = timing;
            Terrain = terrain;
            Environment = environment;

            this.participants = new WorldParticipant[participants.Count];
            HashSet<PlayerSlotId> slots = new();
            for (int index = 0; index < participants.Count; index++)
            {
                WorldParticipant participant = participants[index] ??
                    throw new ArgumentException(
                        $"Participant {index} is null.",
                        nameof(participants));
                if (!slots.Add(participant.SlotId))
                {
                    throw new ArgumentException(
                        $"Player slot {participant.SlotId} is duplicated.",
                        nameof(participants));
                }

                this.participants[index] = participant;
            }

            participantView = Array.AsReadOnly(this.participants);
        }

        public SimulationTimingPolicy Timing { get; }
        public WorldTerrainBlueprint Terrain { get; }
        public WorldEnvironmentBlueprint Environment { get; }
        public IReadOnlyList<WorldParticipant> Participants => participantView;
    }

    public sealed class WorldPose
    {
        public WorldPose(float3 position, quaternion rotation)
        {
            if (!math.all(math.isfinite(position)))
            {
                throw new ArgumentException(
                    "World position must be finite.",
                    nameof(position));
            }

            float lengthSquared = math.lengthsq(rotation.value);
            if (!math.all(math.isfinite(rotation.value)) ||
                lengthSquared <= 0.000001f)
            {
                throw new ArgumentException(
                    "World rotation must be finite and nonzero.",
                    nameof(rotation));
            }

            Position = position;
            Rotation = math.normalize(rotation);
        }

        public float3 Position { get; }
        public quaternion Rotation { get; }
    }

    public sealed class WorldUnitLocomotion
    {
        public WorldUnitLocomotion(
            float moveDistancePerStep,
            int moveStepIntervalMilliseconds,
            float turnRadiansPerStep,
            int turnStepIntervalMilliseconds,
            float arrivalDistance,
            float directionSnapCosineThreshold)
        {
            if (!float.IsFinite(moveDistancePerStep) ||
                moveDistancePerStep <= 0f)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(moveDistancePerStep));
            }

            if (moveStepIntervalMilliseconds <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(moveStepIntervalMilliseconds));
            }

            if (!float.IsFinite(turnRadiansPerStep) ||
                turnRadiansPerStep <= 0f)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(turnRadiansPerStep));
            }

            if (turnStepIntervalMilliseconds <= 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(turnStepIntervalMilliseconds));
            }

            if (!float.IsFinite(arrivalDistance) || arrivalDistance < 0f)
            {
                throw new ArgumentOutOfRangeException(nameof(arrivalDistance));
            }

            if (!float.IsFinite(directionSnapCosineThreshold))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(directionSnapCosineThreshold));
            }

            MoveDistancePerStep = moveDistancePerStep;
            MoveStepIntervalMilliseconds = moveStepIntervalMilliseconds;
            TurnRadiansPerStep = turnRadiansPerStep;
            TurnStepIntervalMilliseconds = turnStepIntervalMilliseconds;
            ArrivalDistance = arrivalDistance;
            DirectionSnapCosineThreshold = directionSnapCosineThreshold;
        }

        public float MoveDistancePerStep { get; }
        public int MoveStepIntervalMilliseconds { get; }
        public float TurnRadiansPerStep { get; }
        public int TurnStepIntervalMilliseconds { get; }
        public float ArrivalDistance { get; }
        public float DirectionSnapCosineThreshold { get; }
    }

    public sealed class WorldUnitCollision
    {
        public WorldUnitCollision(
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
            if (!float.IsFinite(mass) || mass <= 0f)
            {
                throw new ArgumentOutOfRangeException(nameof(mass));
            }

            if (!float.IsFinite(broadphaseRadius) || broadphaseRadius <= 0f)
            {
                throw new ArgumentOutOfRangeException(nameof(broadphaseRadius));
            }

            if (!float.IsFinite(radius) || radius <= 0f)
            {
                throw new ArgumentOutOfRangeException(nameof(radius));
            }

            if (!float.IsFinite(maximumSeparationStep) ||
                maximumSeparationStep < 0f)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maximumSeparationStep));
            }

            if (!float.IsFinite(separationEpsilon))
            {
                throw new ArgumentOutOfRangeException(nameof(separationEpsilon));
            }

            if (!float.IsFinite(maximumAvoidDistanceFactor) ||
                maximumAvoidDistanceFactor <= 0f)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maximumAvoidDistanceFactor));
            }

            if (!float.IsFinite(avoidRotationStepRadians) ||
                avoidRotationStepRadians < 0f)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(avoidRotationStepRadians));
            }

            if (!float.IsFinite(stuckDirectionCosineThreshold))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(stuckDirectionCosineThreshold));
            }

            if (!float.IsFinite(retryDirectionCosineThreshold))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(retryDirectionCosineThreshold));
            }

            if (!float.IsFinite(stuckMovementEpsilon) ||
                stuckMovementEpsilon < 0f)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(stuckMovementEpsilon));
            }

            if (!float.IsFinite(externalPointDistanceEpsilon) ||
                externalPointDistanceEpsilon < 0f)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(externalPointDistanceEpsilon));
            }

            if (!float.IsFinite(avoidPointCosineThreshold))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(avoidPointCosineThreshold));
            }

            if (maximumCollideCounter < 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(maximumCollideCounter));
            }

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
    }

    public abstract class GenesisEntityDeclaration
    {
        private protected GenesisEntityDeclaration(
            WorldEntityId entityId,
            ContentId contentId,
            WorldObjectKind kind,
            WorldPose pose)
        {
            if (!entityId.IsValid)
            {
                throw new ArgumentException(
                    "The world entity ID is invalid.",
                    nameof(entityId));
            }

            if (!contentId.IsValid)
            {
                throw new ArgumentException(
                    "The content ID is invalid.",
                    nameof(contentId));
            }

            if (!C3Enums.IsDefined(kind))
            {
                throw new ArgumentOutOfRangeException(nameof(kind));
            }

            EntityId = entityId;
            ContentId = contentId;
            Kind = kind;
            Pose = pose;
        }

        public WorldEntityId EntityId { get; }
        public ContentId ContentId { get; }
        public WorldObjectKind Kind { get; }
        public WorldPose Pose { get; }
    }

    public abstract class OwnedGenesisEntityDeclaration :
        GenesisEntityDeclaration
    {
        private protected OwnedGenesisEntityDeclaration(
            WorldEntityId entityId,
            ContentId contentId,
            WorldObjectKind kind,
            WorldPose pose,
            PlayerSlotId owner,
            DefinitionId definitionId,
            bool selectable,
            int hitPoints,
            int hostLevel)
            : base(entityId, contentId, kind, pose)
        {
            if (hostLevel < 0)
                throw new ArgumentOutOfRangeException(nameof(hostLevel), hostLevel, "A host level cannot be negative.");
            if (hitPoints < 0)
                throw new ArgumentOutOfRangeException(nameof(hitPoints), hitPoints, "Saved hit points cannot be negative.");

            if (!owner.IsValid)
            {
                throw new ArgumentException(
                    "The owner slot is invalid.",
                    nameof(owner));
            }

            if (!definitionId.IsValid)
            {
                throw new ArgumentException(
                    "The gameplay definition ID is invalid.",
                    nameof(definitionId));
            }

            Owner = owner;
            DefinitionId = definitionId;
            Selectable = selectable;
            HitPoints = hitPoints;
            HostLevel = hostLevel;
        }

        public PlayerSlotId Owner { get; }
        public DefinitionId DefinitionId { get; }
        public bool Selectable { get; }
        // The hit points it starts with, at most its maximum; 0 starts it whole.
        public int HitPoints { get; }
        // The levels of its own upgrades it starts with.
        public int HostLevel { get; }
    }

    public readonly struct WorldSquadBonuses
    {
        public WorldSquadBonuses(int damage, int shield, int holdDamage, int holdShield)
        {
            Damage = damage;
            Shield = shield;
            HoldDamage = holdDamage;
            HoldShield = holdShield;
        }

        public int Damage { get; }
        public int Shield { get; }
        public int HoldDamage { get; }
        public int HoldShield { get; }
    }

    public readonly struct WorldSquadMembership
    {
        public WorldSquadMembership(ulong squadId, int formationId, int slotIndex, float2 facing, bool searchVictim, int width, int height, int rosterIndex, WorldSquadBonuses bonuses)
        {
            SquadId = squadId;
            FormationId = formationId;
            SlotIndex = slotIndex;
            Facing = facing;
            SearchVictim = searchVictim;
            Width = width;
            Height = height;
            RosterIndex = rosterIndex;
            Bonuses = bonuses;
        }

        public ulong SquadId { get; }
        public int FormationId { get; }
        public int SlotIndex { get; }
        public float2 Facing { get; }
        public bool SearchVictim { get; }
        public int Width { get; }
        public int Height { get; }
        public int RosterIndex { get; }
        public WorldSquadBonuses Bonuses { get; }
    }

    public sealed class UnitGenesisEntity : OwnedGenesisEntityDeclaration
    {
        public UnitGenesisEntity(
            WorldEntityId entityId,
            ContentId contentId,
            WorldPose pose,
            PlayerSlotId owner,
            DefinitionId definitionId,
            bool selectable,
            WorldUnitTraversal traversal,
            WorldUnitLocomotion? locomotion,
            WorldUnitCollision? collision,
            WorldSquadMembership squad = default,
            int hitPoints = 0,
            bool holdGround = false,
            int hostLevel = 0,
            WorldEntityId host = default)
            : base(
                entityId,
                contentId,
                WorldObjectKind.Unit,
                pose,
                owner,
                definitionId,
                selectable,
                hitPoints,
                hostLevel)
        {
            if ((locomotion == null) != (collision == null))
            {
                throw new ArgumentException(
                    "Unit locomotion and collision must be provided together.");
            }

            Squad = squad;
            HoldGround = holdGround;
            Host = host;
            Locomotion = locomotion;
            Collision = collision;
            Traversal = traversal;
        }

        public WorldSquadMembership Squad { get; }
        // It starts holding its position.
        public bool HoldGround { get; }
        // The ferry or mine the unit starts inside; none when invalid.
        public WorldEntityId Host { get; }
        public WorldUnitLocomotion? Locomotion { get; }
        public WorldUnitCollision? Collision { get; }
        public WorldUnitTraversal Traversal { get; }
    }

    public sealed class BuildingGenesisEntity : OwnedGenesisEntityDeclaration
    {
        public BuildingGenesisEntity(
            WorldEntityId entityId,
            ContentId contentId,
            WorldPose pose,
            PlayerSlotId owner,
            DefinitionId definitionId,
            bool selectable,
            WorldNavigationObstacle navigationObstacle,
            bool gateOpen = false,
            int hitPoints = 0,
            float buildProgress = 1f,
            int hostLevel = 0)
            : base(
                entityId,
                contentId,
                WorldObjectKind.Building,
                pose,
                owner,
                definitionId,
                selectable,
                hitPoints,
                hostLevel)
        {
            if (!(buildProgress >= 0f && buildProgress <= 1f))
                throw new ArgumentOutOfRangeException(nameof(buildProgress), buildProgress, "Build progress runs from 0 to 1.");
            NavigationObstacle = navigationObstacle;
            GateOpen = gateOpen;
            BuildProgress = buildProgress;
        }

        public WorldNavigationObstacle NavigationObstacle { get; }
        public bool GateOpen { get; }
        // Below 1 it starts as a construction site that far along.
        public float BuildProgress { get; }
    }

    public sealed class SceneryGenesisEntity : GenesisEntityDeclaration
    {
        public SceneryGenesisEntity(
            WorldEntityId entityId,
            ContentId contentId,
            WorldObjectKind kind,
            WorldPose pose,
            bool isResource,
            C3ResourceKind? surfaceResourceKind,
            byte stumpVariant = 0)
            : base(entityId, contentId, kind, pose)
        {
            if (stumpVariant > 4 || stumpVariant != 0 && surfaceResourceKind != C3ResourceKind.Wood)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(stumpVariant),
                    "Only a wood resource can be saved felled, as one of four stumps.");
            }

            StumpVariant = stumpVariant;
            if (isResource && kind != WorldObjectKind.Environment)
            {
                throw new ArgumentException(
                    "Only environment scenery can be a resource.",
                    nameof(isResource));
            }

            if (surfaceResourceKind.HasValue &&
                (!isResource ||
                 surfaceResourceKind.Value is not (
                     C3ResourceKind.Food or C3ResourceKind.Wood or
                     C3ResourceKind.Stone)))
            {
                throw new ArgumentException(
                    "A surface resource must be Food, Wood, or Stone " +
                    "environment scenery.",
                    nameof(surfaceResourceKind));
            }

            IsResource = isResource;
            SurfaceResourceKind = surfaceResourceKind;
        }

        public bool IsResource { get; }
        public C3ResourceKind? SurfaceResourceKind { get; }
        public byte StumpVariant { get; }
    }

    public sealed class CanonicalWorldGenesis
    {
        private readonly GenesisEntityDeclaration[] entities;
        private readonly IReadOnlyList<GenesisEntityDeclaration> entityView;

        public CanonicalWorldGenesis(
            WorldEntityId nextEntityId,
            NamedIdCatalog catalog,
            IReadOnlyList<GenesisEntityDeclaration> entities)
        {
            if (!nextEntityId.IsValid)
            {
                throw new ArgumentException(
                    "The next entity ID is invalid.",
                    nameof(nextEntityId));
            }

            NextEntityId = nextEntityId;
            this.entities = new GenesisEntityDeclaration[entities.Count];
            HashSet<WorldEntityId> entityIds = new();
            for (int index = 0; index < entities.Count; index++)
            {
                GenesisEntityDeclaration entity = entities[index] ??
                    throw new ArgumentException(
                        $"Genesis entity {index} is null.",
                        nameof(entities));
                if (!entityIds.Add(entity.EntityId))
                {
                    throw new ArgumentException(
                        $"World entity ID {entity.EntityId} is duplicated.",
                        nameof(entities));
                }

                catalog.Content(entity.ContentId);
                if (entity is OwnedGenesisEntityDeclaration owned)
                {
                    catalog.Definition(owned.DefinitionId);
                }

                if (entity.EntityId.Value >= nextEntityId.Value)
                {
                    throw new ArgumentException(
                        "The next entity ID does not follow every genesis entity.",
                        nameof(nextEntityId));
                }

                this.entities[index] = entity;
            }

            entityView = Array.AsReadOnly(this.entities);
        }

        public WorldEntityId NextEntityId { get; }
        public IReadOnlyList<GenesisEntityDeclaration> Entities => entityView;
    }
}
