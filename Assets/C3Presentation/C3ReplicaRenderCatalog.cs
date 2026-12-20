// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using C3Gameplay;
using C3Decals;
using C3Terrain;
using C3Objects;
using C3Runtime;
using C3World;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Rendering;
using C3Replication;

namespace C3Presentation
{
    internal sealed class C3ReplicaRenderCatalog : IDisposable
    {
        private readonly string gameRoot;
        private readonly string mapPath;
        private readonly C3ObjectCatalog objectCatalog;
        // What the gameplay data says of scenery by its names.
        internal C3Scenery Scenery => objectCatalog.Scenery;
        internal C3ShipCatalog Ships => objectCatalog.Ships;
        internal C3AnimationNames AnimationNames => objectCatalog.AnimationNames;
        internal readonly C3ObjectVisualResolver visualResolver;
        private readonly C3NationUnitCatalog gameplayCatalog;
        private readonly C3ObjectSeason objectSeason;
        private readonly Shader objectShader;
        private readonly EntitiesGraphicsSystem graphics;
        private readonly Dictionary<ulong, C3ReplicaRenderTemplate> initial = new();
        private readonly Dictionary<ulong, PlayerSlotId> initialOwners = new();
        // The map record of each genesis object: a new owner's template keeps
        // its scale and tilt.
        private readonly Dictionary<ulong, C3MapObjectRecord> initialRecords = new();
        internal readonly Dictionary<DynamicTemplateKey, C3ReplicaRenderTemplate>
            dynamic = new();
        private readonly Dictionary<byte, C3ReplicaRenderTemplate> stumps = new();
        private readonly Dictionary<(byte Variant, Vector3 Scale, byte Season), C3ReplicaRenderTemplate> scaledStumps = new();
        // The season each genesis object's template was prepared for.
        private readonly Dictionary<ulong, C3ObjectSeason> initialSeasons = new();
        // Entities drawn with another season's template while the one of the
        // ground they stand on prepares; the presentation binds them again
        // once Resolve no longer adds them (C3ReplicaEntitiesGraphicsSystem).
        internal readonly HashSet<Entity> Provisional = new();
        private readonly Dictionary<C3FieldVisualStage, C3ReplicaRenderTemplate>
            fields = new();
        internal readonly List<C3RenderResourceGroup> resources = new();
        internal C3ReplicaRenderTemplate? GrownField =>
            fields.TryGetValue(C3FieldVisualStage.Mature, out C3ReplicaRenderTemplate field) ? field : null;
        private (float3 Hinge, float3 Tip)? ferryLadderPose;
        private bool ferryLadderPoseRead;
        private C3ObjectRenderResources? looseResources;
        private readonly HashSet<string> shipDummyFailures = new(StringComparer.OrdinalIgnoreCase);
        // The original's buoy model.
        private string Buoy => objectCatalog.Assets.NamedValue("buoy");
        private bool buoyFailed;
        private (quaternion[] Frames, float FrameSeconds)? buoyRock;
        private readonly Dictionary<string, (quaternion[] Frames, float FrameSeconds)?> shipRocks =
            new(StringComparer.OrdinalIgnoreCase);
        internal readonly C3DynamicTemplateQueue requests = new();
        private readonly C3GroundProjection ground;
        private readonly C3ConstructionCatalog constructionCatalog;
        private readonly Dictionary<string, C3BuildingDecalTemplate> buildingDecals = new();
        // Buildings whose decal the library lacks (C3DecalCatalog.Has).
        private readonly HashSet<string> decalless = new();
        private C3DecalCatalog? decalCatalog;

        private readonly C3Process process;

        // The native mesh copies this match's selection picks run on.
        internal C3PickMeshes.Resident Picks { get; } = new();

        internal C3ReplicaRenderCatalog(
            C3Process process,
            string sourceGameRoot,
            string sourceMapPath,
            C3ObjectCatalog sourceObjectCatalog,
            C3ObjectVisualResolver sourceVisualResolver,
            C3NationUnitCatalog sourceGameplayCatalog,
            C3ConstructionCatalog sourceConstructionCatalog,
            C3GroundProjection sourceGround,
            C3ObjectSeason sourceObjectSeason,
            Shader sourceObjectShader,
            EntitiesGraphicsSystem entitiesGraphics)
        {
            this.process = process;
            gameRoot = !string.IsNullOrWhiteSpace(sourceGameRoot)
                ? sourceGameRoot
                : throw new ArgumentException(
                    "The game root is empty.",
                    nameof(sourceGameRoot));
            mapPath = !string.IsNullOrWhiteSpace(sourceMapPath)
                ? sourceMapPath
                : throw new ArgumentException(
                    "The map path is empty.",
                    nameof(sourceMapPath));
            objectCatalog = sourceObjectCatalog;
            visualResolver = sourceVisualResolver;
            gameplayCatalog = sourceGameplayCatalog;
            constructionCatalog = sourceConstructionCatalog;
            ground = sourceGround;
            objectSeason = sourceObjectSeason;
            objectShader = C3MapObjectBuilder.ResolveShader(sourceObjectShader);
            graphics = entitiesGraphics;
        }

        public static async ValueTask<C3ReplicaRenderCatalog> CreateAsync(
            C3Process process,
            Matrix4x4 parentLocalToWorld,
            string sourceGameRoot,
            string sourceMapPath,
            IReadOnlyList<C3MapObjectRecord> records,
            WorldBootstrap bootstrap,
            C3ObjectCatalog sourceObjectCatalog,
            C3ObjectVisualResolver sourceVisualResolver,
            C3ObjectSeason sourceObjectSeason,
            Shader sourceObjectShader,
            EntitiesGraphicsSystem entitiesGraphics,
            C3GroundProjection sourceGround,
            C3FrameBudget budget,
            CancellationToken cancellationToken,
            Func<Vector3, C3ObjectSeason>? seasonAt = null)
        {
            if (bootstrap == null)
            {
                throw new InvalidDataException(
                    "Object presentation requires a canonical genesis baseline.");
            }
            CanonicalWorldGenesis genesis = bootstrap.Baseline;

            CanonicalWorldBlueprint blueprint = bootstrap.Blueprint;

            C3ReplicaRenderCatalog result = new(
                process,
                sourceGameRoot,
                sourceMapPath,
                sourceObjectCatalog,
                sourceVisualResolver,
                bootstrap.Catalogs.NationUnits,
                bootstrap.Catalogs.Construction,
                sourceGround,
                sourceObjectSeason,
                sourceObjectShader,
                entitiesGraphics);
            PreparationSet preparation = CreatePreparationSet(
                records,
                genesis,
                blueprint.Participants,
                bootstrap.Catalog,
                result.objectSeason,
                result.objectCatalog.Scenery);
            using var timing = C3LoadProfiler.Measure(budget.Progress, "preload/render catalog");
            C3MatchVisualPlan matchVisuals = await Task.Run(() => C3MatchVisualPlan.Build(
                bootstrap.Catalogs, bootstrap.Catalog, blueprint.Participants, sourceVisualResolver, bootstrap.StartRules.Cheats), cancellationToken);
            int matchOffset = preparation.Records.Count;
            List<C3MapObjectRecord> allRecords = new(preparation.Records);
            allRecords.AddRange(matchVisuals.Records);
            string set = C3SharedObjectResources.SetKey(
                blueprint.Participants.Select(participant => participant.CountrySid), result.objectSeason);
            C3ObjectRenderResources? shared = result.objectShader == C3MapObjectBuilder.ResolveShader(null)
                ? await process.ObjectResources.AcquireAsync(process, result.gameRoot, set, budget, cancellationToken, sourceObjectCatalog.Assets)
                : null;
            C3MapObjectBuilder.PreparedMapObjects prepared;
            try
            {
                prepared = await C3MapObjectBuilder.PrepareAsync(
                    process,
                    parentLocalToWorld,
                    result.gameRoot,
                    result.mapPath,
                    allRecords,
                    result.objectShader,
                    result.objectCatalog,
                    result.visualResolver,
                    result.objectSeason,
                    preparation.PlayerIndices,
                    budget,
                    cancellationToken,
                    sharedResources: shared,
                    sharedSet: set,
                    seasonAt: seasonAt);
            }
            catch
            {
                if (shared != null) C3SharedObjectResources.Return(shared);
                throw;
            }

            try
            {
                if (prepared.Objects.Count != allRecords.Count)
                {
                    throw new InvalidDataException(
                        $"Prepared {prepared.Objects.Count} object templates for " +
                        $"{allRecords.Count} presentation records.");
                }

                C3RenderResourceGroup resourceGroup;
                using (C3LoadProfiler.Measure(budget.Progress, "preload/graphics registration"))
                    resourceGroup = await C3RenderResourceGroup.CreateAsync(prepared.Resources,
                        result.graphics, budget, cancellationToken);
                result.resources.Add(resourceGroup);
                for (int index = 0; index < genesis.Entities.Count; index++)
                {
                    C3MapObjectBuilder.ObjectInstance instance =
                        prepared.Objects[index];
                    GenesisEntityDeclaration declaration = genesis.Entities[index];
                    WorldEntityId entityId = declaration.EntityId;
                    C3ReplicaRenderTemplate template = CreateTemplate(
                        result.objectCatalog,
                        resourceGroup,
                        instance);
                    if (!result.initial.TryAdd(
                            entityId.Value,
                            template))
                    {
                        throw new InvalidDataException(
                            $"World entity {entityId} has duplicate render data.");
                    }

                    C3MapObjectRecord record = preparation.Records[index];
                    result.initialRecords.Add(entityId.Value, record);
                    result.initialSeasons.Add(entityId.Value, seasonAt == null || !record.HasSerializedTransform
                        ? result.objectSeason : seasonAt(C3MapObjectBuilder.ToUnityPosition(record.Position)));
                    if (declaration is OwnedGenesisEntityDeclaration owned)
                        result.initialOwners.Add(entityId.Value, owned.Owner);

                }

                for (int index = 0; index < preparation.DynamicKeys.Count; index++)
                {
                    C3ReplicaRenderTemplate template = CreateTemplate(
                        result.objectCatalog,
                        resourceGroup,
                        prepared.Objects[genesis.Entities.Count + index]);
                    result.dynamic.Add(preparation.DynamicKeys[index], template);
                }

                int stumpOffset = genesis.Entities.Count +
                    preparation.DynamicKeys.Count;
                IReadOnlyList<C3Stump> stumpRows = result.objectCatalog.Scenery.Stumps;
                for (int index = 0; index < stumpRows.Count; index++)
                {
                    result.stumps.Add(
                        stumpRows[index].Number,
                        CreateTemplate(
                            result.objectCatalog,
                            resourceGroup,
                            prepared.Objects[stumpOffset + index]));
                }

                int fieldOffset = stumpOffset + stumpRows.Count;
                for (C3FieldVisualStage stage = C3FieldVisualStage.Resting;
                     stage <= C3FieldVisualStage.NearlyDepleted;
                     stage++)
                {
                    result.fields.Add(
                        stage,
                        CreateTemplate(
                            result.objectCatalog,
                            resourceGroup,
                            prepared.Objects[fieldOffset + (int)stage]));
                }

                foreach (C3MatchVisualPlan.Entry entry in matchVisuals.Entries)
                {
                    await budget.YieldIfExceededAsync(cancellationToken);
                    C3MapObjectBuilder.ObjectInstance[] stages = new C3MapObjectBuilder.ObjectInstance[entry.Stages.Length];
                    for (int index = 0; index < stages.Length; index++)
                        stages[index] = prepared.Objects[matchOffset + entry.Stages[index]];
                    C3BuildingDecalTemplate? decal = entry.Decal == null ? null :
                        await result.PrepareBuildingDecalAsync(entry.Decal, budget, cancellationToken);
                    result.dynamic[entry.Key] = CreateTemplate(result.objectCatalog, resourceGroup,
                        prepared.Objects[matchOffset + entry.Record], stages, decal, entry.RollsPose);
                }

                for (int index = 0; index < resourceGroup.Materials.Count; index++)
                {
                    await budget.YieldIfExceededAsync(cancellationToken);
                    if (resourceGroup.Materials[index] != null) resourceGroup.CorpseMaterialId(index);
                }
                await Task.Run(() =>
                {
                    result.TryBuoyRock(out _, out _);
                    result.TryFerryLadderPose(out _);
                    HashSet<string> ships = new(StringComparer.OrdinalIgnoreCase);
                    foreach (C3MapObjectRecord record in matchVisuals.Records)
                        if (result.Ships.Children(record.BaseName).Count != 0 && ships.Add(record.BaseName))
                            result.TryShipRock(record.BaseName, out _, out _);
                }, cancellationToken);

                return result;
            }
            catch
            {
                if (result.resources.Count == 0)
                {
                    C3SharedObjectResources.Return(prepared.Resources);
                }

                result.Dispose();
                throw;
            }
        }

        public int InitialCount => initial.Count;

        // The templates of the map's own objects, one per genesis entity.
        internal IReadOnlyDictionary<ulong, C3ReplicaRenderTemplate> InitialTemplatesById => initial;

        public bool IsInitial(WorldEntityId entityId) =>
            initial.ContainsKey(entityId.Value);

        private static PreparationSet CreatePreparationSet(
            IReadOnlyList<C3MapObjectRecord> sourceRecords,
            CanonicalWorldGenesis genesis,
            IReadOnlyList<WorldParticipant> participants,
            NamedIdCatalog catalog,
            C3ObjectSeason season,
            C3Scenery scenery)
        {
            List<C3MapObjectRecord> records = new(sourceRecords.Count);
            foreach (C3MapObjectRecord record in sourceRecords)
            {
                if (!record.TryGetKind(out C3MapObjectKind kind) ||
                    !C3CanonicalWorldImport.IsPersistentMapObject(record, kind))
                {
                    continue;
                }

                records.Add(record.Started(scenery));
            }

            if (records.Count != genesis.Entities.Count)
            {
                throw new InvalidDataException(
                    "Persistent presentation records and canonical genesis disagree on object count.");
            }

            Dictionary<string, int> playerIndices = new(
                StringComparer.OrdinalIgnoreCase);
            for (int index = 0; index < participants.Count; index++)
            {
                playerIndices.Add(participants[index].DisplayName, participants[index].Color);
            }

            HashSet<DynamicTemplateKey> preparedKeys = new();
            Dictionary<uint, GenesisEntityDeclaration> representatives = new();
            foreach (GenesisEntityDeclaration declaration in genesis.Entities)
            {
                representatives.TryAdd(declaration.ContentId.Value, declaration);
            }

            List<DynamicTemplateKey> dynamicKeys = new();
            foreach (GenesisEntityDeclaration declaration in representatives.Values)
            {
                if (declaration is not OwnedGenesisEntityDeclaration)
                {
                    continue;
                }

                ContentKey contentKey = catalog.Content(declaration.ContentId);
                ParseObjectContentKey(
                    contentKey,
                    out string raceName,
                    out string baseName);
                foreach (bool selectable in new[] { false, true })
                {
                    foreach (WorldParticipant participant in participants)
                    {
                        DynamicTemplateKey key = new(
                            declaration.ContentId.Value,
                            participant.SlotId.Value,
                            selectable,
                            construction: false);
                        if (!preparedKeys.Add(key))
                        {
                            continue;
                        }

                        records.Add(C3MapObjectRecord.Create(
                            serializedIndex: -records.Count - 1,
                            Vector3.zero,
                            Vector3.one,
                            Vector2.up,
                            hasSerializedTransform: false,
                            customName: null,
                            baseName,
                            raceName,
                            participant.DisplayName,
                            isPlayable: selectable,
                            decal: null));
                        dynamicKeys.Add(key);
                    }
                }
            }

            foreach (C3Stump stump in scenery.Stumps)
            {
                records.Add(C3MapObjectRecord.Create(
                    serializedIndex: -records.Count - 1,
                    Vector3.zero,
                    Vector3.one,
                    Vector2.up,
                    hasSerializedTransform: false,
                    customName: null,
                    stump.Model,
                    "env",
                    "neutral",
                    isPlayable: false,
                    decal: null));
            }


            for (C3FieldVisualStage stage = C3FieldVisualStage.Resting;
                 stage <= C3FieldVisualStage.NearlyDepleted;
                 stage++)
            {
                string materialName = FieldMaterial(scenery, stage, season);
                records.Add(C3MapObjectRecord.Create(
                    serializedIndex: -records.Count - 1,
                    Vector3.zero,
                    Vector3.one,
                    Vector2.up,
                    hasSerializedTransform: false,
                    customName: null,
                    scenery.FieldModel,
                    "env",
                    "neutral",
                    isPlayable: false,
                    decal: null,
                    materialNameOverride: materialName));
            }

            return new PreparationSet(records, dynamicKeys, playerIndices);
        }

        public C3ReplicaRenderTemplate? Resolve(
            EntityManager entityManager,
            Entity entity,
            C3ReplicaBootstrap bootstrap)
        {
            WorldEntityId entityId = entityManager.GetComponentData<
                WorldEntityIdentity>(entity).Id;
            Provisional.Remove(entity);
            // An object takes the season of the ground it stands on.
            C3ObjectSeason season = objectSeason;
            if (entityManager.HasComponent<LocalTransform>(entity))
            {
                float3 position = entityManager.GetComponentData<LocalTransform>(entity).Position;
                season = C3EntitiesGraphicsWorldPresentation.ObjectSeasonAt(ground.Heightmap, objectSeason,
                    position.x, position.z);
            }
            byte seasonCode = SeasonCode(season);
            if (entityManager.HasComponent<C3SurfaceResource>(entity))
            {
                byte stumpVariant = entityManager.GetComponentData<
                    C3SurfaceResource>(entity).StumpVariant;
                if (stumpVariant != 0)
                {
                    return Stump(entity, entityId.Value, stumpVariant, season);
                }
            }

            if (entityManager.HasComponent<C3FieldGrowth>(entity))
            {
                C3FieldVisualStage stage = entityManager.GetComponentData<
                    C3FieldGrowth>(entity).VisualStage;
                if (stage == C3FieldVisualStage.Sprouting &&
                    initial.TryGetValue(
                        entityId.Value,
                        out C3ReplicaRenderTemplate initialField) &&
                    initialSeasons[entityId.Value] == season)
                {
                    return initialField;
                }

                return Seasonal(entity, fields[stage], season, (byte)(FieldVisual + (int)stage),
                    () => FieldRecord(stage, season));
            }

            if (TryGetDestroyedStage(entityManager, entity, bootstrap, out _))
            {
                return TryResolveDestroyedTemplate(entityManager, entity, bootstrap, seasonCode);
            }

            if (IsArtilleryWreck(entityManager, entity))
            {
                // The original reloads dead artillery as <basename>_death.
                ContentId wreck = entityManager.GetComponentData<WorldContentReference>(entity).Id;
                PlayerSlotId wreckOwner = entityManager.HasComponent<WorldEntityOwner>(entity)
                    ? entityManager.GetComponentData<WorldEntityOwner>(entity).SlotId
                    : default;
                return RequestSeasonal(entity,
                    new DynamicTemplateKey(wreck.Value, wreckOwner.Value, selectable: false,
                        construction: false, wreck: true, season: seasonCode),
                    wreck, wreckOwner, WorldObjectKind.Unit, null, bootstrap);
            }

            if (initial.TryGetValue(entityId.Value,
                    out C3ReplicaRenderTemplate value) &&
                (!initialOwners.TryGetValue(entityId.Value,
                     out PlayerSlotId initialOwner) ||
                 !entityManager.HasComponent<WorldEntityOwner>(entity) ||
                 entityManager.GetComponentData<WorldEntityOwner>(entity).SlotId ==
                     initialOwner))
            {
                if (initialSeasons[entityId.Value] == season) return value;
                // Painted another season: its map record drawn in that one,
                // the map's template until that is prepared.
                ContentId content = entityManager.GetComponentData<WorldContentReference>(entity).Id;
                PlayerSlotId slot = entityManager.HasComponent<WorldEntityOwner>(entity)
                    ? entityManager.GetComponentData<WorldEntityOwner>(entity).SlotId : default;
                C3ReplicaRenderTemplate? seasoned = RequestTemplate(new DynamicTemplateKey(content.Value, slot.Value,
                        entityManager.HasComponent<WorldEntitySelectable>(entity), false, record: entityId.Value,
                        season: seasonCode), content, slot, entityManager.GetComponentData<WorldEntityType>(entity).Kind,
                    null, bootstrap, C3TemplatePriority.WaitingEntity);
                if (seasoned != null) return seasoned;
                Provisional.Add(entity);
                return value;
            }

            if (bootstrap == null)
            {
                throw new InvalidOperationException(
                    "The replica bootstrap is unavailable.");
            }

            ContentId contentId = entityManager.GetComponentData<
                WorldContentReference>(entity).Id;
            PlayerSlotId owner = entityManager.HasComponent<WorldEntityOwner>(entity)
                ? entityManager.GetComponentData<WorldEntityOwner>(entity).SlotId
                : default;
            bool selectable = entityManager.HasComponent<WorldEntitySelectable>(entity);
            // A map object drawn for a new owner after a capture is built from
            // its own map record, so it keeps that record's scale and tilt.
            DynamicTemplateKey key = new(
                contentId.Value,
                owner.Value,
                selectable,
                DrawsPlacedPose(entityManager, entity, entityId.Value),
                deathStage: 0,
                record: initialRecords.ContainsKey(entityId.Value) ? entityId.Value : 0,
                season: seasonCode);
            return RequestSeasonal(entity, key, contentId, owner,
                entityManager.GetComponentData<WorldEntityType>(entity).Kind, null, bootstrap);
        }

        // A season as template keys hold it: 0 the map's, else the season and one.
        private byte SeasonCode(C3ObjectSeason season) => season == objectSeason ? (byte)0 : (byte)((int)season + 1);

        private C3ObjectSeason SeasonOfCode(byte code) => code == 0 ? objectSeason : (C3ObjectSeason)(code - 1);

        // The first field stage's key (DynamicTemplateKey.Visual) of another season.
        private const byte FieldVisual = 16;

        // A template keyed by season; until it is prepared, the map season's
        // when that one is, drawn provisionally.
        private C3ReplicaRenderTemplate? RequestSeasonal(Entity entity, DynamicTemplateKey key, ContentId content,
            PlayerSlotId owner, WorldObjectKind kind, string? meshName, C3ReplicaBootstrap bootstrap)
        {
            C3ReplicaRenderTemplate? template = RequestTemplate(key, content, owner, kind, meshName, bootstrap,
                C3TemplatePriority.WaitingEntity);
            if (template != null || key.Season == 0 || !dynamic.TryGetValue(key.InMapSeason, out template)) return template;
            Provisional.Add(entity);
            return template;
        }

        // A stump or field in a season, the map season's until it is prepared.
        private C3ReplicaRenderTemplate Seasonal(Entity entity, C3ReplicaRenderTemplate mapSeason, C3ObjectSeason season,
            byte visual, Func<C3MapObjectRecord> record)
        {
            if (season == objectSeason) return mapSeason;
            DynamicTemplateKey key = new(0, 0, false, false, season: SeasonCode(season), visual: visual);
            if (dynamic.TryGetValue(key, out C3ReplicaRenderTemplate template)) return template;
            C3MapObjectRecord source = record();
            requests.Enqueue(key, C3TemplatePriority.WaitingEntity, async (budget, cancellationToken) =>
                dynamic.Add(key, await BuildRecordTemplateAsync(source, season, budget, cancellationToken)));
            Provisional.Add(entity);
            return mapSeason;
        }

        // One record's template in a season.
        private async ValueTask<C3ReplicaRenderTemplate> BuildRecordTemplateAsync(C3MapObjectRecord record,
            C3ObjectSeason season, C3FrameBudget budget, CancellationToken cancellationToken)
        {
            C3MapObjectBuilder.PreparedMapObjects prepared = await C3MapObjectBuilder.PrepareAsync(process,
                Matrix4x4.identity, gameRoot, mapPath, new[] { record }, objectShader, objectCatalog, visualResolver,
                season, null, budget, cancellationToken, resourceSource: resources.Count > 0 ? resources[0].Source : null);
            C3RenderResourceGroup? group = null;
            try
            {
                if (prepared.Objects.Count != 1)
                    throw new InvalidDataException($"{record.BaseName} did not prepare one object.");
                group = await C3RenderResourceGroup.CreateAsync(prepared.Resources, graphics, budget, cancellationToken);
                C3ReplicaRenderTemplate template = CreateTemplate(objectCatalog, group, prepared.Objects[0]);
                resources.Add(group);
                return template;
            }
            catch
            {
                if (group != null) group.Dispose();
                else prepared.Resources.Destroy();
                throw;
            }
        }

        private C3MapObjectRecord StumpRecord(byte variant) => C3MapObjectRecord.Create(0, Vector3.zero, Vector3.one,
            Vector2.up, hasSerializedTransform: false, customName: null, objectCatalog.Scenery.Stump(variant).Model, "env", "neutral",
            isPlayable: false, decal: null);

        private C3MapObjectRecord FieldRecord(C3FieldVisualStage stage, C3ObjectSeason season) =>
            C3MapObjectRecord.Create(0, Vector3.zero, Vector3.one, Vector2.up, hasSerializedTransform: false,
                customName: null, objectCatalog.Scenery.FieldModel, "env", "neutral", isPlayable: false, decal: null,
                materialNameOverride: FieldMaterial(objectCatalog.Scenery, stage, season));

        // A field's material at a stage, its winter one in winter (C3Scenery).
        private static string FieldMaterial(C3Scenery scenery, C3FieldVisualStage stage, C3ObjectSeason season) =>
            scenery.FieldLook((int)stage, season == C3ObjectSeason.Winter);

        public void UpdateRequests(double budgetMilliseconds = C3DynamicTemplateQueue.FrameBudgetMilliseconds) =>
            requests.Update(budgetMilliseconds);

        internal bool RequestsIdle => requests.IsIdle;

        // A felled tree keeps its object and only swaps its model, so its
        // stump shows at the tree's scale, scaled again by its stump's rescale
        // (C3Scenery.Stumps of the object catalog).
        private C3ReplicaRenderTemplate Stump(Entity entity, ulong entityId, byte variant, C3ObjectSeason season)
        {
            C3ReplicaRenderTemplate stump = Seasonal(entity, stumps[variant], season, variant, () => StumpRecord(variant));
            if (!initial.TryGetValue(entityId, out C3ReplicaRenderTemplate tree)) return stump;
            Vector3 scale = tree.Instance.SelectionScale;
            // Felling rolls the first stump's size; a map saves the rolled scale.
            C3Stump rolled = objectCatalog.Scenery.Stump(variant);
            if (rolled.ScaleSpread != 0f && tree.Instance.Record.FelledStumpVariant(objectCatalog.Scenery) == 0)
                scale *= rolled.MinimumScale + rolled.ScaleSpread * (math.hash(new uint2((uint)entityId, (uint)(entityId >> 32))) / 4294967296f);
            byte code = stump == stumps[variant] ? (byte)0 : SeasonCode(season);
            if (scaledStumps.TryGetValue((variant, scale, code), out C3ReplicaRenderTemplate scaled)) return scaled;
            C3MapObjectBuilder.ObjectInstance source = stump.Instance;
            Matrix4x4 rescale = Matrix4x4.Scale(new Vector3(scale.x / source.SelectionScale.x,
                scale.y / source.SelectionScale.y, scale.z / source.SelectionScale.z));
            var parts = new C3MapObjectBuilder.PartInstance[source.Parts.Length];
            for (int index = 0; index < parts.Length; index++)
            {
                C3MapObjectBuilder.PartInstance part = source.Parts[index];
                parts[index] = new C3MapObjectBuilder.PartInstance(part.Asset, part.LocalMatrix * rescale,
                    part.IsMain, part.GatheringToolVariant, part.WheelRadius, part.Opening);
            }

            scaled = CreateTemplate(objectCatalog, stump.Resources, new C3MapObjectBuilder.ObjectInstance(
                source.Record, source.Kind, source.PlayerIndex, source.DefinitionIndex, source.UnitMotion,
                source.Collision, source.RootMatrix, source.SelectionLocalMatrix * rescale, scale, parts));
            scaledStumps.Add((variant, scale, code), scaled);
            return scaled;
        }

        // A site placed in the match holds only its placement yaw: its
        // template, standing or ruined, rolls the pose and a standing one draws
        // the construction stages. A map building's pose already has the
        // default roll, and a gate carries its own and has no stages.
        private bool DrawsPlacedPose(EntityManager entityManager, Entity entity, ulong entityId) =>
            entityManager.HasComponent<C3ConstructionSite>(entity) &&
            !entityManager.HasComponent<C3Gate>(entity) &&
            !initial.ContainsKey(entityId);

        internal bool PrepareCaptureContent(ContentKey contentKey, WorldObjectKind kind,
            PlayerSlotId owner, bool selectable, C3ReplicaBootstrap bootstrap, byte deathStage = 0)
        {
            ContentId content = bootstrap.Catalog.Resolve(contentKey);
            return RequestTemplate(new DynamicTemplateKey(content.Value, owner.Value, selectable, false, deathStage),
                content, owner, kind, null, bootstrap, C3TemplatePriority.WaitingEntity) != null;
        }

        // A ghost at a point (Unity metres) takes the season of the ground
        // there, as the object placed there would; without one, the map's.
        public C3ReplicaRenderTemplate? RequestPlacementPreview(
            C3ConstructionDefinition definition,
            PlayerSlotId owner,
            C3ReplicaBootstrap bootstrap,
            Vector3? at = null)
        {
            ContentId content = bootstrap.Catalog.Resolve(definition.ContentKey);
            byte season = PreviewSeason(at);
            // The site a click predicts draws at once only if its template is
            // already resident (C3CommandPredictionSystem); it loads after the ghost.
            RequestTemplate(new DynamicTemplateKey(content.Value, owner.Value, true, true, deathStage: 0, season: season),
                content, owner, WorldObjectKind.Building, null, bootstrap, C3TemplatePriority.WaitingEntity);
            DynamicTemplateKey completed = new(content.Value, owner.Value, true, false, season: season);
            if (dynamic.TryGetValue(completed, out C3ReplicaRenderTemplate resident) &&
                definition.Decal.IsDefined && resident.Decal == null && !decalless.Contains(definition.ObjectSid))
            {
                // Initial-map meshes are resident, but their placement decal is not.
                requests.Enqueue(completed, C3TemplatePriority.PlacementPreview,
                    async (budget, cancellationToken) =>
                    {
                        C3BuildingDecalTemplate? decal = await PrepareBuildingDecalAsync(
                            definition.ObjectSid, budget, cancellationToken);
                        dynamic[completed] = CreateTemplate(
                            objectCatalog,
                            resident.Resources, resident.Instance, decal: decal);
                    });
                return resident;
            }

            return RequestTemplate(completed, content, owner,
                WorldObjectKind.Building, null, bootstrap, C3TemplatePriority.PlacementPreview) ??
                PlacementStandIn(completed, content, bootstrap);
        }

        // While a ghost's own template is prepared, one already made of the
        // same building stands in for it: the map season's, else another
        // owner's. Only a building no template draws yet shows its footprint.
        private C3ReplicaRenderTemplate? PlacementStandIn(DynamicTemplateKey key, ContentId content,
            C3ReplicaBootstrap bootstrap)
        {
            if (dynamic.TryGetValue(key.InMapSeason, out C3ReplicaRenderTemplate template)) return template;
            foreach (WorldParticipant participant in bootstrap.Blueprint.Participants)
                if (dynamic.TryGetValue(new DynamicTemplateKey(content.Value, participant.SlotId.Value, true, false),
                        out template))
                    return template;
            return null;
        }

        // Prepares the ghosts the owner's build menus can show on ground of
        // another season than the map's, as the match loads: the match's own
        // preparation makes them in the map's season only. One preparation a
        // season shares its textures among them; one each would copy them.
        // Finding the seasons reads every cell, so it runs on a worker.
        internal void PreparePlacementPreviews(IReadOnlyList<C3ConstructionDefinition> buildings, PlayerSlotId owner,
            C3ReplicaBootstrap bootstrap)
        {
            C3Heightmap heightmap = ground.Heightmap;
            if (!heightmap.HasCellSeasons()) return;
            requests.Enqueue(new DynamicTemplateKey(0, owner.Value, true, true, visual: byte.MaxValue),
                C3TemplatePriority.PlacementPreview, async (budget, cancellationToken) =>
                {
                    HashSet<C3CellSeason> shown = await Task.Run(heightmap.ShownSeasons, cancellationToken);
                    var seasons = new HashSet<byte>();
                    foreach (C3CellSeason cell in shown) seasons.Add(SeasonCode(C3ObjectSeasons.Of(cell)));
                    seasons.Remove(0);
                    foreach (byte season in seasons)
                        await PreparePlacementSeasonAsync(buildings, owner, bootstrap, season, budget, cancellationToken);
                });
        }

        private async ValueTask PreparePlacementSeasonAsync(IReadOnlyList<C3ConstructionDefinition> buildings,
            PlayerSlotId owner, C3ReplicaBootstrap bootstrap, byte season, C3FrameBudget budget,
            CancellationToken cancellationToken)
        {
            C3ObjectSeason shown = SeasonOfCode(season);
            ResolveParticipant(owner, bootstrap.Blueprint.Participants, out string playerName, out int playerIndex);
            // A ghost's model, then for a building its site's four stages,
            // which a click draws at once. What another request made already
            // is left out.
            var keys = new List<(DynamicTemplateKey Key, string BaseName, bool Site)>();
            var wanted = new HashSet<DynamicTemplateKey>();
            foreach (C3ConstructionDefinition building in buildings)
            {
                IEnumerable<ContentKey> pieces = building.Wall?.Pieces.Select(piece => piece.ContentKey) ??
                    new[] { building.ContentKey };
                foreach (ContentKey piece in pieces)
                {
                    ContentId content = bootstrap.Catalog.Resolve(piece);
                    ParseObjectContentKey(piece, out _, out string baseName);
                    for (int site = 0; site < (building.Wall == null ? 2 : 1); site++)
                    {
                        DynamicTemplateKey key = new(content.Value, owner.Value, true, site == 1, season: season);
                        if (!dynamic.ContainsKey(key) && wanted.Add(key)) keys.Add((key, baseName, site == 1));
                    }
                }
            }
            if (keys.Count == 0) return;
            var roots = new int[keys.Count];
            List<C3MapObjectRecord> records = await Task.Run(() =>
            {
                var records = new List<C3MapObjectRecord>();
                for (int index = 0; index < keys.Count; index++)
                {
                    string baseName = keys[index].BaseName;
                    roots[index] = records.Count;
                    records.Add(Record(baseName, null));
                    if (!keys[index].Site) continue;
                    for (int stage = 0; stage < 4; stage++)
                        records.Add(Record(baseName, visualResolver.ResolveBuildingConstructionMeshName(baseName, stage)));
                }
                return records;

                C3MapObjectRecord Record(string baseName, string? mesh) => C3MapObjectBuilder.Place(records.Count,
                    baseName, C3MapObjectKind.Building, Vector3.zero, visualResolver, playerName, selectable: true,
                    meshNameOverride: mesh);
            }, cancellationToken);
            C3MapObjectBuilder.PreparedMapObjects prepared = await C3MapObjectBuilder.PrepareAsync(process,
                Matrix4x4.identity, gameRoot, mapPath, records, objectShader, objectCatalog, visualResolver, shown,
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [playerName] = playerIndex },
                budget, cancellationToken, resourceSource: resources.Count > 0 ? resources[0].Source : null);
            C3RenderResourceGroup? group = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                group = await C3RenderResourceGroup.CreateAsync(prepared.Resources, graphics, budget, cancellationToken);
                for (int index = 0; index < prepared.Resources.Materials.Count; index++)
                {
                    await budget.YieldIfExceededAsync(cancellationToken);
                    if (group.Materials[index] != null) group.CorpseMaterialId(index);
                }
                resources.Add(group);
            }
            catch
            {
                if (group != null) group.Dispose();
                else prepared.Resources.Destroy();
                throw;
            }

            for (int index = 0; index < keys.Count; index++)
            {
                (DynamicTemplateKey key, string baseName, bool site) = keys[index];
                int root = roots[index];
                C3BuildingDecalTemplate? decal = await PrepareBuildingDecalAsync(baseName, budget, cancellationToken, shown);
                C3MapObjectBuilder.ObjectInstance[]? stages = site
                    ? Enumerable.Range(root + 1, 4).Select(stage => prepared.Objects[stage]).ToArray()
                    : null;
                dynamic.Add(key, CreateTemplate(objectCatalog, group, prepared.Objects[root], stages, decal, rollsPose: site));
            }
        }

        // A wall piece ghost: the completed piece model, without a decal.
        public C3ReplicaRenderTemplate? RequestPlacementPreview(
            ContentKey contentKey,
            PlayerSlotId owner,
            C3ReplicaBootstrap bootstrap, WorldObjectKind kind = WorldObjectKind.Building,
            C3TemplatePriority priority = C3TemplatePriority.PlacementPreview, Vector3? at = null)
        {
            ContentId content = bootstrap.Catalog.Resolve(contentKey);
            DynamicTemplateKey key = new(content.Value, owner.Value, true, false, season: PreviewSeason(at));
            return RequestTemplate(key, content, owner, kind, null, bootstrap, priority) ??
                (kind == WorldObjectKind.Building && priority != C3TemplatePriority.Picture
                    ? PlacementStandIn(key, content, bootstrap) : null);
        }

        private byte PreviewSeason(Vector3? at) => at is { } point
            ? SeasonCode(C3EntitiesGraphicsWorldPresentation.ObjectSeasonAt(ground.Heightmap, objectSeason, point.x, point.z))
            : (byte)0;

        private C3ReplicaRenderTemplate? RequestTemplate(
            DynamicTemplateKey key, ContentId content, PlayerSlotId owner,
            WorldObjectKind kind, string? meshName, C3ReplicaBootstrap bootstrap,
            C3TemplatePriority priority)
        {
            if (dynamic.TryGetValue(key, out C3ReplicaRenderTemplate template)) return template;
            requests.Enqueue(key, priority, async (budget, cancellationToken) =>
            {
                // Another preparation, such as the ghosts' season, may have made it since.
                if (dynamic.ContainsKey(key)) return;
                if (key.DeathStage != 0)
                {
                    ParseObjectContentKey(bootstrap.Catalog.Content(content), out _, out string baseName);
                    meshName = await visualResolver.ResolveDeathMeshNameAsync(
                        kind == WorldObjectKind.Building ? "buildings" : "units",
                        baseName, key.DeathStage, cancellationToken);
                }
                // A ruin keeps the placed site's pose but has no stage meshes.
                C3ReplicaRenderTemplate prepared = await BuildDynamicTemplateAsync(
                    kind, content, owner, key.Selectable, key.Construction && key.DeathStage == 0,
                    meshName, bootstrap, budget, cancellationToken, key.Wreck,
                    rollsPose: key.Construction,
                    source: key.Record != 0 ? initialRecords[key.Record] : null, season: SeasonOfCode(key.Season));
                dynamic.Add(key, prepared);
            });
            return null;
        }

        public bool IsArtilleryWreck(EntityManager entityManager, Entity entity) =>
            entityManager.HasComponent<WorldEntityType>(entity) &&
            entityManager.GetComponentData<WorldEntityType>(entity).Kind == WorldObjectKind.Unit &&
            entityManager.HasComponent<C3LifeState>(entity) &&
            !entityManager.GetComponentData<C3LifeState>(entity).IsAlive &&
            entityManager.HasComponent<C3NationUnitIndex>(entity) &&
            gameplayCatalog.DefinitionAt(entityManager.GetComponentData<
                C3NationUnitIndex>(entity).BlobArrayIndex - 1).Definition.Combat.CorpseProfile ==
                C3CorpseProfile.Artillery;

        public bool IsWall(EntityManager entityManager, Entity entity) =>
            entityManager.HasComponent<C3NationUnitIndex>(entity) &&
            gameplayCatalog.DefinitionAt(entityManager.GetComponentData<
                C3NationUnitIndex>(entity).BlobArrayIndex - 1).Definition.Wall;

        public bool TryGetDestroyedStage(
            EntityManager entityManager,
            Entity entity,
            C3ReplicaBootstrap bootstrap,
            out byte stage)
        {
            stage = 0;
            if (!IsDestroyed(entityManager, entity))
            {
                return false;
            }

            stage = DestroyedStage(entityManager, entity);
            return true;
        }

        public void Dispose()
        {
            // The match's picks are over: free their native mesh copies.
            Picks.Dispose();
            looseResources = null;
            requests.Dispose();
            foreach (C3BuildingDecalTemplate decal in buildingDecals.Values) decal.Dispose();
            buildingDecals.Clear();
            foreach (C3RenderResourceGroup resourceGroup in resources)
            {
                resourceGroup.Dispose();
            }

            resources.Clear();
            initial.Clear();
            initialOwners.Clear();
            initialRecords.Clear();
            dynamic.Clear();
            stumps.Clear();
            scaledStumps.Clear();
            fields.Clear();
        }

        private async ValueTask<C3ReplicaRenderTemplate> BuildDynamicTemplateAsync(
            WorldObjectKind worldKind,
            ContentId contentId,
            PlayerSlotId owner,
            bool selectable,
            bool construction,
            string? meshNameOverride,
            C3ReplicaBootstrap bootstrap,
            C3FrameBudget budget,
            CancellationToken cancellationToken,
            bool wreck = false,
            bool rollsPose = false,
            C3MapObjectRecord? source = null,
            C3ObjectSeason? season = null)
        {
            C3ObjectSeason shown = season ?? objectSeason;
            ContentKey contentKey = bootstrap.Catalog.Content(contentId);
            ParseObjectContentKey(
                contentKey,
                out _,
                out string baseName);
            if (wreck)
            {
                baseName = visualResolver.Models(C3MapObjectKind.Unit, baseName).Wreck ??
                    throw new InvalidDataException($"Unit {baseName} has no wreck.");
            }
            C3MapObjectKind kind = worldKind switch
            {
                WorldObjectKind.Unit => C3MapObjectKind.Unit,
                WorldObjectKind.Building => C3MapObjectKind.Building,
                WorldObjectKind.Environment => C3MapObjectKind.Environment,
                WorldObjectKind.Miscellaneous => C3MapObjectKind.Miscellaneous,
                _ => throw new ArgumentOutOfRangeException()
            };
            ResolveParticipant(
                owner,
                bootstrap.Blueprint.Participants,
                out string playerName,
                out int playerIndex);
            List<C3MapObjectRecord> records = await Task.Run(() =>
            {
                List<C3MapObjectRecord> records = new(construction ? 5 : 1);
                records.Add(source == null
                    ? C3MapObjectBuilder.Place(0, baseName, kind, Vector3.zero, visualResolver,
                        playerName, selectable: selectable, meshNameOverride: meshNameOverride)
                    : C3MapObjectRecord.Create(0, Vector3.zero, source.Value.Scale, source.Value.Orientation,
                        source.Value.HasSerializedTransform, source.Value.CustomName, source.Value.BaseName, source.Value.RaceName,
                        playerName, source.Value.IsPlayable, eulerTransform: source.Value.EulerTransform,
                        meshNameOverride: meshNameOverride ?? source.Value.VisualMeshNameOverride(objectCatalog.Scenery),
                        materialNameOverride: source.Value.VisualMaterialNameOverride(objectCatalog.Scenery), importedUid: source.Value.ImportedUid,
                        countrySid: source.Value.CountrySid));
                if (construction)
                {
                    for (int stage = 0; stage < 4; stage++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string constructionMesh = visualResolver.ResolveBuildingConstructionMeshName(baseName, stage);
                        records.Add(C3MapObjectBuilder.Place(stage + 1, baseName, kind, Vector3.zero,
                            visualResolver, playerName, selectable: selectable, meshNameOverride: constructionMesh));
                    }
                }
                return records;
            }, cancellationToken);
            Dictionary<string, int> playerIndices = new(
                StringComparer.OrdinalIgnoreCase)
            {
                [playerName] = playerIndex
            };
            C3MapObjectBuilder.PreparedMapObjects prepared =
                await C3MapObjectBuilder.PrepareAsync(
                    process,
                    Matrix4x4.identity,
                    gameRoot,
                    mapPath,
                    records,
                    objectShader,
                    objectCatalog,
                    visualResolver,
                    shown,
                    playerIndices,
                    budget,
                    cancellationToken,
                    resourceSource: resources.Count > 0 ? resources[0].Source : null);
            C3RenderResourceGroup? dynamicResources = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (prepared.Objects.Count != records.Count)
                {
                    throw new InvalidDataException(
                        $"Content '{contentKey}' did not prepare one object.");
                }

                C3MapObjectBuilder.ObjectInstance instance = prepared.Objects[0];
                if (!KindMatches(instance.Kind, worldKind))
                {
                    throw new InvalidDataException(
                        $"Content '{contentKey}' does not match entity type " +
                        $"{worldKind}.");
                }

                C3BuildingDecalTemplate? decal = null;
                if (worldKind == WorldObjectKind.Building && meshNameOverride == null)
                    decal = await PrepareBuildingDecalAsync(baseName, budget, cancellationToken, shown);
                cancellationToken.ThrowIfCancellationRequested();
                C3RenderResourceGroup resourceGroup = await C3RenderResourceGroup.CreateAsync(
                    prepared.Resources,
                    graphics, budget, cancellationToken);
                dynamicResources = resourceGroup;
                for (int index = 0; index < prepared.Resources.Materials.Count; index++)
                {
                    await budget.YieldIfExceededAsync(cancellationToken);
                    if (resourceGroup.Materials[index] != null) resourceGroup.CorpseMaterialId(index);
                }
                C3MapObjectBuilder.ObjectInstance[]? constructionStages = null;
                if (construction)
                {
                    constructionStages = new C3MapObjectBuilder.ObjectInstance[4];
                    for (int stage = 0; stage < constructionStages.Length; stage++)
                    {
                        constructionStages[stage] = prepared.Objects[stage + 1];
                    }
                }
                C3ReplicaRenderTemplate template = CreateTemplate(
                    objectCatalog,
                    resourceGroup,
                    instance,
                    constructionStages, decal, rollsPose);
                resources.Add(resourceGroup);
                return template;
            }
            catch
            {
                if (dynamicResources != null) dynamicResources.Dispose();
                else prepared.Resources.Destroy();
                throw;
            }
        }

        private async ValueTask<C3BuildingDecalTemplate?> PrepareBuildingDecalAsync(
            string baseName,
            C3FrameBudget budget, CancellationToken cancellationToken, C3ObjectSeason? season = null)
        {
            using var timing = C3LoadProfiler.Measure(budget.Progress, "preload/building decals");
            C3ObjectSeason shown = season ?? objectSeason;
            string decalKey = baseName + "|" + shown;
            if (buildingDecals.TryGetValue(decalKey, out C3BuildingDecalTemplate existing)) return existing;
            foreach (C3ConstructionDefinition definition in constructionCatalog.Definitions)
            {
                if (definition.ObjectSid != baseName || !definition.Decal.IsDefined) continue;
                C3MapObjectRecord placement = C3MapObjectBuilder.Place(0, baseName,
                    C3MapObjectKind.Building, Vector3.zero, visualResolver, construction: definition);
                C3MapDecalRecord record = placement.Decal!.Value;
                decalCatalog ??= await Task.Run(() => new C3DecalCatalog(process, gameRoot, objectCatalog.Assets.Addons), cancellationToken);
                if (!decalCatalog.Has(record.Name))
                {
                    decalless.Add(baseName);
                    return null;
                }
                C3DecalInstance prepared = await C3DecalBuilder.BuildAsync(process, gameRoot, mapPath,
                    new[] { placement },
                    C3ObjectSeasons.Decal(shown),
                    ground.Heightmap, Shader.Find("C3/Decal"), budget, cancellationToken,
                    keepMeshesReadable: true, catalogSource: decalCatalog);
                if (cancellationToken.IsCancellationRequested)
                {
                    prepared.Destroy();
                    cancellationToken.ThrowIfCancellationRequested();
                }
                C3BuildingDecalTemplate result = new(prepared, record.Epsilon);
                buildingDecals.Add(decalKey, result);
                return result;
            }
            return null;
        }

        private C3ReplicaRenderTemplate? TryResolveDestroyedTemplate(
            EntityManager entityManager,
            Entity entity,
            C3ReplicaBootstrap bootstrap,
            byte seasonCode)
        {
            if (bootstrap == null || !IsDestroyed(entityManager, entity))
            {
                return null;
            }

            ContentId contentId = entityManager.GetComponentData<
                WorldContentReference>(entity).Id;
            byte deathStage = DestroyedStage(entityManager, entity);

            PlayerSlotId owner = entityManager.HasComponent<WorldEntityOwner>(entity)
                ? entityManager.GetComponentData<WorldEntityOwner>(entity).SlotId
                : default;
            bool selectable = entityManager.HasComponent<WorldEntitySelectable>(entity);
            DynamicTemplateKey key = new(
                contentId.Value,
                owner.Value,
                selectable,
                construction: DrawsPlacedPose(entityManager, entity,
                    entityManager.GetComponentData<WorldEntityIdentity>(entity).Id.Value),
                deathStage,
                season: seasonCode);
            return RequestSeasonal(entity, key, contentId, owner,
                entityManager.GetComponentData<WorldEntityType>(entity).Kind, null, bootstrap);
        }

        // A dead building, or a dead ship drawn with its death meshes.
        private bool IsDestroyed(
            EntityManager entityManager,
            Entity entity)
        {
            if (!entityManager.HasComponent<WorldEntityType>(entity) ||
                !entityManager.HasComponent<C3LifeState>(entity) ||
                entityManager.GetComponentData<C3LifeState>(entity).IsAlive)
            {
                return false;
            }

            return entityManager.GetComponentData<WorldEntityType>(entity).Kind == WorldObjectKind.Building ||
                IsShip(entityManager, entity);
        }

        // The open ladder's underside at its hinge and tip, in its model,
        // read once from the ladder child of the first ship the gameplay
        // data gives one (the stock data has one, the ferry's); false when
        // none has or its model is unusable, and the ladder then stays
        // untilted.
        public bool TryFerryLadderPose(out (float3 Hinge, float3 Tip) pose)
        {
            if (!ferryLadderPoseRead)
            {
                ferryLadderPoseRead = true;
                try
                {
                    foreach ((string ship, string child) in Ships.Ladders())
                    {
                        foreach (C3ResolvedObjectPart part in visualResolver.Resolve(C3MapObjectKind.Unit, ship).Parts)
                        {
                            if (!part.ChildName.Equals(child, StringComparison.OrdinalIgnoreCase)) continue;
                            (Vector3 hinge, Vector3 tip) = C3ShipChildren.LadderPose(resources[0].Source.Parse(part));
                            ferryLadderPose = (hinge, tip);
                        }

                        if (ferryLadderPose != null) break;
                    }

                    if (ferryLadderPose == null) Debug.LogWarning("No ship has a ladder child; ladders stay level.");
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or NotSupportedException)
                {
                    Debug.LogWarning("The ladder model is unusable; its ladder stays level: " + exception.Message);
                }
            }

            pose = ferryLadderPose ?? default;
            return ferryLadderPose != null;
        }

        // A ship's hull rocking from its actor's transformation frame list,
        // read once per ship type; none when the ship has no list or it is
        // unusable.
        public bool TryShipRock(string baseName, out quaternion[] frames, out float frameSeconds)
        {
            if (!shipRocks.TryGetValue(baseName, out var rock))
            {
                rock = null;
                try
                {
                    if (visualResolver.TransformFrames(C3MapObjectKind.Unit, baseName) is var (path, interval))
                    {
                        Quaternion[] read = C3ShipChildren.ReadTransformFrames(resources[0].Source.File(path));
                        quaternion[] converted = new quaternion[read.Length];
                        for (int index = 0; index < read.Length; index++) converted[index] = read[index];
                        rock = (converted, interval / 1000f);
                    }
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or FormatException)
                {
                    Debug.LogWarning($"Ship {baseName} does not rock: " + exception.Message);
                }

                shipRocks.Add(baseName, rock);
            }

            frames = rock?.Frames ?? Array.Empty<quaternion>();
            frameSeconds = rock?.FrameSeconds ?? 0f;
            return rock != null;
        }

        // A ship under construction shows its stage's model with the stage's
        // attachment on its first child (C3ObjectModelsRow), turned as
        // C3ShipConstruction.Facing (its port's turn included) at its dummy
        // height. Null when the ship has no stage models.
        public GameObject? CreateShipDummy(string ship, int stage, PlayerSlotId owner,
            C3ReplicaBootstrap bootstrap, float2 point, float2 facing, float surfaceHeight = C3Ship.Waterline)
        {
            if (shipDummyFailures.Contains(ship)) return null;
            try
            {
                looseResources ??= resources[0].Source;
                ResolveParticipant(owner, bootstrap.Blueprint.Participants, out _, out int playerIndex);
                C3ObjectModelsRow models = visualResolver.Models(C3MapObjectKind.Unit, ship);
                C3StageModelRow[] stages = models.Stages ?? Array.Empty<C3StageModelRow>();
                if (stage < 0 || stage >= stages.Length || string.IsNullOrEmpty(models.AttachmentObject))
                    throw new InvalidDataException($"no construction stage {stage + 1}");
                string mesh = stages[stage].Model;
                C3ResolvedObject hull = visualResolver.Resolve(C3MapObjectKind.Unit, ship, meshNameOverride: mesh);
                C3ResolvedObject scaffold = visualResolver.Resolve(C3MapObjectKind.Unit, models.AttachmentObject,
                    meshNameOverride: stages[stage].Attachment);
                // The original's orientation whose bow (model -Y) is the facing.
                Matrix4x4 matrix = hull.Basis.ModelToWorld(
                    new Vector3(point.x, surfaceHeight + Ships.DummyHeight(ship), point.y),
                    new Vector2(-facing.x, facing.y));
                GameObject root = new("C3 Ship Under Construction " + ship);
                foreach (C3ResolvedObject definition in new[] { hull, scaffold })
                {
                    foreach (C3ResolvedObjectPart part in definition.Parts)
                    {
                        if (!part.IsMain) continue;
                        C3ObjectRenderAsset asset = looseResources.Resolve(part, playerIndex);
                        GameObject piece = new(part.Model.Path.Value ?? mesh);
                        piece.transform.SetParent(root.transform, false);
                        piece.AddComponent<MeshFilter>().sharedMesh = looseResources.Meshes[asset.MeshIndex];
                        MeshRenderer renderer = piece.AddComponent<MeshRenderer>();
                        renderer.sharedMaterial = looseResources.Materials[asset.MaterialIndex];
                    }
                }

                C3MoveOrderFeedback.SetLocalMatrix(root.transform, matrix);
                C3GeneratedObject.MarkHierarchy(root);
                return root;
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException)
            {
                shipDummyFailures.Add(ship);
                Debug.LogWarning($"Ship {ship} has no construction stages: " + exception.Message);
                return null;
            }
        }

        // The bui misc object: a port's buoy, standing on the water in its
        // owner's colour and turned by its default roll. Null when it cannot
        // load.
        public GameObject? CreateBuoy(PlayerSlotId owner, C3ReplicaBootstrap bootstrap, float2 point,
            out Matrix4x4 matrix)
        {
            matrix = Matrix4x4.identity;
            if (buoyFailed) return null;
            try
            {
                looseResources ??= resources[0].Source;
                ResolveParticipant(owner, bootstrap.Blueprint.Participants, out _, out int playerIndex);
                C3ResolvedObject buoy = visualResolver.Resolve(C3MapObjectKind.Miscellaneous, Buoy);
                matrix = buoy.Basis.ModelToWorld(new Vector3(point.x, 0f, point.y));
                GameObject root = new("C3 Buoy");
                foreach (C3ResolvedObjectPart part in buoy.Parts)
                {
                    if (!part.IsMain) continue;
                    C3ObjectRenderAsset asset = looseResources.Resolve(part, playerIndex);
                    root.AddComponent<MeshFilter>().sharedMesh = looseResources.Meshes[asset.MeshIndex];
                    root.AddComponent<MeshRenderer>().sharedMaterial = looseResources.Materials[asset.MaterialIndex];
                }

                C3MoveOrderFeedback.SetLocalMatrix(root.transform, matrix);
                C3GeneratedObject.MarkHierarchy(root);
                return root;
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException)
            {
                buoyFailed = true;
                Debug.LogWarning("Port buoys are unavailable: " + exception.Message);
                return null;
            }
        }

        // The buoy rocks with its actor's transformation frame list.
        public bool TryBuoyRock(out quaternion[] frames, out float frameSeconds)
        {
            if (!buoyRock.HasValue)
            {
                buoyRock = (Array.Empty<quaternion>(), 0f);
                try
                {
                    if (visualResolver.TransformFrames(C3MapObjectKind.Miscellaneous, Buoy) is var (path, interval))
                    {
                        Quaternion[] read = C3ShipChildren.ReadTransformFrames(resources[0].Source.File(path));
                        quaternion[] converted = new quaternion[read.Length];
                        for (int index = 0; index < read.Length; index++) converted[index] = read[index];
                        buoyRock = (converted, interval / 1000f);
                    }
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or FormatException)
                {
                    Debug.LogWarning("Port buoys do not rock: " + exception.Message);
                }
            }

            (frames, frameSeconds) = buoyRock.Value;
            return frames.Length != 0 && frameSeconds > 0f;
        }

        public bool IsPort(EntityManager entityManager, Entity entity) =>
            entityManager.HasComponent<C3NationUnitIndex>(entity) &&
            gameplayCatalog.DefinitionAt(entityManager.GetComponentData<
                C3NationUnitIndex>(entity).BlobArrayIndex - 1).Definition.Usage == C3ObjectUsage.Port;

        public bool IsShip(EntityManager entityManager, Entity entity) =>
            entityManager.HasComponent<C3NationUnitIndex>(entity) &&
            gameplayCatalog.DefinitionAt(entityManager.GetComponentData<
                C3NationUnitIndex>(entity).BlobArrayIndex - 1).Definition.Combat.CorpseProfile ==
                C3CorpseProfile.Ship;

        private bool IsMine(EntityManager entityManager, Entity entity) =>
            entityManager.HasComponent<C3NationUnitIndex>(entity) &&
            gameplayCatalog.DefinitionAt(entityManager.GetComponentData<
                C3NationUnitIndex>(entity).BlobArrayIndex - 1).Definition.Usage ==
                C3ObjectUsage.Mine;

        internal C3ReplicaClock Clock { private get; set; }

        private byte DestroyedStage(
            EntityManager entityManager,
            Entity entity)
        {
            if (entityManager.HasComponent<C3ConstructionSite>(entity) &&
                entityManager.GetComponentData<C3ConstructionSite>(entity).Status !=
                    C3ConstructionStatus.Complete)
            {
                return 2;
            }

            C3ReplicaClock clock = Clock;
            C3LifeState life = entityManager.GetComponentData<C3LifeState>(entity);
            // A ship turns to its second death mesh when it settles, a
            // building after its first death stage, doubled for a mine: the
            // rules' death times (C3DeathRules).
            C3DeathRules times = gameplayCatalog.Death;
            double secondStageSeconds = IsShip(entityManager, entity) ? times.ShipSettle
                : IsMine(entityManager, entity) ? 2d * times.BuildingFirst : times.BuildingFirst;
            return clock.IsSynchronized != 0 && clock.TicksPerSecond != 0 &&
                clock.ViewTick >= life.DeathTick +
                    secondStageSeconds * clock.TicksPerSecond
                ? (byte)2
                : (byte)1;
        }

        private static C3ReplicaRenderTemplate CreateTemplate(
            C3ObjectCatalog objects,
            C3RenderResourceGroup resources,
            C3MapObjectBuilder.ObjectInstance instance,
            C3MapObjectBuilder.ObjectInstance[]? constructionStages = null,
            C3BuildingDecalTemplate? decal = null,
            bool rollsPose = false)
        {
            C3ObjectPresentationMetadata metadata =
                C3ObjectPresentationMetadata.Create(instance, objects, resources.Meshes,
                    constructionStages ?? Array.Empty<C3MapObjectBuilder.ObjectInstance>());
            C3ObjectRenderAsset animation = default;
            bool hasAnimation = false;
            foreach (C3MapObjectBuilder.PartInstance part in instance.Parts)
            {
                if (!part.Asset.Skinned || part.LoopsIndependently)
                {
                    continue;
                }

                if (!hasAnimation || part.IsMain)
                {
                    animation = part.Asset;
                    hasAnimation = true;
                    if (part.IsMain)
                    {
                        break;
                    }
                }
            }

            return new C3ReplicaRenderTemplate(
                resources,
                instance,
                metadata,
                animation,
                hasAnimation,
                constructionStages, decal, rollsPose);
        }

        private static void ResolveParticipant(
            PlayerSlotId owner,
            IReadOnlyList<WorldParticipant> participants,
            out string playerName,
            out int playerIndex)
        {
            if (!owner.IsValid)
            {
                playerName = "neutral";
                playerIndex = 0;
                return;
            }

            for (int index = 0; index < participants.Count; index++)
            {
                WorldParticipant participant = participants[index];
                if (participant.SlotId == owner)
                {
                    playerName = participant.DisplayName;
                    playerIndex = participant.Color;
                    return;
                }
            }

            throw new InvalidDataException(
                $"Replica owner slot {owner} is absent from the bootstrap.");
        }

        private static void ParseObjectContentKey(
            ContentKey contentKey,
            out string raceName,
            out string baseName)
        {
            const string prefix = "c3.object:";
            string value = contentKey.Value;
            int separator = value.IndexOf('/', prefix.Length);
            if (!value.StartsWith(prefix, StringComparison.Ordinal) ||
                separator <= prefix.Length ||
                separator == value.Length - 1 ||
                value.IndexOf('/', separator + 1) >= 0)
            {
                throw new InvalidDataException(
                    $"Content key '{contentKey}' is not a C3 object.");
            }

            raceName = value[prefix.Length..separator];
            baseName = value[(separator + 1)..];
        }

        private static bool KindMatches(
            C3MapObjectKind presentationKind,
            WorldObjectKind worldKind)
        {
            return (presentationKind, worldKind) switch
            {
                (C3MapObjectKind.Unit, WorldObjectKind.Unit) => true,
                (C3MapObjectKind.Building, WorldObjectKind.Building) => true,
                (C3MapObjectKind.Environment, WorldObjectKind.Environment) => true,
                (C3MapObjectKind.Miscellaneous,
                    WorldObjectKind.Miscellaneous) => true,
                _ => false
            };
        }

        internal readonly struct DynamicTemplateKey : IEquatable<DynamicTemplateKey>
        {
            public DynamicTemplateKey(
                uint content,
                uint owner,
                bool selectable,
                bool construction,
                byte deathStage = 0,
                bool wreck = false,
                ulong record = 0,
                byte season = 0,
                byte visual = 0)
            {
                Season = season;
                Visual = visual;
                Content = content;
                Record = record;
                Owner = owner;
                Selectable = selectable;
                Construction = construction;
                DeathStage = deathStage;
                Wreck = wreck;
            }

            private uint Content { get; }
            private uint Owner { get; }
            public bool Selectable { get; }
            public bool Construction { get; }
            public byte DeathStage { get; }
            public bool Wreck { get; }
            // The genesis object whose map record the template is built from;
            // zero for the content's default model.
            public ulong Record { get; }
            // The season it is drawn in, 0 the map's (SeasonCode).
            public byte Season { get; }
            // A stump's variant or a field's stage, of another season than the map's.
            public byte Visual { get; }

            public DynamicTemplateKey InMapSeason =>
                new(Content, Owner, Selectable, Construction, DeathStage, Wreck, Record, 0, Visual);

            public bool Equals(DynamicTemplateKey other)
            {
                return Season == other.Season && Visual == other.Visual &&
                    Content == other.Content &&
                    Owner == other.Owner &&
                    Selectable == other.Selectable &&
                    Construction == other.Construction &&
                    DeathStage == other.DeathStage &&
                    Wreck == other.Wreck &&
                    Record == other.Record;
            }

            public override bool Equals(object obj)
            {
                return obj is DynamicTemplateKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                return HashCode.Combine(
                    Content,
                    Owner,
                    Selectable,
                    Construction,
                    DeathStage,
                    Wreck,
                    Record,
                    HashCode.Combine(Season, Visual));
            }
        }

        private readonly struct PreparationSet
        {
            public PreparationSet(
                IReadOnlyList<C3MapObjectRecord> records,
                IReadOnlyList<DynamicTemplateKey> dynamicKeys,
                IReadOnlyDictionary<string, int> playerIndices)
            {
                Records = records;
                DynamicKeys = dynamicKeys;
                PlayerIndices = playerIndices;
            }

            public IReadOnlyList<C3MapObjectRecord> Records { get; }
            public IReadOnlyList<DynamicTemplateKey> DynamicKeys { get; }
            public IReadOnlyDictionary<string, int> PlayerIndices { get; }
        }
    }

    internal sealed class C3RenderResourceGroup : IDisposable
    {
        private C3ObjectRenderResources? resources;
        private EntitiesGraphicsSystem? graphics;
        private BatchMaterialID[]? materialIds;
        private BatchMeshID[]? meshIds;
        private readonly Dictionary<int, BatchMaterialID> corpseMaterialIds = new();

        public C3RenderResourceGroup(
            C3ObjectRenderResources sourceResources,
            EntitiesGraphicsSystem entitiesGraphics) : this(sourceResources, entitiesGraphics, false) { }

        private C3RenderResourceGroup(C3ObjectRenderResources sourceResources,
            EntitiesGraphicsSystem entitiesGraphics, bool deferRegistration)
        {
            C3ObjectRenderResources source = sourceResources;
            EntitiesGraphicsSystem targetGraphics = entitiesGraphics;
            resources = source;
            graphics = targetGraphics;
            BatchMaterialID[] registeredMaterialIds =
                new BatchMaterialID[source.Materials.Count];
            BatchMeshID[] registeredMeshIds = new BatchMeshID[source.Meshes.Count];
            materialIds = registeredMaterialIds;
            meshIds = registeredMeshIds;
            if (deferRegistration) return;
            try
            {
                for (int index = 0; index < source.Materials.Count; index++)
                {
                    if (source.Materials[index] == null) continue;
                    registeredMaterialIds[index] = targetGraphics.RegisterMaterial(
                        source.Materials[index]);
                }

                for (int index = 0; index < source.Meshes.Count; index++)
                {
                    if (source.Meshes[index] == null) continue;
                    registeredMeshIds[index] = targetGraphics.RegisterMesh(source.Meshes[index]);
                }

            }
            catch
            {
                Unregister();
                throw;
            }
        }

        public bool Sways(int materialIndex) => resources?.Sways(materialIndex) == true;

        public static async ValueTask<C3RenderResourceGroup> CreateAsync(C3ObjectRenderResources source,
            EntitiesGraphicsSystem graphics, C3FrameBudget budget, CancellationToken cancellationToken)
        {
            var result = new C3RenderResourceGroup(source, graphics, deferRegistration: true);
            try
            {
                // Another preparation into a shared set, such as a setup
                // screen's warm-up, may add entries while this one yields;
                // they are its own, so the group keeps the ones it started with.
                for (int index = 0; index < result.materialIds!.Length; index++)
                {
                    await budget.YieldIfExceededAsync(cancellationToken);
                    // A shared set's trimmed entries stay empty.
                    if (source.Materials[index] == null) continue;
                    result.materialIds[index] = graphics.RegisterMaterial(source.Materials[index]);
                }
                for (int index = 0; index < result.meshIds!.Length; index++)
                {
                    await budget.YieldIfExceededAsync(cancellationToken);
                    if (source.Meshes[index] == null) continue;
                    result.meshIds![index] = graphics.RegisterMesh(source.Meshes[index]);
                }
                return result;
            }
            catch { result.Unregister(); throw; }
        }

        public C3ObjectRenderResources Source => resources ??
            throw new ObjectDisposedException(nameof(C3RenderResourceGroup));
        public IReadOnlyList<Mesh> Meshes => resources!.Meshes;
        public IReadOnlyList<Material> Materials => resources!.Materials;

        public MaterialMeshInfo MaterialMeshInfo(
            int materialIndex,
            int meshIndex)
        {
            BatchMaterialID[] materials = materialIds ?? throw new ObjectDisposedException(
                nameof(C3RenderResourceGroup));
            BatchMeshID[] meshes = meshIds ?? throw new ObjectDisposedException(
                nameof(C3RenderResourceGroup));
            return new MaterialMeshInfo(materials[materialIndex], meshes[meshIndex]);
        }

        public BatchMaterialID MaterialId(int materialIndex) => (materialIds ??
            throw new ObjectDisposedException(nameof(C3RenderResourceGroup)))[materialIndex];

        public BatchMaterialID CorpseMaterialId(int materialIndex)
        {
            if (corpseMaterialIds.TryGetValue(materialIndex, out BatchMaterialID id))
            {
                return id;
            }

            EntitiesGraphicsSystem targetGraphics = graphics ??
                throw new ObjectDisposedException(nameof(C3RenderResourceGroup));
            id = targetGraphics.RegisterMaterial(Source.CorpseMaterial(materialIndex));
            corpseMaterialIds.Add(materialIndex, id);
            return id;
        }

        public void Dispose()
        {
            Unregister();
            if (resources != null) C3SharedObjectResources.Return(resources);
            resources = null;
        }

        private void Unregister()
        {
            EntitiesGraphicsSystem? targetGraphics = graphics;
            if (targetGraphics == null)
            {
                return;
            }

            if (meshIds != null)
            {
                foreach (BatchMeshID meshId in meshIds)
                {
                    if (meshId != BatchMeshID.Null)
                    {
                        targetGraphics.UnregisterMesh(meshId);
                    }
                }
            }

            if (materialIds != null)
            {
                foreach (BatchMaterialID materialId in materialIds)
                {
                    if (materialId != BatchMaterialID.Null)
                    {
                        targetGraphics.UnregisterMaterial(materialId);
                    }
                }
            }

            foreach (BatchMaterialID corpseId in corpseMaterialIds.Values)
            {
                targetGraphics.UnregisterMaterial(corpseId);
            }

            corpseMaterialIds.Clear();

            graphics = null;
            meshIds = null;
            materialIds = null;
        }
    }

    internal sealed class C3BuildingDecalTemplate : IDisposable
    {
        private readonly C3DecalInstance resources;
        public C3BuildingDecalTemplate(C3DecalInstance resources, float epsilon)
        {
            this.resources = resources;
            Epsilon = epsilon;
            Shape = C3TerrainIndicator.TerrainGrid(resources.Meshes[0], Material);
            C3TerrainIndicator.Enable(Material, Mathf.Max(epsilon, 0.02f), overlay: false);
            resources.Reloaded += RefreshTurned;
        }
        public float Epsilon { get; }
        public Material Material => resources.MeshMaterials[0];
        public Mesh Shape { get; }

        private readonly (Mesh Shape, Material Material)?[] turned = new (Mesh, Material)?[4];

        // The decal of a building turned by quarters (C3BuildingTurn): its
        // terrain grid projects along the world's axes, so a turn takes a
        // turned mesh of its own rather than a turned transform.
        public (Mesh Shape, Material Material) Turned(int quarters)
        {
            quarters &= 3;
            if (quarters == 0) return (Shape, Material);
            if (turned[quarters] is { } made) return made;
            Mesh source = UnityEngine.Object.Instantiate(resources.Meshes[0]);
            Quaternion turn = Quaternion.Euler(0f, 90f * quarters, 0f);
            Vector3[] vertices = source.vertices;
            for (int index = 0; index < vertices.Length; index++) vertices[index] = turn * vertices[index];
            source.vertices = vertices;
            source.RecalculateBounds();
            var material = new Material(Material);
            Mesh shape = C3TerrainIndicator.TerrainGrid(source, material);
            UnityEngine.Object.Destroy(source);
            turned[quarters] = (shape, material);
            return (shape, material);
        }

        // A turned copy keeps its own grid over the reloaded material.
        private void RefreshTurned()
        {
            foreach (var made in turned)
            {
                if (made is not { } each) continue;
                Vector4 bounds = each.Material.GetVector("_C3GridBounds");
                Vector4 uvX = each.Material.GetVector("_C3GridUvX");
                Vector4 uvZ = each.Material.GetVector("_C3GridUvZ");
                Vector4 origin = each.Material.GetVector("_C3GridUvOrigin");
                each.Material.CopyPropertiesFromMaterial(Material);
                each.Material.SetVector("_C3GridBounds", bounds);
                each.Material.SetVector("_C3GridUvX", uvX);
                each.Material.SetVector("_C3GridUvZ", uvZ);
                each.Material.SetVector("_C3GridUvOrigin", origin);
            }
        }

        public void Dispose()
        {
            resources.Reloaded -= RefreshTurned;
            C3GeneratedObject.Destroy(Shape);
            foreach (var made in turned)
                if (made is { } each)
                {
                    C3GeneratedObject.Destroy(each.Shape);
                    UnityEngine.Object.Destroy(each.Material);
                }
            resources.Destroy();
        }
    }

    internal sealed class C3ReplicaRenderTemplate
    {
        public C3ReplicaRenderTemplate(
            C3RenderResourceGroup resources,
            C3MapObjectBuilder.ObjectInstance instance,
            C3ObjectPresentationMetadata metadata,
            C3ObjectRenderAsset animation,
            bool hasAnimation,
            C3MapObjectBuilder.ObjectInstance[]? constructionStages,
            C3BuildingDecalTemplate? decal,
            bool rollsPose)
        {
            Resources = resources;
            RollsPose = rollsPose;
            Decal = decal;
            Instance = instance;
            Metadata = metadata;
            Animation = animation;
            HasAnimation = hasAnimation;
            ConstructionStages = constructionStages ??
                Array.Empty<C3MapObjectBuilder.ObjectInstance>();
        }

        public C3BuildingDecalTemplate? Decal { get; }
        public C3RenderResourceGroup Resources { get; }
        public C3MapObjectBuilder.ObjectInstance Instance { get; }
        public C3ObjectPresentationMetadata Metadata { get; }
        public C3ObjectRenderAsset Animation { get; }
        public bool HasAnimation { get; }
        public IReadOnlyList<C3MapObjectBuilder.ObjectInstance>
            ConstructionStages { get; }
        // The entity's pose holds only the placement yaw (a site placed in
        // the match, standing or ruined), so the root's default roll turns
        // the model (C3ReplicaRenderBinder).
        public bool RollsPose { get; }
        internal C3ReplicaRenderBinder.TemplateData? BindData { get; set; }
    }

    internal readonly struct C3ObjectPresentationMetadata
    {
        private C3ObjectPresentationMetadata(
            C3SelectionHighlightStyle highlightStyle,
            bool hasSelectionBounds,
            float3 localBoundsCenter,
            float3 localBoundsExtents,
            float3 drawnBoundsCenter,
            float3 drawnBoundsExtents,
            bool usesCustomSpaceBounds,
            float2 customSpaceBoundsMinimum,
            float2 customSpaceBoundsMaximum,
            bool usesCustomRayBounds,
            float3 customRayBoundsMinimum,
            float3 customRayBoundsMaximum,
            bool usesCustomRayTransform,
            float3 customRaySceneScale,
            float4x4 customRayLocalMatrix,
            bool collisionDetectionEnabled)
        {
            HighlightStyle = highlightStyle;
            HasSelectionBounds = hasSelectionBounds;
            LocalBoundsCenter = localBoundsCenter;
            LocalBoundsExtents = localBoundsExtents;
            DrawnBoundsCenter = drawnBoundsCenter;
            DrawnBoundsExtents = drawnBoundsExtents;
            UsesCustomSpaceBounds = usesCustomSpaceBounds;
            CustomSpaceBoundsMinimum = customSpaceBoundsMinimum;
            CustomSpaceBoundsMaximum = customSpaceBoundsMaximum;
            UsesCustomRayBounds = usesCustomRayBounds;
            CustomRayBoundsMinimum = customRayBoundsMinimum;
            CustomRayBoundsMaximum = customRayBoundsMaximum;
            UsesCustomRayTransform = usesCustomRayTransform;
            CustomRaySceneScale = customRaySceneScale;
            CustomRayLocalMatrix = customRayLocalMatrix;
            CollisionDetectionEnabled = collisionDetectionEnabled;
        }

        public C3SelectionHighlightStyle HighlightStyle { get; }
        public bool HasSelectionBounds { get; }
        public float3 LocalBoundsCenter { get; }
        public float3 LocalBoundsExtents { get; }
        public float3 DrawnBoundsCenter { get; }
        public float3 DrawnBoundsExtents { get; }
        public bool UsesCustomSpaceBounds { get; }
        public float2 CustomSpaceBoundsMinimum { get; }
        public float2 CustomSpaceBoundsMaximum { get; }
        public bool UsesCustomRayBounds { get; }
        public float3 CustomRayBoundsMinimum { get; }
        public float3 CustomRayBoundsMaximum { get; }
        public bool UsesCustomRayTransform { get; }
        public float3 CustomRaySceneScale { get; }
        public float4x4 CustomRayLocalMatrix { get; }
        public bool CollisionDetectionEnabled { get; }

        public static C3ObjectPresentationMetadata Create(
            C3MapObjectBuilder.ObjectInstance instance,
            C3ObjectCatalog objects,
            IReadOnlyList<Mesh> meshes,
            IReadOnlyList<C3MapObjectBuilder.ObjectInstance> constructionStages)
        {
            C3SelectionHighlightStyle highlight = instance.Kind switch
            {
                C3MapObjectKind.Building => BuildingHighlight(instance.Collision),
                _ => C3SelectionHighlightStyle.Unit
            };
            // A ship's ring and order pick fit its hull: its sails, paddles,
            // flags and ladder reach far past it. A ship with an objcustom.cfg
            // CustomAABB is picked by that box; the original ferry instead
            // picks by an 8.5 m square (its hull box commented out), which
            // ours replaces on purpose.
            bool ship = objects.Ships.Children(instance.Record.BaseName).Count > 0;
            bool hasActorSelectionBounds = TryLocalSelectionBounds(
                instance.Parts,
                ship,
                part => part.Asset.SelectionBounds,
                out Bounds localBounds);
            // Where a selection click can meet it (C3SelectionPicker): any
            // part of the finished object or a construction stage, in any
            // animation frame.
            if (!TryLocalSelectionBounds(
                    instance.Parts.Concat(constructionStages.SelectMany(stage => stage.Parts)).ToArray(), false,
                    part => meshes[part.Asset.MeshIndex].bounds, out Bounds drawnBounds))
                drawnBounds = localBounds;
            C3ObjectSelectionBoundsDefinition selectionBounds =
                instance.Collision.SelectionBounds;
            bool hullBox = objects.TryGetHullBox(instance.Record.BaseName, out var hull);
            float3 rayMinimum = hullBox ? hull.Minimum : (float3)selectionBounds.Minimum;
            float3 rayMaximum = hullBox ? hull.Maximum : (float3)selectionBounds.Maximum;
            bool usesCustomSpaceBounds =
                selectionBounds.UseCustomAabbInSpacePartition;
            float2 customSpaceBoundsMinimum = new(
                selectionBounds.Minimum.x,
                -selectionBounds.Maximum.y);
            float2 customSpaceBoundsMaximum = new(
                selectionBounds.Maximum.x,
                -selectionBounds.Minimum.y);
            // cbdCustom bounds use the original's world axes: X/right, Y/up, Z/forward.
            // Position import mirrors the original's Z into Unity, so the non-transformed
            // click path is root + (X, Y, -Z).
            float3 customRayBoundsMinimum = new(
                rayMinimum.x,
                rayMinimum.y,
                -rayMaximum.z);
            float3 customRayBoundsMaximum = new(
                rayMaximum.x,
                rayMaximum.y,
                -rayMinimum.z);
            return new C3ObjectPresentationMetadata(
                highlight,
                usesCustomSpaceBounds || hasActorSelectionBounds,
                localBounds.center,
                localBounds.extents,
                drawnBounds.center,
                drawnBounds.extents,
                usesCustomSpaceBounds,
                customSpaceBoundsMinimum,
                customSpaceBoundsMaximum,
                selectionBounds.UsesCustomRayBounds || hullBox,
                customRayBoundsMinimum,
                customRayBoundsMaximum,
                selectionBounds.UseCustomTransformed,
                new float3(
                    instance.SelectionScale.x,
                    instance.SelectionScale.y,
                    instance.SelectionScale.z),
                ToFloat4x4(instance.SelectionLocalMatrix),
                instance.Collision.CollisionDetectionEnabled);
        }

        private static float4x4 ToFloat4x4(Matrix4x4 matrix)
        {
            return new float4x4(
                ToFloat4(matrix.GetColumn(0)),
                ToFloat4(matrix.GetColumn(1)),
                ToFloat4(matrix.GetColumn(2)),
                ToFloat4(matrix.GetColumn(3)));
        }

        private static float4 ToFloat4(Vector4 value)
        {
            return new float4(value.x, value.y, value.z, value.w);
        }

        private static bool TryLocalSelectionBounds(
            IReadOnlyList<C3MapObjectBuilder.PartInstance> parts,
            bool mainOnly,
            Func<C3MapObjectBuilder.PartInstance, Bounds> bounds,
            out Bounds result)
        {
            bool initialized = false;
            result = default;
            foreach (C3MapObjectBuilder.PartInstance part in parts)
            {
                if (mainOnly && !part.IsMain) continue;
                Bounds source = bounds(part);
                Vector3 minimum = source.min;
                Vector3 maximum = source.max;
                for (int corner = 0; corner < 8; corner++)
                {
                    Vector3 point = part.LocalMatrix.MultiplyPoint3x4(new Vector3(
                        (corner & 1) == 0 ? minimum.x : maximum.x,
                        (corner & 2) == 0 ? minimum.y : maximum.y,
                        (corner & 4) == 0 ? minimum.z : maximum.z));
                    if (!initialized)
                    {
                        result = new Bounds(point, Vector3.zero);
                        initialized = true;
                    }
                    else
                    {
                        result.Encapsulate(point);
                    }
                }
            }

            return initialized;
        }

        private static C3SelectionHighlightStyle BuildingHighlight(
            C3ObjectCollisionDefinition collision)
        {
            C3ObjectCollisionMaskDefinition mask = collision.NavigationMask;
            if (!mask.IsValid)
            {
                return C3SelectionHighlightStyle.Hidden;
            }

            int minimumColumn = int.MaxValue;
            int maximumColumn = int.MinValue;
            int minimumRow = int.MaxValue;
            int maximumRow = int.MinValue;
            for (int row = 0; row < mask.Rows.Length; row++)
            {
                for (int column = 0; column < mask.Rows[row].Length; column++)
                {
                    if (mask.Rows[row][column] != '1')
                    {
                        continue;
                    }

                    minimumColumn = Math.Min(minimumColumn, column);
                    maximumColumn = Math.Max(maximumColumn, column);
                    minimumRow = Math.Min(minimumRow, row);
                    maximumRow = Math.Max(maximumRow, row);
                }
            }

            if (minimumColumn == int.MaxValue)
            {
                return C3SelectionHighlightStyle.Hidden;
            }

            int occupiedWidth = maximumColumn - minimumColumn + 1;
            int occupiedHeight = maximumRow - minimumRow + 1;
            int middleSize = (occupiedWidth + occupiedHeight) / 2;
            return middleSize switch
            {
                <= 2 => C3SelectionHighlightStyle.Hidden,
                <= 4 => C3SelectionHighlightStyle.BuildingSmallSoft,
                <= 7 => C3SelectionHighlightStyle.BuildingSmallStrong,
                <= 11 => C3SelectionHighlightStyle.BuildingLargeSoft,
                _ => C3SelectionHighlightStyle.BuildingLargeStrong
            };
        }
    }
}
