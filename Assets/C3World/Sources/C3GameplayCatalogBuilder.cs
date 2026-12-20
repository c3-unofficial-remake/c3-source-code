// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;
using C3Gameplay;
using C3Objects;
using Unity.Mathematics;

namespace C3World
{
    internal static class C3GameplayCatalogBuilder
    {

        public static C3WorldCatalogs Build(
            C3GameplayData data,
            C3ObjectCatalog objects)
        {
            VanillaMapTags(data.VanillaMap);
            C3CollisionTags collisionTags = new(data.VanillaMap.BuildingTag, data.VanillaMap.WallTag,
                data.VanillaMap.TerrainTag);
            C3SoundLibrary sounds = Sounds(data.SoundCues);
            C3CombatCatalogBuilder combatBuilder = new(data.Projectiles, data.Weapons, data.SoundCues);
            C3CombatRules combatRules = Combat(data.Rules);
            int bodyMaterial = 1 << combatRules.BodyMaterial;
            C3ObjectDefinition[] sourceObjects = data.Objects;
            Dictionary<string, C3CombatGeometry?> geometry = CombatGeometry(sourceObjects, objects);
            C3GameplayDefinition[] definitions = new C3GameplayDefinition[sourceObjects.Length];
            Dictionary<DefinitionKey, C3ObjectDefinition> rows = new(sourceObjects.Length);
            for (int index = 0; index < definitions.Length; index++)
            {
                C3ObjectDefinition source = sourceObjects[index];
                ValidateObject(source);
                DefinitionKey id = new("c3.gameplay:" + source.Id);
                if (!rows.TryAdd(id, source))
                {
                    throw new InvalidDataException(
                        $"The gameplay data defines '{id}' twice.");
                }

                if (!Enum.IsDefined(typeof(C3ObjectUsage), source.Usage) ||
                    !Enum.IsDefined(typeof(C3ObjectMedium), source.Medium))
                {
                    throw new InvalidDataException(
                        $"Definition '{id}' has an unknown usage or medium.");
                }

                C3ObjectUsage usage = source.Usage;
                C3ObjectMedium medium = source.Medium;
                // A gate is a wall's piece: it stands and is placed as one.
                C3GameplayMovementClassification movement = source.IsWall
                    ? C3GameplayMovementClassification.Wall
                    : source.Kind;
                C3GameplayCombatDefinition combat = combatBuilder.Build(
                    source,
                    medium,
                    objects);
                C3UnitMotionDefinition? unitMotion = null;
                C3UnitCollisionBody? unitCollision = null;
                float4 contactBounds = default;
                C3GatheringDefinition? gathering = null;
                if (movement == C3GameplayMovementClassification.Mover)
                {
                    unitMotion = objects.ResolveUnitMotion(source.Alias);
                    C3ObjectCollisionBodyDefinition collision =
                        objects.ResolveUnitCollision(source.Alias, out contactBounds);
                    if (!collision.IsValid)
                    {
                        throw new InvalidDataException(
                            $"Unit '{id}' has an invalid collision body.");
                    }

                    unitCollision = new C3UnitCollisionBody
                    {
                        BroadphaseRadius = collision.BroadphaseRadius,
                        Radius = collision.Radius,
                        Mass = collision.Mass,
                        MaximumSeparationStep = collision.MaximumSeparationStep,
                        SeparationEpsilon = collision.SeparationEpsilon,
                        MaximumAvoidDistanceFactor = collision.MaximumAvoidDistanceFactor,
                        AvoidRotationStepRadians = collision.AvoidRotationStepRadians,
                        StuckDirectionCosineThreshold = collision.StuckDirectionCosineThreshold,
                        RetryDirectionCosineThreshold = collision.RetryDirectionCosineThreshold,
                        StuckMovementEpsilon = collision.StuckMovementEpsilon,
                        ExternalPointDistanceEpsilon = collision.ExternalPointDistanceEpsilon,
                        AvoidPointCosineThreshold = collision.AvoidPointCosineThreshold,
                        MaximumCollideCounter = collision.MaximumCollideCounter,
                        Movable = collision.Movable ? (byte)1 : (byte)0,
                        FastAvoidMovableObjects = 1
                    };
                    // The projected bounds must also enclose the inertia radius.
                    contactBounds = (source.Materials & bodyMaterial) != 0
                        ? math.max(contactBounds, new float4(collision.Radius))
                        : default;
                    if (usage == C3ObjectUsage.Peasant)
                    {
                        gathering = new C3GatheringDefinition(
                            objects.StateMachineIntervalMilliseconds(source.Alias));
                    }
                }

                if (!float.IsFinite(source.Death.ExplosionRadius) || source.Death.ExplosionRadius < 0 ||
                    !Enum.IsDefined(typeof(C3ExplosionMedium), source.Death.ExplosionMedium))
                    throw new InvalidDataException($"Invalid explosion properties for {id}.");
                C3CombatGeometry? combatGeometry = HasCombatGeometry(source) ? geometry[source.Alias] : null;
                definitions[index] = new C3GameplayDefinition(
                    id,
                    source.Alias,
                    movement,
                    movement == C3GameplayMovementClassification.Mover,
                    source.Mover?.Fast ?? false,
                    source.IsBuilding,
                    source.IsWall,
                    source.IsGate,
                    source.Capture.Capturable,
                    source.Capture.Captures,
                    source.Capture.Protects,
                    source.Death.Slow,
                    source.Building?.Rally ?? false,
                    source.Artillery.HasValue,
                    source.Combat.AttackPoint,
                    source.Combat.NeedsGold,
                    usage,
                    source.AiForce,
                    source.Health.HitPoints,
                    source.Economy.Score,
                    source.Health.Shield,
                    source.Building?.Housing ?? 0,
                    source.Artillery?.Type ?? -1,
                    ArtilleryCapacity(source),
                    source.Mover?.WalkAnimationRate ?? 1f,
                    source.Radius,
                    medium,
                    source.Materials,
                    source.Combat.Targets,
                    VisionRadius(source.Vision, data.Rules),
                    source.IsBuilding ? objects.ResolveBuildingBoundingRadius(source.Alias) : 0f,
                    combat,
                    source.Economy.BuildTime,
                    C3EconomyCatalogBuilder.Costs(source.Economy.Price).ToArray(),
                    unitMotion,
                    unitCollision,
                    gathering,
                    source.Transport is { } transport
                        ? new C3TransportDefinition(transport.Capacity, transport.ExitDelay,
                            LandingDistance(source.Alias, objects))
                        : null,
                    source.Fishing is { } fishing
                        ? new C3FishingDefinition(fishing.Rate, fishing.Load)
                        : null,
                    combatGeometry,
                    source.Death.ExplosionRadius,
                    source.Death.ExplosionMedium,
                    source.IsWall ? default : objects.ResolveShotObstacleBounds(source.Alias, source.IsBuilding),
                    movement == C3GameplayMovementClassification.Mover ? objects.ResolveAnimationCycles(source.Alias) : null)
                {
                    ContactBounds = contactBounds,
                    Accepts = source.Building?.Accepts ?? Array.Empty<C3ResourceKind>(),
                    Market = source.Building?.Market ?? false,
                    CheckBuildingTargetLineOfFire = source.Combat.CheckBuildingTargetLineOfFire
                };
            }

            var shared = new C3GameplayDefinitionCatalog(definitions);
            C3NationCatalog countries = C3NationCatalogBuilder.Build(data, definitions);
            C3NationUnit[] members = countries.All.SelectMany(country => country.Units).ToArray();
            C3NationUnitCatalog gameplay = new(members, Explosions(data), hits: new C3HitRules
            {
                HeadshotChance = data.Rules.HeadshotChance, HeadshotDamage = data.Rules.HeadshotDamage,
                MovingCavalryPenalty = data.Rules.MovingCavalryPenalty
            }, combat: combatRules, death: Death(data.Rules.Death));
            var sources = members.ToDictionary(member => member.Id, member => rows[member.Definition.Key]);
            C3ConstructionCatalog construction =
                C3ConstructionCatalogBuilder.Build(
                    data,
                    gameplay,
                    sources,
                    objects);
            // An attacker on a building or wall the region misses walks to
            // one of its builder points (C3CombatDecisionSystem).
            foreach (C3NationUnit member in members)
            {
                if (construction.TryGetWallFamily(member.Id, out C3ConstructionDefinition? family) &&
                    family.Wall != null)
                {
                    var pieces = new IReadOnlyList<float2>[C3WallLayout.SpriteCount];
                    for (int sprite = 0; sprite < pieces.Length; sprite++)
                        pieces[sprite] = family.Wall.TryPiece(sprite, out C3WallPieceDefinition piece)
                            ? piece.BuilderPoints
                            : Array.Empty<float2>();
                    member.Definition.WallBuilderPoints = pieces;
                }
                else if (construction.TryGetDefinition(member.Id, out C3ConstructionDefinition? building) &&
                         building.HasAuthoredBuilderPoints)
                    member.Definition.AuthoredBuilderPoints = building.BuilderPoints(building.MaximumBuilderCount);
            }
            C3ProductionCatalog production =
                C3ProductionCatalogBuilder.Build(
                    data,
                    gameplay,
                    objects);
            C3ResearchCatalog research = C3ResearchCatalogBuilder.Build(
                data, out var objectRequirements);
            C3EconomyCatalog economy = C3EconomyCatalogBuilder.Build(
                data, gameplay, sources, objectRequirements);
            C3FormationCatalog formations = BuildFormations(data);
            string[] nationSids = data.Nations.Select(nation => nation.Id).ToArray();
            return new C3WorldCatalogs(
                objects,
                shared,
                combatBuilder.Definitions,
                countries,
                gameplay,
                construction,
                production,
                research,
                economy,
                formations,
                collisionTags,
                sounds,
                Market(data),
                nationSids,
                new C3NationRosterCatalog(members.Select(member =>
                    (member.Id, member.Priority, member.Definition.Usage, member.AiRole)).ToArray()))
                { Presets = Presets(data), Rules = Rules(data.Rules, data.Interface), Data = data };
        }

        // The bridge's pieces by role and where they lie, every size positive.
        private static C3BridgeRules Bridge(C3BridgeData source)
        {
            string[] spans = source.SpanPieces ?? Array.Empty<string>();
            C3BridgeTurnedPiece[] turned = source.Turned ?? Array.Empty<C3BridgeTurnedPiece>();
            float[] sizes =
            {
                source.Scale, source.Span, source.EndOffset, source.Height, source.Walkway, source.HalfWidth, source.Knee,
                source.Foot, source.Pad, source.FootDepth, source.KneeShare, source.ModelScale
            };
            if (string.IsNullOrWhiteSpace(source.Name) || string.IsNullOrWhiteSpace(source.StartPiece) || string.IsNullOrWhiteSpace(source.EndPiece) ||
                spans.Length == 0 || spans.Any(string.IsNullOrWhiteSpace) || sizes.Any(size => !(size > 0f) || !float.IsFinite(size)) ||
                source.Foot <= source.Knee || source.KneeShare >= 1f)
                throw new InvalidDataException("The rules' bridge needs a name, a start, an end and a span piece, and every size positive.");
            try
            {
                return new C3BridgeRules(source.Name, source.StartPiece, Array.AsReadOnly((string[])spans.Clone()), source.EndPiece,
                    turned.Select(piece => (piece.Name, piece.Of)), source.Scale, source.Span, source.EndOffset, source.Height,
                    source.HalfWidth, source.Pad, C3Navigation.C3Bridge.Walkway(source.Scale, source.Height, source.Walkway,
                        source.FootDepth, source.ModelScale, source.KneeShare, source.Knee, source.Foot));
            }
            catch (ArgumentException exception)
            {
                throw new InvalidDataException(exception.Message, exception);
            }
        }

        private static Unity.Collections.FixedList32Bytes<byte> Stumps(C3StumpRow[]? rows, Func<C3StumpRow, byte> value)
        {
            var list = new Unity.Collections.FixedList32Bytes<byte>();
            rows ??= Array.Empty<C3StumpRow>();
            for (int index = 0; index < rows.Length; index++)
            {
                if (rows[index].Number is <= 0 or > byte.MaxValue || rows[index].Above.HasValue == (index == rows.Length - 1))
                    throw new InvalidDataException("The rules' stumps must be numbered and end with the one that takes any roll.");
                list.Add(value(rows[index]));
            }
            return list;
        }

        private static IReadOnlyDictionary<C3MortarRule, C3MortarWeapon> Mortars(C3MortarRuleRow[]? rows)
        {
            C3MatchRule rule = C3MatchRules.FindRule("mortars");
            var mortars = new Dictionary<C3MortarRule, C3MortarWeapon>();
            foreach (C3MortarRuleRow row in rows ?? Array.Empty<C3MortarRuleRow>())
            {
                if (!rule.TryParse(row.Rule ?? string.Empty, out object value) || value is not C3MortarRule mortar || mortar == C3MortarRule.Default ||
                    row.Damage <= 0 || !(row.PauseFrames > 0) || !(row.Dispersion > 0))
                    throw new InvalidDataException($"The mortars rule '{row.Rule}' is unknown or its weapon out of range.");
                if (!mortars.TryAdd(mortar, new C3MortarWeapon(row.Damage, row.PauseFrames, row.Dispersion, new[]
                    {
                        new C3WeaponResourceCost(0, true, C3EconomyCatalogBuilder.Costs(row.ShotCost ?? Array.Empty<C3ResourceAmount>()))
                    })))
                    throw new InvalidDataException($"The rules give the mortars rule '{row.Rule}' two weapons.");
            }
            return mortars;
        }

        private static IReadOnlyDictionary<C3ShortagesRule, C3ShortageOdds> ShortageOdds(C3ShortageOddsRow[]? rows)
        {
            C3MatchRule rule = C3MatchRules.FindRule("shortages");
            var odds = new Dictionary<C3ShortagesRule, C3ShortageOdds>();
            foreach (C3ShortageOddsRow row in rows ?? Array.Empty<C3ShortageOddsRow>())
            {
                if (!rule.TryParse(row.Rule ?? string.Empty, out object value) || value is not C3ShortagesRule shortages ||
                    row.Famine is < 0 or > ushort.MaxValue || row.Mutiny is < 0 or > ushort.MaxValue ||
                    !odds.TryAdd(shortages, new C3ShortageOdds { Famine = (ushort)row.Famine, Mutiny = (ushort)row.Mutiny }))
                    throw new InvalidDataException($"The shortage odds of '{row.Rule}' are unknown, repeated or out of range.");
            }
            foreach (C3ShortagesRule shortages in Enum.GetValues(typeof(C3ShortagesRule)))
                if (!odds.ContainsKey(shortages))
                    throw new InvalidDataException($"The rules give the shortages rule {shortages} no odds.");
            return odds;
        }

        private static C3FriendlyFireRule FriendlyFire(C3FriendlyFireRules source)
        {
            C3CanisterSample[] samples = (source.CanisterSamples ?? Array.Empty<C3CanisterSampleRow>())
                .Select(row => row.Radius > 0 && row.Distance >= 0 && row.Weight >= 0
                    ? new C3CanisterSample(row.Radius, row.Distance, row.Weight)
                    : throw new InvalidDataException("A friendly fire canister sample is out of range."))
                .ToArray();
            var weights = new Dictionary<C3ObjectUsage, int[]>();
            foreach (C3UsageWeightsRow row in source.CanisterWeights ?? Array.Empty<C3UsageWeightsRow>())
                if ((row.Weights ?? Array.Empty<int>()).Length != samples.Length || row.Weights!.Any(weight => weight < 0) ||
                    !weights.TryAdd(row.Usage, (int[])row.Weights.Clone()))
                    throw new InvalidDataException($"The friendly fire canister weights of {row.Usage} are repeated or do not match the samples.");
            var margins = new Dictionary<C3ObjectUsage, float>();
            foreach (C3UsageMarginRow row in source.ExplosionMargins ?? Array.Empty<C3UsageMarginRow>())
                if (row.Margin < 0 || !margins.TryAdd(row.Usage, row.Margin))
                    throw new InvalidDataException($"The friendly fire explosion margin of {row.Usage} is repeated or negative.");
            if (source.EnemyShare < 0 || source.ExplosionMargin < 0)
                throw new InvalidDataException("The friendly fire rules are out of range.");
            return new C3FriendlyFireRule(source.EnemyShare, samples, weights, source.ExplosionMargin, margins);
        }

        // A vanilla map's collision layer becomes the navigation map as it
        // is, so the navigation encoding is the vanilla map's: scripts that
        // tag water, bridges or shores otherwise cannot load.
        internal static void VanillaMapTags(C3VanillaMapTags tags)
        {
            if (tags.WaterTag != C3Navigation.C3NavigationTraversalProfiles.WaterTag ||
                tags.LandBorderTag != C3Navigation.C3NavigationTraversalProfiles.LandBorderTag ||
                tags.WaterBorderTag != C3Navigation.C3NavigationTraversalProfiles.WaterBorderTag ||
                tags.BridgeTag != C3Navigation.C3ShoreBand.BridgeTag || tags.ShoreBandWidth != C3Navigation.C3ShoreBand.Radius)
                throw new InvalidDataException(
                    $"The gameplay data tags water {tags.WaterTag}, a bridge {tags.BridgeTag}, shores {tags.LandBorderTag} and " +
                    $"{tags.WaterBorderTag} and a shore band {tags.ShoreBandWidth} wide; the navigation map's encoding differs.");
        }

        // The combat rules Burst reads off the definitions' catalog.
        internal static C3CombatRules Combat(C3GameRules source)
        {
            var rules = new C3CombatRules
            {
                MeleeAttackRadius = source.MeleeAttackRadius, MeleeGuardSearchRadius = source.MeleeGuardSearchRadius,
                VictimAtTargetRadius = source.VictimAtTargetRadius, RunAwayDelaySeconds = source.RunAwayDelay,
                AttackRadiusDispersion = source.AttackRadiusDispersion, BlockedShotSeconds = source.BlockedShotSeconds,
                BodyMaterial = source.BodyMaterial, BuildingMaterial = source.BuildingMaterial,
                WoodMaterial = source.WoodMaterial, IronMaterial = source.IronMaterial
            };
            static bool Bit(int material) => material is >= 0 and < 32;
            if (!(rules.MeleeAttackRadius > 0) || !(rules.MeleeGuardSearchRadius > 0) || !(rules.VictimAtTargetRadius > 0) ||
                rules.RunAwayDelaySeconds < 0 || rules.AttackRadiusDispersion < 0 || rules.BlockedShotSeconds < 0 ||
                !Bit(rules.BodyMaterial) || !Bit(rules.BuildingMaterial) || !Bit(rules.WoodMaterial) || !Bit(rules.IronMaterial))
                throw new InvalidDataException("The gameplay data's combat rules are missing or out of range.");
            return rules;
        }

        // The death times and slow death, as Burst reads them.
        internal static C3DeathRules Death(C3DeathTimes source)
        {
            var rules = new C3DeathRules
            {
                UnitSettle = source.UnitSettle, UnitFade = source.UnitFade, UnitSink = source.UnitSink,
                ArtillerySink = source.ArtillerySink, UnitFinalFade = source.UnitFinalFade,
                ShipSettle = source.ShipSettle, ShipFade = source.ShipFade, ShipSink = source.ShipSink,
                ShipFinalFade = source.ShipFinalFade, BuildingFirst = source.BuildingFirst,
                BuildingSecond = source.BuildingSecond, SlowDeathHitPoints = source.SlowDeathHitPoints,
                SlowDeathRandomRange = source.SlowDeathRandomRange,
                SlowDeathHitPointsPerSecond = source.SlowDeathHitPointsPerSecond
            };
            if (!(rules.UnitFade >= 0) || !(rules.UnitSink > 0) || !(rules.ArtillerySink >= 0) || !(rules.UnitSettle >= 0) ||
                !(rules.UnitFinalFade >= 0) || !(rules.ShipSettle >= 0) || !(rules.ShipFade >= 0) || !(rules.ShipSink >= 0) ||
                !(rules.ShipFinalFade >= 0) || !(rules.BuildingFirst >= 0) || !(rules.BuildingSecond >= 0) ||
                rules.SlowDeathHitPoints <= C3BuildingSlowDeath.MinimumHitPoints || rules.SlowDeathRandomRange < 0 ||
                rules.SlowDeathHitPointsPerSecond <= 0)
                throw new InvalidDataException("The gameplay data's death times are missing or out of range.");
            return rules;
        }

        private static C3FormationBrush Brush(C3FormationMoveBrush source) => new()
        {
            MaxGroupsAngle = source.MaxGroupsAngle, MaxGroupsDistance = source.MaxGroupsDistance,
            MaxLineWidth = source.MaxLineWidth, RowShift = source.RowShift
        };

        internal static C3InterfaceLooks Interface(C3InterfaceRules source)
        {
            var damage = new Dictionary<C3WeaponKind, (string, string)>();
            var protection = new List<(C3WeaponKind, string, string)>();
            foreach (C3WeaponKindLook row in source.WeaponKinds ?? Array.Empty<C3WeaponKindLook>())
            {
                if (!damage.TryAdd(row.Kind, ("hud-material://" + row.DamageIcon, row.DamageHint ?? string.Empty)))
                    throw new InvalidDataException($"The interface shows weapon kind {row.Kind} twice.");
                if (row.ProtectionIcon != null)
                    protection.Add((row.Kind, "hud-material://" + row.ProtectionIcon, row.ProtectionHint ?? string.Empty));
            }
            C3FormationButtonView Button(C3FormationButtonLook row) =>
                new(row.Row, row.Title, "hud-material://" + row.Icon);
            return new C3InterfaceLooks
            {
                Damage = new ReadOnlyDictionary<C3WeaponKind, (string, string)>(damage),
                Protection = protection.AsReadOnly(),
                ArtilleryLimits = Array.AsReadOnly((string[])(source.ArtilleryLimits ?? Array.Empty<string>()).Clone()),
                HorseUsages = new HashSet<C3ObjectUsage>(source.HorseUsages ?? Array.Empty<C3ObjectUsage>()),
                FormationButtons = (source.FormationButtons ?? Array.Empty<C3FormationButtons>())
                    .Select(row => new C3FormationButtonsView(row.Hotkey, Button(row.Foot), Button(row.Horse))).ToArray(),
                Resources = (source.Resources ?? Array.Empty<C3ResourceLook>()).Length == 0
                    ? new C3InterfaceLooks().Resources
                    : source.Resources!.Select(row => new C3ResourceView(row.Resource, row.Name, row.Label,
                        "hud-material://" + row.Icon, "hud-material://" + row.Marker, row.Hint, row.HintMore)).ToArray(),
            };
        }

        internal static C3RuleCatalog Rules(C3GameRules source, C3InterfaceRules? looks = null)
        {
            var amounts = new Dictionary<C3ResourceKind, IReadOnlyList<C3AmountBand>>();
            C3GatheringRule Gathering(C3ResourceKind kind)
            {
                C3GatheringRow[] rows = (source.Gathering ?? Array.Empty<C3GatheringRow>()).Where(row => row.Resource == kind).ToArray();
                if (rows.Length != 1 || rows[0].Hits <= 0 || rows[0].Portion < 0 || rows[0].Workers <= 0 || !(rows[0].WorkRadius > 0) ||
                    rows[0].Targeters <= 0)
                    throw new InvalidDataException($"The rules must gather {kind} exactly once, with hits, workers, a work radius and targeters.");
                C3AmountBandRow[] bands = rows[0].Amounts ?? Array.Empty<C3AmountBandRow>();
                if (bands.Length > 0 && bands[^1].Above.HasValue || bands.Take(Math.Max(0, bands.Length - 1)).Any(band => !band.Above.HasValue))
                    throw new InvalidDataException($"The initial amounts of {kind} must end with the one band that takes any roll.");
                amounts[kind] = Array.AsReadOnly(bands.Select(band =>
                    new C3AmountBand(band.Above, band.Base, band.Spread, band.PerRoll, band.PerRollSpread)).ToArray());
                return new C3GatheringRule(rows[0].Hits, rows[0].Portion, rows[0].Workers, rows[0].WorkRadius, rows[0].Targeters);
            }
            var keep = new Dictionary<C3ObjectUsage, float>();
            foreach (C3CaptureKeepRow row in source.CaptureKeepChances ?? Array.Empty<C3CaptureKeepRow>())
                if (!keep.TryAdd(row.Usage, row.Chance))
                    throw new InvalidDataException($"The rules give usage {row.Usage} two capture chances.");
            var rules = new C3RuleCatalog
            {
                Gathering = new C3GatheringRules
                {
                    Food = Gathering(C3ResourceKind.Food), Wood = Gathering(C3ResourceKind.Wood),
                    Stone = Gathering(C3ResourceKind.Stone), OtherWorkers = source.GatheringWorkers,
                    OtherTargeters = source.GatheringTargeters,
                    StumpNumbers = Stumps(source.Stumps, stump => (byte)stump.Number),
                    StumpPercents = Stumps(source.Stumps, stump => (byte)Math.Round((stump.Above ?? 0f) * 100f))
                },
                InitialAmounts = new ReadOnlyDictionary<C3ResourceKind, IReadOnlyList<C3AmountBand>>(amounts),
                FoodPerUnit = source.FoodPerUnit,
                FieldHitPoints = source.FieldHitPoints,
                Sowing = new C3SowingRule(source.Sowing.Rows, source.Sowing.Spacing, source.Sowing.Yaw, source.Sowing.StageSeconds,
                    source.Sowing.RegrowSeconds),
                CaptureRadius = source.CaptureRadius,
                ProtectionRadius = source.ProtectionRadius,
                BlockShotRadius = source.BlockShotRadius,
                OverwhelmingCaptors = Array.AsReadOnly((int[])(source.OverwhelmingCaptors ?? Array.Empty<int>()).Clone()),
                BuildingCaptureKeepChance = source.BuildingCaptureKeepChance,
                CaptureKeepChances = new ReadOnlyDictionary<C3ObjectUsage, float>(keep),
                ExpensiveCannonsFactor = source.ExpensiveCannonsFactor,
                ExpensiveMercenariesFactor = source.ExpensiveMercenariesFactor,
                MercenaryPriceCap = source.MercenaryPriceCap,
                PriceCap = source.PriceCap,
                ProgressPerConstructHit = source.ProgressPerConstructHit,
                ConstructHitBuildTime = source.ConstructHitBuildTime,
                RepairHitPoints = source.RepairHitPoints,
                SquadHoldSeconds = source.SquadHoldSeconds,
                SquadDismissShare = source.SquadDismissShare,
                Bridge = Bridge(source.Bridge),
                Balloon = new C3BalloonLaunchRule("c3.object:" + source.Balloon.Object, source.Balloon.RingStep,
                    source.Balloon.AngleStep, source.Balloon.DriftAfter, source.Balloon.Tries, source.Balloon.GiveUpAngle,
                    source.Balloon.ProbeSize),
                Mortars = Mortars(source.Mortars),
                ShortageOdds = ShortageOdds(source.ShortageOdds),
                FriendlyFire = FriendlyFire(source.FriendlyFire),
                Interface = looks is { } shown ? Interface(shown) : new C3InterfaceLooks(),
                OfficerSearchRadius = source.OfficerSearchRadius,
                MeleeAttackRadius = source.MeleeAttackRadius,
                TransportOpenSeconds = source.TransportOpenSeconds,
                ShipAshoreCheckSeconds = source.ShipAshoreCheckSeconds,
                ShipConstructionRoll = source.ShipConstructionRoll,
                PlayerCheckSeconds = source.PlayerCheckSeconds,
                FishingRoamRadius = source.FishingRoamRadius,
                FishingUnloadDistance = source.FishingUnloadDistance,
                InfiniteOrderFoodReserve = source.InfiniteOrderFoodReserve,
                MarketAiRole = source.MarketAiRole,
                ResourceIncomeDivisor = source.ResourceIncomeDivisor,
                LowResourceNotice = source.LowResourceNotice,
                UnpaidShotWaitSeconds = source.UnpaidShotWaitSeconds,
                LandMoveBrush = Brush(source.LandMoveBrush),
                WaterMoveBrush = Brush(source.WaterMoveBrush),
                WallBreachRadius = source.WallBreachRadius,
                GateNeighborRadius = source.GateNeighborRadius,
                MercenaryNation = source.MercenaryNation ?? "",
                VisionBase = source.VisionBase,
                VisionPerLevel = source.VisionPerLevel,
                UnitCollisionRadius = source.UnitCollisionRadius,
            };
            var bad = new List<string>();
            void Require(bool valid, string name, object value)
            {
                if (!valid) bad.Add($"{name} = {value}");
            }
            Require(rules.Gathering.OtherWorkers > 0, "gathering_workers", rules.Gathering.OtherWorkers);
            Require(rules.Gathering.OtherTargeters > 0, "gathering_targeters", rules.Gathering.OtherTargeters);
            Require(rules.FieldHitPoints > 0, "field_hit_points", rules.FieldHitPoints);
            Require(rules.Sowing.Rows > 0 && rules.Sowing.Spacing > 0 && rules.Sowing.StageSeconds > 0 && rules.Sowing.RegrowSeconds > 0 &&
                !string.IsNullOrEmpty(source.Sowing.Field), "sowing", rules.Sowing.Rows);
            Require(rules.CaptureRadius > 0, "capture_radius", rules.CaptureRadius);
            Require(rules.ProtectionRadius > 0, "protection_radius", rules.ProtectionRadius);
            Require(rules.BlockShotRadius >= 0, "block_shot_radius", rules.BlockShotRadius);
            Require(rules.ExpensiveCannonsFactor > 0, "expensive_cannons_factor", rules.ExpensiveCannonsFactor);
            Require(rules.ExpensiveMercenariesFactor > 0, "expensive_mercenaries_factor", rules.ExpensiveMercenariesFactor);
            Require(rules.MercenaryPriceCap > 0, "mercenary_price_cap", rules.MercenaryPriceCap);
            Require(rules.PriceCap > 0, "price_cap", rules.PriceCap);
            Require(rules.ProgressPerConstructHit > 0, "progress_per_construct_hit", rules.ProgressPerConstructHit);
            Require(rules.ConstructHitBuildTime > 0, "construct_hit_build_time", rules.ConstructHitBuildTime);
            Require(rules.RepairHitPoints >= 0, "repair_hit_points", rules.RepairHitPoints);
            Require(rules.SquadHoldSeconds > 0, "squad_hold_seconds", rules.SquadHoldSeconds);
            Require(rules.OfficerSearchRadius > 0, "officer_search_radius", rules.OfficerSearchRadius);
            Require(rules.TransportOpenSeconds >= 0, "transport_open_seconds", rules.TransportOpenSeconds);
            Require(rules.ShipAshoreCheckSeconds > 0, "ship_ashore_check_seconds", rules.ShipAshoreCheckSeconds);
            Require(float.IsFinite(rules.ShipConstructionRoll), "ship_construction_roll", rules.ShipConstructionRoll);
            Require(rules.PlayerCheckSeconds > 0, "player_check_seconds", rules.PlayerCheckSeconds);
            Require(rules.FishingRoamRadius > 0, "fishing_roam_radius", rules.FishingRoamRadius);
            Require(rules.FishingUnloadDistance > 0, "fishing_unload_distance", rules.FishingUnloadDistance);
            Require(rules.InfiniteOrderFoodReserve >= 0, "infinite_order_food_reserve", rules.InfiniteOrderFoodReserve);
            Require(rules.ResourceIncomeDivisor > 0, "resource_income_divisor", rules.ResourceIncomeDivisor);
            Require(rules.UnpaidShotWaitSeconds > 0, "unpaid_shot_wait_seconds", rules.UnpaidShotWaitSeconds);
            Require(rules.LandMoveBrush.MaxLineWidth > 0, "land_move_brush.max_line_width", rules.LandMoveBrush.MaxLineWidth);
            Require(rules.WaterMoveBrush.MaxLineWidth > 0, "water_move_brush.max_line_width", rules.WaterMoveBrush.MaxLineWidth);
            Require(rules.WallBreachRadius >= 0, "wall_breach_radius", rules.WallBreachRadius);
            Require(rules.GateNeighborRadius > 0, "gate_neighbor_radius", rules.GateNeighborRadius);
            Require(rules.MercenaryNation.Length > 0, "mercenary_nation", rules.MercenaryNation);
            Require(rules.VisionBase >= 0 && rules.VisionPerLevel >= 0, "vision_base", rules.VisionBase);
            Require(source.HeadshotChance >= 0 && source.HeadshotChance <= 1, "headshot_chance", source.HeadshotChance);
            Require(!string.IsNullOrEmpty(source.Balloon.Object), "balloon.object", source.Balloon.Object);
            Require(source.Balloon.RingStep > 0 && source.Balloon.Tries >= 0 && source.Balloon.ProbeSize > 0,
                "balloon", $"{source.Balloon.RingStep}, {source.Balloon.Tries}, {source.Balloon.ProbeSize}");
            if (bad.Count > 0)
                throw new InvalidDataException(
                    $"The gameplay data's rules are missing or out of range: {string.Join(", ", bad)}.");
            return rules;
        }

        // The preset rules' and map settings' rows, each list with unique ids
        // and, for a rule, one default; every start names a start option.
        // The generators are those the addons' entries registered; a
        // match's catalogs hold none.
        internal static C3MatchPresets Presets(C3GameplayData data, C3GeneratorDefinition[]? generators = null)
        {
            C3MatchPresetData source = data.Presets;
            IReadOnlyList<C3MatchContentPreset> content = ContentPresets(data);
            var presets = new C3MatchPresets(
                Rule("starting-units", source.StartOptions, row => row.Default,
                    row => new C3StartPreset(row.Id, row.Label, row.Peasants)),
                Rule("resources", source.Resources, row => row.Default, row =>
                    Enum.IsDefined(typeof(C3ResourcePresetKind), row.Kind) && row.Amount >= 0
                        ? new C3ResourcePreset(row.Id, row.Label, row.Kind, row.Amount)
                        : throw new InvalidDataException($"Starting resources '{row.Id}' are invalid.")),
                Rule("peace-time", source.PeaceTimes, row => row.Default, row => Duration(row.Id, row.Label, row.Minutes)),
                Rule("time-limit", source.TimeLimits, row => row.Default, row => Duration(row.Id, row.Label, row.Minutes)),
                Rule("limit", source.PopulationLimits, row => row.Default, row => row.Units is >= 0 and <= C3MatchRules.MaximumWorldObjects
                    ? new C3PopulationPreset(row.Id, row.Label, row.LabelValue, row.Units, row.NoHousing)
                    : throw new InvalidDataException($"Population limit '{row.Id}' is out of range.")),
                Rule("game-speed", source.Speeds, row => row.Default, row => C3MatchSpeeds.IsValid(row.Speed)
                    ? new C3SpeedPreset(row.Id, row.Label, row.Speed, row.Default)
                    : throw new InvalidDataException($"Game speed '{row.Id}' is out of range.")),
                Generators(generators ?? Array.Empty<C3GeneratorDefinition>()), content, ContentSelects(data, content),
                source.StartPeasants.Count > 0 && source.StartPeasants.Spacing > 0 && source.StartPeasants.Jitter >= 0
                    ? new C3StartPeasants(source.StartPeasants.Count, source.StartPeasants.Spacing, source.StartPeasants.Jitter)
                    : throw new InvalidDataException("The start peasants need a count and a spacing."));
            foreach (C3StartDefinition start in data.Starts)
                if (presets.StartOptions.Find(start.Option ?? string.Empty) == null)
                    throw new InvalidDataException($"A start names the unknown start option '{start.Option}'.");
            return presets;
        }

        // From the gameplay data, so the menus have them before any catalog
        // builds (C3MatchPresets.Content): the original's options that only
        // banned, for every nation.
        private static IReadOnlyList<C3MatchContentPreset> ContentPresets(C3GameplayData data)
        {
            var presets = new List<C3MatchContentPreset>();
            foreach (C3ContentPresetRow row in data.Presets.Content ?? Array.Empty<C3ContentPresetRow>())
            {
                if (string.IsNullOrEmpty(row.Key) || presets.Any(preset => preset.Key == row.Key))
                    throw new InvalidDataException($"The content preset '{row.Key}' has no key or two rows.");
                presets.Add(new C3MatchContentPreset(row.Key,
                    (row.Objects ?? Array.Empty<string>()).Select(C3MatchContentPreset.All),
                    (row.Research ?? Array.Empty<string>()).Select(C3MatchContentPreset.All)));
            }
            return presets;
        }

        private static IReadOnlyList<C3ContentSelect> ContentSelects(C3GameplayData data,
            IReadOnlyList<C3MatchContentPreset> content)
        {
            C3ContentSelect[] selects = (data.Presets.ContentSelects ?? Array.Empty<C3ContentSelectRow>())
                .Select(row => new C3ContentSelect(row.Key, row.Label, (row.Values ?? Array.Empty<C3ContentSelectValueRow>())
                    .Select(value => new C3ContentSelectValue(value.Id, value.Label, value.Bans ?? Array.Empty<string>()))
                    .ToArray()))
                .ToArray();
            C3ContentSelects.Check(selects, content);
            return selects;
        }

        private static C3DurationPreset Duration(string id, string label, int minutes) => minutes >= 0
            ? new C3DurationPreset(id, label, minutes)
            : throw new InvalidDataException($"'{id}' lasts a negative time.");

        // What an integer field may list: its values are offered one by one.
        private const int MaximumIntegerValues = 256;

        // The generators with their schemas checked: ids unique, every
        // field with values and a default it takes, no field taking a key of
        // the game's own. A field that allows Random lists the game's Random
        // first; no value takes its id.
        private static IReadOnlyList<C3Generator> Generators(C3GeneratorDefinition[] rows)
        {
            var generators = new List<C3Generator>();
            foreach (C3GeneratorDefinition row in rows)
            {
                if (string.IsNullOrEmpty(row.Id) || generators.Any(other => other.Id == row.Id))
                    throw new InvalidDataException($"A map generator's id '{row.Id}' is empty or taken.");
                var fields = new List<C3SettingField>();
                foreach (C3SettingFieldRow field in row.Fields ?? Array.Empty<C3SettingFieldRow>())
                {
                    if (string.IsNullOrEmpty(field.Id) || C3MapSettings.Reserved(field.Id) || field.Id == C3Generator.Key ||
                        fields.Any(other => other.Id == field.Id))
                        throw new InvalidDataException($"The map generator '{row.Id}' has a setting '{field.Id}' whose id is empty or taken.");
                    var values = new List<C3SettingChoice>();
                    switch (field.Kind)
                    {
                        case C3SettingKind.Choice:
                            foreach (C3SettingChoiceRow choice in field.Choices ?? Array.Empty<C3SettingChoiceRow>())
                                values.Add(!string.IsNullOrEmpty(choice.Id) && choice.Id != C3SettingField.Random &&
                                    values.All(other => other.Id != choice.Id)
                                    ? new C3SettingChoice(choice.Id, choice.Label ?? choice.Id, choice.LabelValue, choice.Value,
                                        field.Random && !choice.NoRandom, Limits(choice.Limits))
                                    : throw new InvalidDataException(
                                        $"The setting '{field.Id}' of '{row.Id}' has a value '{choice.Id}' whose id is empty or taken."));
                            break;
                        case C3SettingKind.Integer:
                            if (field.Step <= 0 || field.Maximum < field.Minimum ||
                                ((long)field.Maximum - field.Minimum) / field.Step >= MaximumIntegerValues)
                                throw new InvalidDataException($"The setting '{field.Id}' of '{row.Id}' has no usable range.");
                            for (long value = field.Minimum; value <= field.Maximum; value += field.Step)
                            {
                                string text = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                                values.Add(new C3SettingChoice(text, text, null, value, field.Random));
                            }
                            break;
                        case C3SettingKind.Toggle:
                            values.Add(new C3SettingChoice(C3SettingField.Off, "@ui.cheats.off", null, 0, field.Random));
                            values.Add(new C3SettingChoice(C3SettingField.On, "@ui.cheats.on", null, 1, field.Random));
                            break;
                        default:
                            throw new InvalidDataException($"The setting '{field.Id}' of '{row.Id}' is of no known kind.");
                    }

                    if (values.Count == 0) throw new InvalidDataException($"The setting '{field.Id}' of '{row.Id}' offers no value.");
                    string chosen = string.IsNullOrEmpty(field.Default) ? values[0].Id : field.Default;
                    if (field.Random)
                    {
                        if (values.All(value => !value.Drawn))
                            throw new InvalidDataException($"The setting '{field.Id}' of '{row.Id}' allows Random and has no value to draw.");
                        values.Insert(0, C3SettingField.RandomChoice);
                    }
                    var made = new C3SettingField(field.Id, field.Label ?? field.Id, field.Kind, values, chosen);
                    if (!made.Accepts(chosen))
                        throw new InvalidDataException($"The setting '{field.Id}' of '{row.Id}' defaults to '{chosen}', which it does not offer.");
                    fields.Add(made);
                }

                // A limit names the player count or another field of the
                // generator, and leaves that field something to take.
                var generator = new C3Generator(row.Id, string.IsNullOrEmpty(row.Label) ? row.Id : row.Label, fields, Limits(row.Limits),
                    (row.MoreStarts ?? Array.Empty<C3GeneratorAddonRow>())
                    .Select(addon => new C3GeneratorAddon(addon.Id ?? string.Empty, addon.Name ?? addon.Id ?? string.Empty)).ToArray());
                foreach (C3SettingLimit limit in generator.Limits.Concat(fields.SelectMany(field => field.Values).SelectMany(value => value.Limits)))
                {
                    C3SettingField? limited = generator.Find(limit.Field);
                    bool takes = limit.Field == C3SettingLimit.Players
                        ? Enumerable.Range(1, 8).Any(count => limit.Allows(count))
                        : limited != null && limited.Values.Any(value => !value.IsRandom && limit.Allows(value.Value));
                    if (!takes)
                        throw new InvalidDataException($"A limit of '{row.Id}' on '{limit.Field}' names no field or leaves it no value.");
                }
                generators.Add(generator);
            }

            return generators;
        }

        private static C3SettingLimit[] Limits(C3SettingLimitRow[]? rows) => (rows ?? Array.Empty<C3SettingLimitRow>())
            .Select(limit => new C3SettingLimit(limit.Field ?? string.Empty, limit.Minimum, limit.Maximum)).ToArray();

        private static C3PresetList<T> Rule<TRow, T>(string key, TRow[] rows, Func<TRow, bool>? isDefault, Func<TRow, T> map)
            where T : C3MatchPreset
        {
            var mapped = new T[rows.Length];
            int defaultIndex = -1;
            for (int index = 0; index < rows.Length; index++)
            {
                T row = map(rows[index]);
                if (string.IsNullOrEmpty(row.Id) || !C3MatchRules.IsPresetId(row.Id) || string.IsNullOrEmpty(row.Label) ||
                    Array.Exists(mapped, other => other?.Id == row.Id))
                    throw new InvalidDataException($"'{key}' has a row without a label or with an id that is invalid or taken: '{row.Id}'.");
                mapped[index] = row;
                if (isDefault?.Invoke(rows[index]) != true) continue;
                if (defaultIndex >= 0) throw new InvalidDataException($"'{key}' has two defaults.");
                defaultIndex = index;
            }
            if (isDefault != null && defaultIndex < 0) throw new InvalidDataException($"'{key}' has no default.");
            return new C3PresetList<T>(key, mapped, defaultIndex);
        }

        private static C3MarketDefinition Market(C3GameplayData data)
        {
            var rows = data.Rules.Market.OrderBy(row => row.Resource).ToArray();
            if (rows.Length != C3MarketRates.ResourceCount || rows.Where((row, index) => (int)row.Resource != index).Any())
                throw new InvalidDataException("Native market must name each resource exactly once.");
            try
            {
                return new C3MarketDefinition(rows.Select(row => row.BuyMinimum).ToArray(),
                    rows.Select(row => row.BuyDefault).ToArray(), rows.Select(row => row.BuyMaximum).ToArray(),
                    rows.Select(row => row.SellMinimum).ToArray(), rows.Select(row => row.SellDefault).ToArray(),
                    rows.Select(row => row.SellMaximum).ToArray(), data.Rules.MarketTradeWeight,
                    data.Rules.MarketRecoveryPerSecond);
            }
            catch (ArgumentException exception) { throw new InvalidDataException("Invalid exported market.", exception); }
        }

        private static bool HasCombatGeometry(C3ObjectDefinition source) =>
            source.IsBuilding || source.Death.ExplosionMedium == C3ExplosionMedium.Ship;

        // Once per object name, from its first object. Each parses its
        // object's meshes, most of a catalog build when done one at a time.
        private static Dictionary<string, C3CombatGeometry?> CombatGeometry(
            IReadOnlyList<C3ObjectDefinition> sourceObjects, C3ObjectCatalog objects)
        {
            C3ObjectDefinition[] sources = sourceObjects.Where(HasCombatGeometry)
                .GroupBy(source => source.Alias, StringComparer.OrdinalIgnoreCase)
                .Select(named => named.First()).ToArray();
            var resolved = new C3CombatGeometry?[sources.Length];
            try
            {
                // The menu preloads while it shows: a core stays free for its frames.
                var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) };
                Parallel.For(0, sources.Length, options, index => resolved[index] = CombatGeometry(sources[index], objects));
            }
            catch (AggregateException exception)
            {
                ExceptionDispatchInfo.Capture(exception.InnerExceptions[0]).Throw();
            }

            var geometry = new Dictionary<string, C3CombatGeometry?>(StringComparer.OrdinalIgnoreCase);
            for (int index = 0; index < sources.Length; index++) geometry.Add(sources[index].Alias, resolved[index]);
            return geometry;
        }

        private static C3CombatGeometry? CombatGeometry(C3ObjectDefinition source, C3ObjectCatalog objects)
        {
            if (!source.IsWall) return objects.ResolveCombatGeometry(source.Alias, source.IsBuilding);
            objects.LogMissingCombatMesh(source.Alias,
                "abstract wall/gate ID; using sprite meshes, with the legacy sphere when no sprite hull exists");
            var variants = new C3CombatGeometry?[C3WallLayout.SpriteCount];
            for (int sprite = 0; sprite < variants.Length; sprite++)
            {
                if (!objects.IsWallSprite(sprite) ||
                    (sprite >= C3WallLayout.GateSpriteFirst) != source.IsGate) continue;
                variants[sprite] = objects.ResolveCombatGeometry(
                    $"{source.Alias}_{objects.WallVariation(sprite):00}", true);
            }
            return new C3CombatGeometry(default, default,
                Array.Empty<Unity.Mathematics.float3>(), variants);
        }

        private static C3ExplosionCatalog Explosions(C3GameplayData data)
        {
            var source = data.Rules.Explosions;
            if (source.MaximumSimulatedPoints <= 0 || source.FragmentMinimumSeconds <= 0 ||
                source.FragmentMaximumSeconds < source.FragmentMinimumSeconds || source.FragmentMaximumDistance <= 0 ||
                source.TargetLimitRadius <= 0 || source.DeathCellChance <= 0 || source.DeathCellChance > 1 ||
                source.ShipEmissionCount <= 0 || source.CellSize <= 0)
                throw new InvalidDataException("Native explosion parameters are missing or invalid.");
            var projectiles = data.Projectiles;
            var building = source.BuildingDebris.Select(node => node.Index).ToArray();
            var ship = source.ShipDebris.Select(node => node.Index).ToArray();
            if (building.Length == 0 || ship.Length == 0)
                throw new InvalidDataException("Native death explosion lists are missing.");
            var graph = new C3ProjectileGraphBuilder(projectiles, data.SoundCues).BuildRoots(building.Concat(ship));
            var indices = graph.Select((node, index) => (node.Sid, index)).ToDictionary(entry => entry.Sid, entry => entry.index);
            var parameters = new C3ExplosionParameters
            {
                MaximumSimulatedPoints = source.MaximumSimulatedPoints,
                FragmentMinimumSeconds = source.FragmentMinimumSeconds,
                FragmentMaximumSeconds = source.FragmentMaximumSeconds,
                FragmentMaximumDistance = source.FragmentMaximumDistance,
                FragmentMean = source.FragmentMean,
                FragmentStandardDeviation = source.FragmentStandardDeviation,
                FragmentGaussianClamp = source.FragmentGaussianClamp,
                TargetLimitRadius = source.TargetLimitRadius,
                DeathCellChance = source.DeathCellChance,
                CellSize = source.CellSize,
                QuarterOffset = source.QuarterOffset,
                QuarterStride = source.QuarterStride,
                DeathBaseHeight = source.DeathBaseHeight,
                DeathHeightOffset = source.DeathHeightOffset,
                DeathHeightScale = source.DeathHeightScale,
                DeathDepthHeightScale = source.DeathDepthHeightScale,
                ShipEmissionCount = source.ShipEmissionCount,
                ShipOffset = source.ShipOffset,
                ShipSpread = source.ShipSpread,
                ShipHeight = source.ShipHeight,
            };
            return new C3ExplosionCatalog(parameters, graph,
                building.Select(id => indices[projectiles[id].Id]).ToArray(),
                ship.Select(id => indices[projectiles[id].Id]).ToArray(),
                string.IsNullOrEmpty(source.DeathFlash)
                    ? throw new InvalidDataException("The explosion rules name no death flash.") : source.DeathFlash);
        }

        private static C3SoundLibrary Sounds(IReadOnlyList<C3SoundCueDefinition> source)
        {
            List<C3LibrarySound> sounds = new(source.Count);
            foreach (C3SoundCueDefinition sound in source)
            {
                string[] names = sound.Variants
                    .Select(variant => variant?.Trim().ToLowerInvariant() ?? string.Empty)
                    .ToArray();
                if (names.Any(string.IsNullOrEmpty))
                    throw new InvalidDataException($"Sound cue '{sound.Id}' names an empty variant.");
                sounds.Add(new C3LibrarySound(sound.Id, sound.Loudness, sound.FootstepVolume ?? 1f,
                    Array.AsReadOnly(names)));
            }

            return C3SoundLibrary.Create(sounds);
        }

        private static C3FormationCatalog BuildFormations(C3GameplayData data)
        {
            C3FormationDefinition[] shapes = data.Formations;
            // 0 is no formation and 1 a lone unit; the shapes follow.
            const int firstShapeId = 2;
            var definitions = new List<C3Formation>(shapes.Length);
            for (int shape = 0; shape < shapes.Length; shape++)
            {
                C3FormationDefinition source = shapes[shape];
                C3FormationCell[] cells = source.Cells;
                var slots = new C3FormationSlot[cells.Length];
                var coordinates = new HashSet<(int Row, int Column)>();
                int officers = 0;
                for (int index = 0; index < cells.Length; index++)
                {
                    C3FormationCell cell = cells[index];
                    if (cell.Officer)
                    {
                        officers++;
                    }

                    if (cell.Row < 0 || cell.Row >= source.Height ||
                        cell.Column < 0 || cell.Column >= source.Width ||
                        !coordinates.Add((cell.Row, cell.Column)))
                    {
                        throw new InvalidDataException(
                            $"Formation '{source.Id}' has invalid slot coordinates.");
                    }

                    slots[index] = new C3FormationSlot(
                        cell.Column,
                        cell.Row,
                        cell.Officer);
                }

                if (source.Symmetry is < 0 or > 1 || cells.Length == officers)
                {
                    throw new InvalidDataException(
                        $"Formation '{source.Id}' has invalid dimensions.");
                }

                definitions.Add(new C3Formation(
                    firstShapeId + shape,
                    source.Id,
                    source.Symmetry,
                    source.BonusDamage,
                    source.BonusShield,
                    source.BonusDamageHold,
                    source.BonusShieldHold,
                    cells.Length - officers,
                    officers,
                    source.Width,
                    source.Height,
                    slots));
            }

            // The original identifies leaders by country profile, including cavalry/artillery.
            var recruitments = new List<C3FormationRecruitment>();
            foreach (C3NationDefinition nation in data.Nations)
            {
                foreach (C3Recruitment source in nation.Recruitment)
                {
                    string officer = data.Objects[source.Officer.Index].Alias;
                    var unitSids = new string[source.Units.Length];
                    var knownUnits = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int index = 0; index < unitSids.Length; index++)
                    {
                        unitSids[index] = data.Objects[source.Units[index].Index].Alias;
                        if (!knownUnits.Add(unitSids[index]))
                        {
                            throw new InvalidDataException(
                                $"Formation recruitment '{nation.Id}/{officer}' names a unit twice.");
                        }
                    }

                    var formationMasks = new List<int[]>();
                    var knownFormations = new HashSet<int>();
                    foreach (C3FormationSet type in source.Formations)
                    {
                        int[] formationIds = type.Shapes.Select(mask => firstShapeId + mask.Index).ToArray();
                        if (!formationIds.All(knownFormations.Add))
                        {
                            throw new InvalidDataException(
                                $"Formation recruitment '{nation.Id}/{officer}' names a formation twice.");
                        }

                        formationMasks.Add(formationIds);
                    }

                    recruitments.Add(new C3FormationRecruitment(
                        nation.Id,
                        officer,
                        source.Drummer.HasValue ? data.Objects[source.Drummer.Index].Alias : string.Empty,
                        unitSids,
                        formationMasks.ToArray()));
                }
            }

            return new C3FormationCatalog(definitions, recruitments);
        }

        internal static void ValidateData(
            C3GameplayData data)
        {
            C3InterfaceData.Validate(data.Rules);
            if (data.Nations.Length == 0 ||
                data.Objects.Length == 0 ||
                data.Projectiles.Length == 0 ||
                data.SoundCues.Length == 0 ||
                data.Formations.Length == 0)
            {
                throw new InvalidDataException(
                    "The gameplay data lacks a section.");
            }
            // The editor starts with the most and Random draws among them.
            if (data.Presets.Resources == null || !data.Presets.Resources.Any(row => row.Kind == C3ResourcePresetKind.Amount))
                throw new InvalidDataException("The starting resources have no fixed amount.");
        }

        private static void ValidateObject(C3ObjectDefinition source)
        {
            if (string.IsNullOrWhiteSpace(source.Alias) ||
                source.Health.HitPoints < 0 ||
                source.Economy.Score < 0 ||
                source.Health.Shield < 0 ||
                !float.IsFinite(source.Economy.BuildTime) ||
                source.Economy.BuildTime <= 0f ||
                !float.IsFinite(source.Radius) ||
                source.Radius < 0f ||
                source.Building is { Housing: < 0 } ||
                source.Artillery is { Type: < 0 } ||
                !float.IsFinite(source.Combat.SearchRadius) ||
                source.Combat.SearchRadius < 0f ||
                source.Vision < 0 ||
                source.Mover is { } mover && !float.IsFinite(mover.WalkAnimationRate) ||
                !float.IsFinite(source.Combat.TurnRate) ||
                source.Combat.TurnRate <= 0f ||
                source.IsBuilding != source.Building.HasValue ||
                (source.Kind == C3GameplayMovementClassification.Mover) != source.Mover.HasValue ||
                source.Mine.HasValue != (source.Usage == C3ObjectUsage.Mine) ||
                source.Ship.HasValue && (source.Medium != C3ObjectMedium.Water || !source.Mover.HasValue))
            {
                throw new InvalidDataException(
                    $"Definition '{source.Id}' of {source.Package} is invalid.");
            }
        }

        // The ferry's last exit point, which the original turns to the
        // ferry's heading; stock points lie on the original's X axis.
        private static float LandingDistance(string sid, C3ObjectCatalog objects)
        {
            foreach (C3ConstructionAssetMetadata asset in objects.ConstructionAssetMetadata)
            {
                if (!string.Equals(asset.ObjectSid, sid, StringComparison.OrdinalIgnoreCase)) continue;
                if (asset.ExitPoints.Count == 0) break;
                return asset.ExitPoints[asset.ExitPoints.Count - 1].x;
            }

            throw new InvalidDataException($"Transport '{sid}' has no objcustom exit point.");
        }

        // The original hands the engine floor(base + per level * vision), the
        // rules' vision base and step, as the fog sight radius. GetFOWLOSData
        // reads radius minus distance in world units: a ferry (vision 1,
        // radius 24) on ukrmis1 is visible to 23.75 units and nothing beyond.
        internal static float VisionRadius(int vision, C3GameRules rules) =>
            MathF.Floor(rules.VisionBase + rules.VisionPerLevel * vision);

        // What artillery a depot holds, by type.
        private static int[] ArtilleryCapacity(C3ObjectDefinition source)
        {
            int[] capacity = source.Building?.ArtilleryCapacity ?? Array.Empty<int>();
            if (capacity.Any(value => value < 0))
                throw new InvalidDataException($"Definition '{source.Id}' holds a negative count of artillery.");
            return capacity;
        }
    }
}
