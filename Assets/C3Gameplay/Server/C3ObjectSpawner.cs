// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Navigation;
using C3Objects;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Transforms;

namespace C3Gameplay
{
    // Where an object enters the authority world. Every world entity ID of a
    // running world comes from here, and an owned object takes what its
    // owner's research makes of its definition, so a unit trained, placed by
    // a cheat, a script or a mission, or read from a map is the same unit, and
    // so is a building built or placed.
    //
    // An object is created in its final archetype: the caller gathers the
    // types of everything it will be (Types, then OwnTypes, UnitTypes and its
    // own), creates the entity once, then sets the values (Own, InitUnit),
    // so a spawn costs one structural change rather than one per component.
    // The two halves must agree: a value set on a type never gathered
    // throws, but a type gathered and never set stays at its default
    // without a word.
    internal static class C3ObjectSpawner
    {
        // The world's ID sequence for a caller that allocates many: a system
        // keeps it from its creation, a batch holds it for the batch, so no ID
        // pays for a query of its own.
        public static EntityQuery IdSequence(EntityManager entities) =>
            entities.CreateEntityQuery(ComponentType.ReadWrite<C3WorldEntityIdSequence>());

        // One ID by itself.
        public static WorldEntityId AllocateId(EntityManager entities)
        {
            using EntityQuery sequence = IdSequence(entities);
            return AllocateId(sequence);
        }

        public static WorldEntityId AllocateId(EntityQuery sequence)
        {
            C3WorldEntityIdSequence next = sequence.GetSingleton<C3WorldEntityIdSequence>();
            var id = new WorldEntityId(next.Allocate());
            sequence.SetSingleton(next);
            return id;
        }

        // What every object has: its identity, content, kind and pose.
        public static NativeList<ComponentType> Types(Allocator allocator)
        {
            var types = new NativeList<ComponentType>(64, allocator);
            Include(types, ComponentType.ReadWrite<WorldEntityIdentity>());
            Include(types, ComponentType.ReadWrite<WorldContentReference>());
            Include(types, ComponentType.ReadWrite<WorldEntityType>());
            Include(types, ComponentType.ReadWrite<C3NavigationObstacleOwnerIdentity>());
            Include(types, ComponentType.ReadWrite<LocalTransform>());
            return types;
        }

        public static void Include(NativeList<ComponentType> types, ComponentType type)
        {
            if (!types.Contains(type)) types.Add(type);
        }

        public static void Include(NativeList<ComponentType> types, ComponentType[] set)
        {
            foreach (ComponentType type in set) Include(types, type);
        }

        // The entity of an object with nothing but what Types gives it.
        public static Entity Create(EntityManager entities, WorldEntityId id, ContentId content,
            WorldObjectKind kind, LocalTransform pose)
        {
            using NativeList<ComponentType> types = Types(Allocator.Temp);
            return Create(entities, types, id, content, kind, pose);
        }

        // The entity of an object in the archetype of types, which start with
        // Types; everything past the object's own values is left default.
        public static Entity Create(EntityManager entities, NativeList<ComponentType> types, WorldEntityId id,
            ContentId content, WorldObjectKind kind, LocalTransform pose)
        {
            Entity entity = entities.CreateEntity(entities.CreateArchetype(types.AsArray()));
            entities.SetComponentData(entity, new WorldEntityIdentity { Id = id });
            entities.SetComponentData(entity, new WorldContentReference { Id = content });
            entities.SetComponentData(entity, new WorldEntityType { Kind = kind });
            entities.SetComponentData(entity, new C3NavigationObstacleOwnerIdentity
            {
                StableId = id.Value,
                CanOwnObstacle = kind == WorldObjectKind.Unit ? (byte)0 : (byte)1
            });
            entities.SetComponentData(entity, pose);
            return entity;
        }

        // What an owned object has; Own sets it.
        public static void OwnTypes(NativeList<ComponentType> types, bool selectable)
        {
            Include(types, ComponentType.ReadWrite<WorldEntityOwner>());
            Include(types, ComponentType.ReadWrite<C3ReplicatedOwnershipState>());
            Include(types, ComponentType.ReadWrite<C3OwnershipReplication>());
            Include(types, ComponentType.ReadWrite<C3CaptureSchedule>());
            if (selectable) Include(types, ComponentType.ReadWrite<WorldEntitySelectable>());
            Include(types, ComponentType.ReadWrite<C3NationUnitIndex>());
            Include(types, ComponentType.ReadWrite<C3Health>());
            Include(types, ComponentType.ReadWrite<C3HealthRequest>());
            Include(types, ComponentType.ReadWrite<C3LifeState>());
            Include(types, ComponentType.ReadWrite<C3LifeRequest>());
        }

        // The owner's whole, living object of definition, with the hit points
        // and shield its owner's research gives it. A side without an economy
        // has researched nothing.
        public static void Own(EntityManager entities, Entity entity, PlayerSlotId owner,
            C3NationUnitIndex index, C3NationUnit definition)
        {
            entities.SetComponentData(entity, new WorldEntityOwner { SlotId = owner });
            entities.SetComponentData(entity, new C3ReplicatedOwnershipState
            {
                Revision = new C3TrackRevision(1),
                OwnerSlot = owner.Value
            });
            entities.SetComponentEnabled<C3OwnershipReplication>(entity, false);
            entities.SetComponentData(entity, index);
            C3ResearchHealthModifier research = Economy(entities, owner)?.HealthModifier(definition.Id) ?? default;
            int maximumHitPoints = research.MaximumHitPoints(definition);
            entities.SetComponentData(entity, new C3Health
            {
                CurrentHitPoints = maximumHitPoints,
                MaximumHitPoints = maximumHitPoints,
                CurrentShield = research.ShieldOf(definition)
            });
            entities.SetComponentData(entity, new C3LifeState { Kind = C3LifeKind.Alive });
        }

        // What a unit has; InitUnit sets it. A unit without a definition has
        // no capabilities.
        public static void UnitTypes(NativeList<ComponentType> types, C3NationUnit? definition,
            C3UnitCollisionBody collision, bool water)
        {
            Include(types, ComponentType.ReadWrite<C3Unit>());
            C3UnitEntityComponents.Types(types, collision);
            Include(types, ComponentType.ReadWrite<C3UnitNavigationTraversal>());
            if (water) Include(types, ComponentType.ReadWrite<C3Ship>());
            if (definition != null) C3UnitEntityComponents.CapabilityTypes(types, definition);
        }

        // A unit's body: it moves by motion at the speed its owner's research
        // gives definition, on the water or the land, and does what
        // definition can. Research completed later rewrites the speed of the
        // units that stand then.
        public static void InitUnit(EntityManager entities, Entity entity, C3NationUnit? definition,
            C3UnitMotionDefinition motion, C3UnitCollisionBody collision, bool water, ulong tick)
        {
            C3PlayerEconomyState? owner = definition != null && entities.HasComponent<WorldEntityOwner>(entity)
                ? Economy(entities, entities.GetComponentData<WorldEntityOwner>(entity).SlotId)
                : null;
            C3UnitLocomotion locomotion = motion.Resolve(
                owner?.DefinitionResearch(definition!.Id).SpeedFactor ?? C3DefinitionResearch.None.SpeedFactor);
            locomotion.TurnInPlace = water ? (byte)1 : (byte)0;
            C3UnitEntityComponents.Init(entities, entity, locomotion, collision);
            entities.SetComponentData(entity, new C3UnitNavigationTraversal
            {
                Kind = water ? C3NavigationTraversalKind.Water : C3NavigationTraversalKind.Land
            });
            if (definition != null) C3UnitEntityComponents.InitCapabilities(entities, entity, definition, tick);
        }

        private static C3PlayerEconomyState? Economy(EntityManager entities, PlayerSlotId owner) =>
            entities.World.GetExistingSystemManaged<C3PlayerEconomies>() is { } economies &&
            economies.TryGet(owner.Value, out C3PlayerEconomyState? economy) ? economy : null;
    }
}
