// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Gameplay;
using C3Navigation;
using C3Objects;
using C3Runtime;
using C3Terrain;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Rendering;
using Unity.Transforms;
using UnityEngine;
using UnityEngine.Rendering;
using C3Replication;

namespace C3Presentation
{
    // The decal is a GameObject, not part of the entity, so destroying its
    // site (a despawn, a dropped prediction) would leave it on the ground.
    // This survives the destruction until the decal is released.
    internal struct C3ConstructionDecalOwner : ICleanupComponentData
    {
    }

    internal sealed class C3ReplicaRenderBinder
    {
        private readonly EntityManager entityManager;
        private readonly World world;
        private readonly Dictionary<PrototypeKey, Entity> prototypes = new();
        private readonly Dictionary<BatchMaterialID, (C3RenderResourceGroup Resources, int Index)>
            materialSources = new();
        private readonly Dictionary<Entity, ConstructionDecalBinding>
            constructionDecals = new();
        private readonly C3GroundProjection ground;
        private readonly C3WorldCatalogs catalogs;
        private readonly int minimapLayer =
            Math.Max(0, LayerMask.NameToLayer(C3MinimapTerrainCapture.MinimapLayerName));

        public C3ReplicaRenderBinder(
            World world,
            EntityManager entityManager,
            C3GroundProjection ground)
        {
            this.world = world;
            this.entityManager = entityManager;
            this.ground = ground;
            catalogs = C3WorldCatalogAccess.Get(entityManager);
        }

        // Replicas of one template bind together: one archetype move for the
        // roots and one instantiation per part for the whole batch, from data
        // the template prepares on its first bind.
        public void Bind(
            NativeArray<Entity> roots,
            C3ReplicaRenderTemplate template,
            bool presentationActive,
            C3ControlSet controlledSlots)
        {
            TemplateData data = template.BindData ??= new TemplateData(template, catalogs);
            entityManager.AddComponent(roots, data.RootComponents);
            DecorateReplicas(roots, template, data, controlledSlots);
            CreateRenderParts(roots, template, data, presentationActive);
        }

        public void RemoveBinding(Entity root, List<Entity> children, bool keepConstructionDecal = false)
        {
            if (!keepConstructionDecal)
            {
                ReleaseConstructionDecal(root);
            }
            if (!entityManager.Exists(root) ||
                !entityManager.HasBuffer<LinkedEntityGroup>(root))
            {
                return;
            }

            DynamicBuffer<LinkedEntityGroup> group = entityManager.GetBuffer<
                LinkedEntityGroup>(root);
            for (int index = group.Length - 1; index >= 1; index--)
            {
                Entity child = group[index].Value;
                if (!entityManager.Exists(child) ||
                    !entityManager.HasComponent<C3PresentationRenderEntity>(child))
                {
                    continue;
                }

                group.RemoveAt(index);
                children.Add(child);
            }

            RemoveIfPresent<C3EntitiesGraphicsBinding>(root);
            RemoveIfPresent<C3ObjectAnimationRuntime>(root);
            RemoveIfPresent<C3AnimationStateDirty>(root);
            RemoveIfPresent<C3MapObject>(root);
            RemoveIfPresent<C3Owner>(root);
            RemoveIfPresent<C3Selectable>(root);
            RemoveIfPresent<C3Selected>(root);
            RemoveIfPresent<C3WheelRoll>(root);

            // The replica applier owns this dirty marker, before rendering is
            // attached. Do not remove it with the presentation decoration.
        }

        // False, and nothing changed, when the template is not shaped as the
        // one the parts were bound from (another season's model, a ruin's
        // next stage): those parts take no materials and are bound anew.
        public bool RefreshOwnerMaterials(Entity root, C3ReplicaRenderTemplate template)
        {
            DynamicBuffer<LinkedEntityGroup> members = entityManager.GetBuffer<LinkedEntityGroup>(root);
            for (int index = 0; index < members.Length; index++)
            {
                Entity part = members[index].Value;
                if (entityManager.HasComponent<C3RenderPart>(part) &&
                    entityManager.GetComponentData<C3RenderPart>(part).PartIndex >= OwnerInstance(part, template).Parts.Length)
                    return false;
            }

            foreach (LinkedEntityGroup member in entityManager.GetBuffer<LinkedEntityGroup>(root))
            {
                Entity part = member.Value;
                if (!entityManager.HasComponent<C3RenderPart>(part)) continue;
                C3MapObjectBuilder.ObjectInstance instance = OwnerInstance(part, template);
                C3ObjectRenderAsset asset = instance.Parts[entityManager.GetComponentData<C3RenderPart>(part).PartIndex].Asset;
                BatchMaterialID material = template.Resources.MaterialId(asset.MaterialIndex);
                MaterialMeshInfo info = entityManager.GetComponentData<MaterialMeshInfo>(part);
                entityManager.SetComponentData(part, new MaterialMeshInfo(material, info.MeshID, info.SubMesh));
                materialSources[material] = (template.Resources, asset.MaterialIndex);
            }
            C3MapObject mapObject = entityManager.GetComponentData<C3MapObject>(root);
            mapObject.PlayerName = new FixedString64Bytes(template.Instance.Record.PlayerName ?? string.Empty);
            entityManager.SetComponentData(root, mapObject);
            return true;
        }

        private C3MapObjectBuilder.ObjectInstance OwnerInstance(Entity part, C3ReplicaRenderTemplate template)
        {
            if (!entityManager.HasComponent<C3ConstructionRenderVariant>(part)) return template.Instance;
            byte stage = entityManager.GetComponentData<C3ConstructionRenderVariant>(part).Value;
            return stage < template.ConstructionStages.Count ? template.ConstructionStages[stage] : template.Instance;
        }

        // Every part carries a zero fade and sink (no effect in the shader),
        // so a death only writes values and never moves a part's archetype.
        public bool HasCorpseStages(Entity root)
        {
            if (!entityManager.HasBuffer<LinkedEntityGroup>(root))
            {
                return false;
            }

            DynamicBuffer<LinkedEntityGroup> members = entityManager.GetBuffer<LinkedEntityGroup>(root);
            for (int index = 0; index < members.Length; index++)
            {
                Entity part = members[index].Value;
                if (entityManager.HasComponent<C3CorpseFade>(part))
                {
                    return entityManager.GetComponentData<C3CorpseFade>(part).Value.w > 0f;
                }
            }

            return false;
        }

        // A land corpse's parts switch to the blended copies of their
        // materials and carry its fade and sink (C3CorpseStages).
        public void ApplyCorpseStages(Entity root, float4 fade, float4 sink)
        {
            if (!entityManager.HasBuffer<LinkedEntityGroup>(root))
            {
                return;
            }

            DynamicBuffer<LinkedEntityGroup> members = entityManager.GetBuffer<LinkedEntityGroup>(root);
            for (int index = 0; index < members.Length; index++)
            {
                Entity part = members[index].Value;
                if (!entityManager.HasComponent<C3CorpseFade>(part))
                {
                    continue;
                }

                MaterialMeshInfo info = entityManager.GetComponentData<MaterialMeshInfo>(part);
                if (materialSources.TryGetValue(info.MaterialID, out var source))
                {
                    entityManager.SetComponentData(part, new MaterialMeshInfo(
                        source.Resources.CorpseMaterialId(source.Index), info.MeshID, info.SubMesh));
                }

                entityManager.SetComponentData(part, new C3CorpseFade { Value = fade });
                entityManager.SetComponentData(part, new C3CorpseSink { Value = sink });
            }
        }

        public void DestroyPrototypes()
        {
            foreach (Entity prototype in prototypes.Values)
            {
                if (entityManager.Exists(prototype))
                {
                    entityManager.DestroyEntity(prototype);
                }
            }

            prototypes.Clear();
            materialSources.Clear();
            foreach (ConstructionDecalBinding decal in constructionDecals.Values)
            {
                decal.Dispose();
            }

            constructionDecals.Clear();
        }

        public void ReleaseOrphanedConstructionDecals(EntityQuery orphans)
        {
            using NativeArray<Entity> roots = orphans.ToEntityArray(Allocator.Temp);
            foreach (Entity root in roots) ReleaseConstructionDecal(root);
        }

        public void SetConstructionDecalsActive(bool value)
        {
            foreach (ConstructionDecalBinding decal in constructionDecals.Values)
            {
                decal.SetActive(value);
            }
        }

        private void DecorateReplicas(
            NativeArray<Entity> roots,
            C3ReplicaRenderTemplate template,
            TemplateData data,
            C3ControlSet controlledSlots)
        {
            C3MapObjectBuilder.ObjectInstance instance = template.Instance;
            using NativeList<Entity> resources = new(Allocator.Temp);
            using NativeList<Entity> owned = new(Allocator.Temp);
            foreach (Entity entity in roots)
            {
                bool selectable = entityManager.HasComponent<WorldEntitySelectable>(entity);
                entityManager.SetComponentData(entity, new C3MapObject
                {
                    SerializedIndex = instance.Record.SerializedIndex,
                    Kind = instance.Kind,
                    IsPlayable = selectable ? (byte)1 : (byte)0,
                    BaseName = data.BaseName,
                    PlayerName = data.PlayerName
                });
                if (!template.Metadata.HasSelectionBounds) continue;
                if (entityManager.HasComponent<C3SurfaceResource>(entity) &&
                    entityManager.GetComponentData<C3SurfaceResource>(entity).IsAvailable)
                {
                    resources.Add(entity);
                }
                // A predicted site looks like the server's but is not an object
                // anyone can select.
                else if (selectable && !entityManager.HasComponent<C3PredictedSite>(entity))
                {
                    owned.Add(entity);
                }
            }

            if (resources.Length > 0)
            {
                entityManager.AddComponent<C3Selectable>(resources.AsArray());
                foreach (Entity entity in resources)
                    entityManager.SetComponentData(entity, Selectable(entity, template.Metadata, true));
            }

            if (owned.Length == 0) return;
            entityManager.AddComponent(owned.AsArray(), new ComponentTypeSet(
                ComponentType.ReadWrite<C3Owner>(), ComponentType.ReadWrite<C3Selectable>(),
                ComponentType.ReadWrite<C3Selected>()));
            foreach (Entity entity in owned)
            {
                WorldEntityOwner owner = entityManager.GetComponentData<WorldEntityOwner>(entity);
                entityManager.SetComponentData(entity, new C3Owner
                {
                    // Zero marks the interface player's objects: every controlled slot.
                    PlayerIndex = controlledSlots.Contains(owner.SlotId) ? 0 : 1
                });
                entityManager.SetComponentData(entity, Selectable(entity, template.Metadata, false));
                entityManager.SetComponentEnabled<C3Selected>(entity, false);
            }
        }

        private C3Selectable Selectable(
            Entity entity,
            C3ObjectPresentationMetadata metadata,
            bool forceCollisionDetection)
        {
            C3NationUnit? definition = null;
            if (entityManager.HasComponent<C3NationUnitIndex>(entity))
            {
                C3NationUnitIndex index = entityManager.GetComponentData<
                    C3NationUnitIndex>(entity);
                definition = catalogs.NationUnits.DefinitionAt(index.BlobArrayIndex - 1);
            }

            WorldObjectKind kind = entityManager.GetComponentData<
                WorldEntityType>(entity).Kind;
            bool wall = definition?.Definition.Wall == true;
            C3SelectionGroup group = kind == WorldObjectKind.Building
                ? C3SelectionGroup.Building
                : entityManager.HasComponent<C3UnitNavigationTraversal>(entity) &&
                  entityManager.GetComponentData<C3UnitNavigationTraversal>(entity)
                      .Kind == C3NavigationTraversalKind.Water
                    ? C3SelectionGroup.Ship
                    : C3SelectionGroup.LandUnit;
            return new C3Selectable
            {
                Group = group,
                HighlightStyle = wall
                    ? C3SelectionHighlightStyle.Hidden
                    : metadata.HighlightStyle,
                IsWall = wall ? (byte)1 : (byte)0,
                LocalBoundsCenter = metadata.LocalBoundsCenter,
                LocalBoundsExtents = metadata.LocalBoundsExtents,
                DrawnBoundsCenter = metadata.DrawnBoundsCenter,
                DrawnBoundsExtents = metadata.DrawnBoundsExtents,
                UsesCustomSpaceBounds = metadata.UsesCustomSpaceBounds
                    ? (byte)1
                    : (byte)0,
                CustomSpaceBoundsMinimum = metadata.CustomSpaceBoundsMinimum,
                CustomSpaceBoundsMaximum = metadata.CustomSpaceBoundsMaximum,
                UsesCustomRayBounds = metadata.UsesCustomRayBounds
                    ? (byte)1
                    : (byte)0,
                CustomRayBoundsMinimum = metadata.CustomRayBoundsMinimum,
                CustomRayBoundsMaximum = metadata.CustomRayBoundsMaximum,
                UsesCustomRayTransform = metadata.UsesCustomRayTransform
                    ? (byte)1
                    : (byte)0,
                CustomRaySceneScale = metadata.CustomRaySceneScale,
                CustomRayLocalMatrix = metadata.CustomRayLocalMatrix,
                CollisionDetectionEnabled = forceCollisionDetection ||
                    metadata.CollisionDetectionEnabled
                    ? (byte)1
                    : (byte)0,
                CountryId = definition?.Id.NationSid ?? default,
                TypeId = definition?.Id.ObjectSid ?? default
            };
        }

        private void CreateRenderParts(
            NativeArray<Entity> roots,
            C3ReplicaRenderTemplate template,
            TemplateData data,
            bool presentationActive)
        {
            NativeArray<float4x4> rootMatrices = new(roots.Length, Allocator.Temp);
            NativeArray<RootState> states = new(roots.Length, Allocator.Temp);
            for (int index = 0; index < roots.Length; index++)
            {
                Entity root = roots[index];
                LocalTransform rootTransform = entityManager.GetComponentData<
                    LocalTransform>(root);
                float initialGroundHeight = ground.Height(
                    rootTransform.Position.x,
                    rootTransform.Position.z);
                // Dynamically constructed buildings use a synthetic template whose root
                // matrix carries the authored default orientation; the entity's own
                // transform only holds gameplay placement yaw. Imported map buildings
                // already bake that orientation into their pose, so the offset applies
                // to placed sites only, standing or ruined.
                if (template.RollsPose)
                {
                    rootTransform.Rotation = math.mul(
                        rootTransform.Rotation,
                        data.VisualRotationOffset);
                }

                rootMatrices[index] = rootTransform.ToMatrix();
                WorldObjectKind kind = entityManager.GetComponentData<WorldEntityType>(root).Kind;
                bool construction = entityManager.HasComponent<C3ConstructionSite>(
                    root) && template.ConstructionStages.Count == 4;
                byte desiredStage = 0;
                if (construction)
                {
                    C3ConstructionSite site = entityManager.GetComponentData<
                        C3ConstructionSite>(root);
                    desiredStage = site.Status == C3ConstructionStatus.Complete
                        ? (byte)4
                        : site.VisualStage;
                }

                bool hiddenInMine = entityManager.HasComponent<C3UnitActivity>(root) &&
                    entityManager.GetComponentData<C3UnitActivity>(root).Kind ==
                        C3UnitActivityKind.Interior;
                RootState state = new()
                {
                    Visible = presentationActive && !hiddenInMine,
                    DeadBuilding = entityManager.HasComponent<C3Building>(root) &&
                        entityManager.HasComponent<C3LifeState>(root) &&
                        !entityManager.GetComponentData<C3LifeState>(root).IsAlive,
                    DesiredStage = desiredStage,
                    // Unowned scenery of the env player joins the minimap image.
                    // Ownership only moves between players, so the layer holds for life.
                    Variant = (construction ? 2 : 0) |
                        (data.EnvironmentPlayer && kind != WorldObjectKind.Unit &&
                         !entityManager.HasComponent<WorldEntityOwner>(root) ? 1 : 0)
                };
                states[index] = state;

                if (template.HasAnimation)
                {
                    entityManager.SetComponentData(root, data.Animation);
                    entityManager.SetComponentEnabled<C3AnimationStateDirty>(root, false);
                }

                entityManager.SetComponentEnabled<C3PresentationTransformDirty>(root, false);
                DynamicBuffer<LinkedEntityGroup> group = entityManager.GetBuffer<LinkedEntityGroup>(root);
                if (group.Length == 0)
                {
                    group.Add(root);
                }

                entityManager.SetComponentData(
                    root,
                    new C3EntitiesGraphicsBinding
                    {
                        InitialGroundHeight = initialGroundHeight,
                        VisualRotationOffset = data.VisualRotationOffset,
                        Floats = kind == WorldObjectKind.Environment && data.Floats,
                        KeepsHeight = data.KeepsHeight
                    });
                if (construction)
                {
                    CreateConstructionDecal(
                        root,
                        template,
                        rootTransform,
                        state.Visible);
                }
            }

            using NativeList<int> batch = new(roots.Length, Allocator.Temp);
            for (int variant = 0; variant < 4; variant++)
            {
                batch.Clear();
                for (int index = 0; index < roots.Length; index++)
                {
                    if (states[index].Variant == variant) batch.Add(index);
                }

                if (batch.Length == 0) continue;
                int layer = (variant & 1) != 0 ? minimapLayer : 0;
                if ((variant & 2) != 0)
                {
                    for (byte stage = 0; stage < 4; stage++)
                    {
                        CreateRenderParts(roots, batch, rootMatrices, states, template.Resources,
                            template.ConstructionStages[stage], data.Stages[stage], data.Animation, layer, stage);
                    }

                    CreateRenderParts(roots, batch, rootMatrices, states, template.Resources,
                        template.Instance, data.Parts, data.Animation, layer, constructionVariant: 4);
                }
                else
                {
                    CreateRenderParts(roots, batch, rootMatrices, states, template.Resources,
                        template.Instance, data.Parts, data.Animation, layer, constructionVariant: null);
                }
            }

            C3PresentationDirtyQueueCommands.EnqueueBound(world, entityManager, roots, template.HasAnimation);
        }
        private void CreateConstructionDecal(
            Entity root, C3ReplicaRenderTemplate template,
            LocalTransform rootTransform, bool presentationActive)
        {
            if (template.Decal is not C3BuildingDecalTemplate decal) return;
            (Mesh mesh, Material material) = decal.Turned(C3BuildingTurn.Of(entityManager, root));
            GameObject gameObject = new("C3 Construction Decal");
            gameObject.transform.position = new Vector3(rootTransform.Position.x, 0, rootTransform.Position.z);
            gameObject.AddComponent<MeshFilter>().sharedMesh = mesh;
            MeshRenderer renderer = gameObject.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = material;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = true;
            C3GeneratedObject.MarkHierarchy(gameObject);
            gameObject.SetActive(presentationActive);
            constructionDecals.Add(root, new ConstructionDecalBinding(gameObject, decal));
            entityManager.AddComponent<C3ConstructionDecalOwner>(root);
        }

        private void ReleaseConstructionDecal(Entity root)
        {
            if (entityManager.Exists(root)) entityManager.RemoveComponent<C3ConstructionDecalOwner>(root);
            if (!constructionDecals.Remove(
                    root,
                    out ConstructionDecalBinding decal))
            {
                return;
            }

            decal.Dispose();
        }

        // The decal follows the drawn pose: an editor drag's preview (C3EditorObjectTool)
        // may stand and turn the building elsewhere.
        public bool HasConstructionDecal(Entity root) => constructionDecals.ContainsKey(root);

        public void MoveConstructionDecal(Entity root, LocalTransform pose, C3EntitiesGraphicsBinding binding)
        {
            if (!constructionDecals.TryGetValue(root, out ConstructionDecalBinding decal)) return;
            LocalTransform drawn = binding.GroundedTransform(pose);
            float3 from = math.mul(pose.Rotation, math.forward());
            float3 to = math.mul(math.mul(drawn.Rotation, math.inverse(binding.VisualRotationOffset)), math.forward());
            int previewed = C3BuildingTurn.Nearest(math.degrees(math.atan2(to.x, to.z) - math.atan2(from.x, from.z)));
            decal.Move(drawn.Position, decal.Template.Turned(C3BuildingTurn.Of(entityManager, root) + previewed));
        }

        private void CreateRenderParts(
            NativeArray<Entity> roots,
            NativeList<int> batch,
            NativeArray<float4x4> rootMatrices,
            NativeArray<RootState> states,
            C3RenderResourceGroup resources,
            C3MapObjectBuilder.ObjectInstance instance,
            PartData[] partData,
            C3ObjectAnimationRuntime animation,
            int layer,
            byte? constructionVariant)
        {
            C3MapObjectBuilder.PartInstance[] parts = instance.Parts;
            using NativeArray<Entity> renderParts = new(batch.Length, Allocator.Temp);
            for (int index = 0; index < parts.Length; index++)
            {
                C3MapObjectBuilder.PartInstance part = parts[index];
                PartData shared = partData[index];
                entityManager.Instantiate(ResolvePrototype(resources, part.Asset, layer), renderParts);
                FixedList128Bytes<ComponentType> extras = new();
                if (part.GatheringToolVariant != C3GatheringToolVariant.None)
                    extras.Add(ComponentType.ReadWrite<C3GatheringToolRenderVariant>());
                if (constructionVariant.HasValue) extras.Add(ComponentType.ReadWrite<C3ConstructionRenderVariant>());
                if (part.Opening) extras.Add(ComponentType.ReadWrite<C3OpeningPart>());
                if (part.WheelRadius > 0f) extras.Add(ComponentType.ReadWrite<C3RenderPartWheel>());
                if (extras.Length > 0) entityManager.AddComponent(renderParts, new ComponentTypeSet(extras));

                for (int member = 0; member < batch.Length; member++)
                {
                    int rootIndex = batch[member];
                    Entity root = roots[rootIndex];
                    Entity renderPart = renderParts[member];
                    RootState state = states[rootIndex];
                    bool visible = state.Visible &&
                        part.GatheringToolVariant == C3GatheringToolVariant.None;
                    if (!part.IsMain && state.DeadBuilding)
                    {
                        visible = false;
                    }
                    if (part.GatheringToolVariant != C3GatheringToolVariant.None)
                    {
                        entityManager.SetComponentData(
                            renderPart,
                            new C3GatheringToolRenderVariant
                            {
                                Value = part.GatheringToolVariant
                            });
                    }
                    if (constructionVariant.HasValue)
                    {
                        visible &= state.DesiredStage == constructionVariant.Value;
                        entityManager.SetComponentData(
                            renderPart,
                            new C3ConstructionRenderVariant
                            {
                                Value = constructionVariant.Value
                            });
                    }

                    entityManager.SetComponentEnabled<MaterialMeshInfo>(
                        renderPart,
                        visible);
                    entityManager.SetComponentData(
                        renderPart,
                        new C3RenderPartLocalMatrix { Value = shared.LocalMatrix });
                    entityManager.SetComponentData(
                        renderPart,
                        new LocalToWorld
                        {
                            Value = math.mul(rootMatrices[rootIndex], shared.LocalMatrix)
                        });
                    entityManager.SetComponentData(
                        renderPart,
                        new C3RenderPart
                        {
                            Root = root,
                            PartIndex = index,
                            IsMain = part.IsMain ? (byte)1 : (byte)0
                        });
                    entityManager.SetComponentData(renderPart, shared.Animation);
                    entityManager.SetComponentData(
                        renderPart,
                        new C3AnimationState { Value = shared.Idle });
                    entityManager.SetComponentData(
                        renderPart,
                        new C3AnimationBlendSource { Value = shared.Idle });
                    entityManager.SetComponentData(
                        renderPart,
                        new C3AnimationTransition
                        {
                            Value = new float4(animation.Transition, 0f, 0f)
                        });
                    if (part.Opening)
                    {
                        entityManager.SetComponentData(renderPart, shared.Opening);
                        if (!entityManager.HasComponent<C3Gate>(root))
                            entityManager.AddComponentData(renderPart, new C3RenderPartTilt { Value = float4x4.identity });
                        if (entityManager.HasComponent<C3OpeningRoot>(root))
                        {
                            C3OpeningRoot opening = entityManager.GetComponentData<C3OpeningRoot>(root);
                            opening.Bound++;
                            entityManager.SetComponentData(root, opening);
                        }
                        else
                        {
                            entityManager.AddComponentData(root, new C3OpeningRoot { Bound = 1 });
                        }
                    }

                    if (part.WheelRadius > 0f)
                    {
                        entityManager.SetComponentData(renderPart, new C3RenderPartWheel
                        {
                            Radius = part.WheelRadius
                        });
                        if (!entityManager.HasComponent<C3WheelRoll>(root))
                        {
                            entityManager.AddComponentData(root, new C3WheelRoll
                            {
                                LastPosition = entityManager.GetComponentData<LocalTransform>(root).Position
                            });
                        }
                    }

                    entityManager.SetName(renderPart, "C3 Object Render Part");
                    entityManager.GetBuffer<LinkedEntityGroup>(root).Add(renderPart);
                }
            }
        }
        private Entity ResolvePrototype(
            C3RenderResourceGroup resources,
            C3ObjectRenderAsset asset,
            int layer)
        {
            PrototypeKey key = new(resources, asset.MeshIndex, asset.MaterialIndex, layer);
            if (prototypes.TryGetValue(key, out Entity prototype))
            {
                return prototype;
            }

            prototype = entityManager.CreateEntity();
            RenderMeshDescription description = new(
                shadowCastingMode: ShadowCastingMode.On,
                receiveShadows: true,
                layer: layer);
            RenderMeshUtility.AddComponents(
                prototype,
                entityManager,
                description,
                resources.MaterialMeshInfo(
                    asset.MaterialIndex,
                    asset.MeshIndex));
            AddIfMissing<LocalToWorld>(prototype);
            AddIfMissing<C3RenderPartLocalMatrix>(prototype);
            AddIfMissing<C3RenderPart>(prototype);
            AddIfMissing<C3RenderPartAnimation>(prototype);
            AddIfMissing<C3AnimationState>(prototype);
            AddIfMissing<C3AnimationBlendSource>(prototype);
            AddIfMissing<C3AnimationTransition>(prototype);
            AddIfMissing<C3PresentationRenderEntity>(prototype);
            AddIfMissing<C3CorpseFade>(prototype);
            AddIfMissing<C3CorpseSink>(prototype);
            if (resources.Sways(asset.MaterialIndex)) AddIfMissing<C3SwayingTree>(prototype);
            entityManager.AddComponent<Prefab>(prototype);
            materialSources[resources.MaterialId(asset.MaterialIndex)] = (resources, asset.MaterialIndex);
            entityManager.SetName(prototype, "C3 Render Part Prototype");
            prototypes.Add(key, prototype);
            return prototype;
        }

        private void AddIfMissing<T>(Entity entity)
            where T : unmanaged, IComponentData
        {
            if (!entityManager.HasComponent<T>(entity))
            {
                entityManager.AddComponent<T>(entity);
            }
        }

        private void RemoveIfPresent<T>(Entity entity)
            where T : unmanaged, IComponentData
        {
            if (entityManager.HasComponent<T>(entity))
            {
                entityManager.RemoveComponent<T>(entity);
            }
        }

        private static C3ObjectAnimationRuntime CreateAnimation(
            C3ReplicaRenderTemplate template, in C3AnimationNames names)
        {
            if (!template.HasAnimation)
            {
                return new C3ObjectAnimationRuntime
                {
                    Current = new float4(0f, 0f, 1f, 1f),
                    BlendSource = new float4(0f, 0f, 1f, 1f)
                };
            }

            C3ObjectRenderAsset asset = template.Animation;
            FixedList128Bytes<int2> clips = CreatePresentationClips(asset, names.Presentation);
            byte childTable = 0;
            foreach (C3MapObjectBuilder.PartInstance part in template.Instance.Parts)
                if (part.IsMain && !part.Asset.Skinned)
                    childTable = 1;
            float4 initial = new(
                0f,
                clips[(int)C3RenderedAnimationKind.Idle].x,
                1f,
                clips[(int)C3RenderedAnimationKind.Idle].y);
            return new C3ObjectAnimationRuntime
            {
                Current = initial,
                BlendSource = initial,
                Transition = float2.zero,
                Clips = clips,
                WeaponDeathClips = CreateWeaponDeathClips(asset, names.Deaths),
                IntervalSeconds = math.max(
                    asset.AnimationIntervalMilliseconds,
                    1) / 1000f,
                RenderedKind = (byte)C3RenderedAnimationKind.Idle,
                BlendSourceKind = (byte)C3RenderedAnimationKind.Idle,
                ChildTable = childTable
            };
        }

        private static C3RenderPartAnimation CreatePartAnimation(
            C3MapObjectBuilder.PartInstance part, in C3AnimationNames names) => new()
        {
            Clips = CreatePresentationClips(part.Asset, names.Presentation),
            WeaponDeathClips = CreateWeaponDeathClips(part.Asset, names.Deaths),
            LoopsIndependently = part.LoopsIndependently
        };

        // A death clip by the weapon drawn at death; a missing one is empty
        // and plays the plain death.
        private static FixedList32Bytes<int2> CreateWeaponDeathClips(
            C3ObjectRenderAsset asset, string[]? deaths)
        {
            FixedList32Bytes<int2> clips = new();
            foreach (string name in deaths ?? Array.Empty<string>())
            {
                C3ObjectAnimationClip clip = asset.Animations.Resolve(name, default);
                clips.Add(clip.FrameCount > 0 ? Clip(clip) : int2.zero);
            }

            return clips;
        }

        private static FixedList128Bytes<int2> CreatePresentationClips(
            C3ObjectRenderAsset asset, in C3PresentationClips names)
        {
            FixedList128Bytes<int2> clips = new();
            for (int index = 0;
                 index <= (int)C3RenderedAnimationKind.Dead;
                 index++)
            {
                clips.Add(Clip(ResolvePresentationClip(
                    asset.Animations,
                    (C3RenderedAnimationKind)index,
                    names)));
            }

            return clips;
        }

        private static C3ObjectAnimationClip ResolvePresentationClip(
            C3ObjectAnimationClipLibrary clips,
            C3RenderedAnimationKind kind,
            in C3PresentationClips names)
        {
            C3ObjectAnimationClip idle = clips.Default;
            return kind switch
            {
                C3RenderedAnimationKind.Idle => idle,
                C3RenderedAnimationKind.Moving => clips.Movement,
                C3RenderedAnimationKind.WalkingWithWood or C3RenderedAnimationKind.WalkingWithFood or
                    C3RenderedAnimationKind.WalkingWithStone =>
                    Resolve(clips, Role(names, kind), clips.Movement),
                _ => Resolve(clips, Role(names, kind), idle)
            };
        }

        // The data's role for a presentation state; Idle and Moving have none.
        internal static C3PresentationRole Role(in C3PresentationClips names, C3RenderedAnimationKind kind) => kind switch
        {
            C3RenderedAnimationKind.GatheringWood => names.GatheringWood,
            C3RenderedAnimationKind.GatheringStone => names.GatheringStone,
            C3RenderedAnimationKind.GatheringFood => names.GatheringFood,
            C3RenderedAnimationKind.WalkingWithWood => names.WalkingWithWood,
            C3RenderedAnimationKind.WalkingWithFood => names.WalkingWithFood,
            C3RenderedAnimationKind.WalkingWithStone => names.WalkingWithStone,
            C3RenderedAnimationKind.IdleWithWood => names.IdleWithWood,
            C3RenderedAnimationKind.IdleWithFood => names.IdleWithFood,
            C3RenderedAnimationKind.IdleWithStone => names.IdleWithStone,
            C3RenderedAnimationKind.Attacking => names.Attacking,
            C3RenderedAnimationKind.Building => names.Building,
            C3RenderedAnimationKind.Dead => names.Dead,
            _ => default
        };

        // The first of a role's clips the actor has, else the fallback.
        private static C3ObjectAnimationClip Resolve(C3ObjectAnimationClipLibrary clips, in C3PresentationRole role,
            C3ObjectAnimationClip fallback)
        {
            foreach (C3ClipChoice choice in role.Clips ?? Array.Empty<C3ClipChoice>())
            {
                C3ObjectAnimationClip clip = choice.Prefix ? clips.ResolvePrefix(choice.Name, default)
                    : clips.Resolve(choice.Name, default);
                if (clip.FrameCount > 0) return clip;
            }
            return fallback;
        }

        private static int2 Clip(C3ObjectAnimationClip clip) => new(
            clip.StartFrame,
            math.max(clip.FrameCount, 1));

        private static float4 PartIdleState(
            float4 timing,
            C3RenderPartAnimation animation)
        {
            int2 idle = animation.Clips[(int)C3RenderedAnimationKind.Idle];
            timing.y = idle.x;
            timing.w = idle.y;
            return timing;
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

        // What every bind of a template shares, built on its first bind.
        internal sealed class TemplateData
        {
            public TemplateData(C3ReplicaRenderTemplate template, C3WorldCatalogs catalogs)
            {
                C3MapObjectRecord record = template.Instance.Record;
                BaseName = new FixedString128Bytes(record.BaseName);
                PlayerName = new FixedString64Bytes(record.PlayerName ?? string.Empty);
                Floats = catalogs.Objects is C3ObjectCatalog objects && objects.Floats(record.BaseName);
                KeepsHeight = catalogs.Rules.IsBridgePiece(record.BaseName);
                EnvironmentPlayer = !C3MinimapTerrainCapture.NamesNonEnvironmentPlayer(record);
                C3AnimationNames names = catalogs.Objects is C3ObjectCatalog named ? named.AnimationNames : default;
                Animation = CreateAnimation(template, names);
                VisualRotationOffset = quaternion.identity;
                if (template.RollsPose)
                {
                    Quaternion rotation = template.Instance.RootMatrix.rotation;
                    VisualRotationOffset = new quaternion(rotation.x, rotation.y, rotation.z, rotation.w);
                }

                RootComponents = template.HasAnimation
                    ? new ComponentTypeSet(new[]
                    {
                        ComponentType.ReadWrite<C3MapObject>(), ComponentType.ReadWrite<C3EntitiesGraphicsBinding>(),
                        ComponentType.ReadWrite<C3PresentationTransformDirty>(), ComponentType.ReadWrite<LinkedEntityGroup>(),
                        ComponentType.ReadWrite<C3ObjectAnimationRuntime>(), ComponentType.ReadWrite<C3AnimationStateDirty>()
                    })
                    : new ComponentTypeSet(
                        ComponentType.ReadWrite<C3MapObject>(), ComponentType.ReadWrite<C3EntitiesGraphicsBinding>(),
                        ComponentType.ReadWrite<C3PresentationTransformDirty>(), ComponentType.ReadWrite<LinkedEntityGroup>());
                Parts = CreateParts(template.Instance, Animation, names);
                Stages = new PartData[template.ConstructionStages.Count][];
                for (int stage = 0; stage < Stages.Length; stage++)
                    Stages[stage] = CreateParts(template.ConstructionStages[stage], Animation, names);
            }

            public FixedString128Bytes BaseName { get; }
            public FixedString64Bytes PlayerName { get; }
            public bool Floats { get; }
            public bool KeepsHeight { get; }
            public bool EnvironmentPlayer { get; }
            public C3ObjectAnimationRuntime Animation { get; }
            public quaternion VisualRotationOffset { get; }
            public ComponentTypeSet RootComponents { get; }
            public PartData[] Parts { get; }
            public PartData[][] Stages { get; }

            private static PartData[] CreateParts(C3MapObjectBuilder.ObjectInstance instance,
                C3ObjectAnimationRuntime animation, in C3AnimationNames names)
            {
                var parts = new PartData[instance.Parts.Length];
                for (int index = 0; index < parts.Length; index++)
                {
                    C3MapObjectBuilder.PartInstance part = instance.Parts[index];
                    C3RenderPartAnimation partAnimation = CreatePartAnimation(part, names);
                    C3OpeningPart opening = default;
                    if (part.Opening)
                    {
                        C3ObjectAnimationClipLibrary openingClips = part.Asset.Animations;
                        opening = new C3OpeningPart
                        {
                            Open = Clip(openingClips.Resolve("open", openingClips.Default)),
                            Close = Clip(openingClips.Resolve("close", openingClips.Default)),
                            FrameSeconds = part.Asset.AnimationIntervalMilliseconds / 1000f
                        };
                    }

                    parts[index] = new PartData(ToFloat4x4(part.LocalMatrix), partAnimation,
                        PartIdleState(animation.Current, partAnimation), opening);
                }

                return parts;
            }
        }

        internal readonly struct PartData
        {
            public PartData(float4x4 localMatrix, C3RenderPartAnimation animation, float4 idle, C3OpeningPart opening)
            {
                LocalMatrix = localMatrix;
                Animation = animation;
                Idle = idle;
                Opening = opening;
            }

            public float4x4 LocalMatrix { get; }
            public C3RenderPartAnimation Animation { get; }
            public float4 Idle { get; }
            public C3OpeningPart Opening { get; }
        }

        private struct RootState
        {
            public bool Visible;
            public bool DeadBuilding;
            public byte DesiredStage;
            // Bit 1 draws the construction stages, bit 0 the minimap layer.
            public int Variant;
        }

        private readonly struct PrototypeKey : IEquatable<PrototypeKey>
        {
            public PrototypeKey(
                C3RenderResourceGroup resources,
                int mesh,
                int material,
                int layer)
            {
                Resources = resources;
                Mesh = mesh;
                Material = material;
                Layer = layer;
            }

            private C3RenderResourceGroup Resources { get; }
            private int Mesh { get; }
            private int Material { get; }
            private int Layer { get; }

            public bool Equals(PrototypeKey other)
            {
                return ReferenceEquals(Resources, other.Resources) &&
                    Mesh == other.Mesh &&
                    Material == other.Material &&
                    Layer == other.Layer;
            }

            public override bool Equals(object obj)
            {
                return obj is PrototypeKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                return HashCode.Combine(Resources, Mesh, Material, Layer);
            }
        }

        private readonly struct ConstructionDecalBinding
        {
            public ConstructionDecalBinding(
                GameObject gameObject, C3BuildingDecalTemplate template)
            {
                GameObject = gameObject;
                Template = template;
            }

            private GameObject GameObject { get; }
            public C3BuildingDecalTemplate Template { get; }

            public void Move(float3 position, (Mesh Shape, Material Material) turned)
            {
                GameObject.transform.position = new Vector3(position.x, 0f, position.z);
                GameObject.GetComponent<MeshFilter>().sharedMesh = turned.Shape;
                GameObject.GetComponent<MeshRenderer>().sharedMaterial = turned.Material;
            }

            public void SetActive(bool value)
            {
                if (GameObject != null)
                {
                    GameObject.SetActive(value);
                }
            }

            public void Dispose()
            {
                C3GeneratedObject.Destroy(GameObject);
            }
        }
    }
}
