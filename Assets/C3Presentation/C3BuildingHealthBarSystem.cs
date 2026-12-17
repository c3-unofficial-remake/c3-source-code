// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using C3Objects;
using C3World;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine.InputSystem;
using C3Replication;

namespace C3Presentation
{
    // A building with a world HP bar this frame and how full it is. The
    // building's HUD column draws it (C3ResourceIconSystem).
    internal struct C3HealthBar
    {
        public Entity Entity;
        public ulong Id;
        public float HealthRatio;
    }

    // Which buildings show a world HP bar, by the original's rules; where and
    // how it draws is the building HUD's (C3ResourceIconSystem).
    [DisableAutoCreation]
    [UpdateInGroup(typeof(PresentationSystemGroup))]
    [UpdateAfter(typeof(C3ReplicaEntitiesGraphicsSystem))]
    [UpdateAfter(typeof(C3ClientFogSystem))]
    [UpdateBefore(typeof(Unity.Rendering.EntitiesGraphicsSystem))]
    internal partial class C3BuildingHealthBarSystem : SystemBase
    {
        private NativeList<C3HealthBar> bars;
        private EntityQuery candidates;
        private bool active;
        internal int VisibleBarCount => bars.Length;
        internal NativeArray<C3HealthBar>.ReadOnly Bars => bars.AsArray().AsReadOnly();

        protected override void OnCreate()
        {
            bars = new NativeList<C3HealthBar>(Allocator.Persistent);
            candidates = new EntityQueryBuilder(Allocator.Temp)
                .WithAll<C3Building, C3Health, C3LifeState, C3Selectable, LocalTransform>()
                .Build(this);
        }

        public void SetPresentationActive(bool value) => active = value;

        protected override void OnUpdate()
        {
            bars.Clear();
            if (!active) return;
            var fog = World.GetExistingSystemManaged<C3ClientFogSystem>();
            Refresh(fog != null ? fog.View : default, Keyboard.current?.altKey.isPressed == true);
        }

        internal void Refresh(C3ClientFogView fog, bool forceShow = false)
        {
            bars.Clear();
            new CollectBars
            {
                Bars = bars,
                Identities = GetComponentLookup<WorldEntityIdentity>(true),
                Sites = GetComponentLookup<C3ConstructionSite>(true),
                Fog = fog,
                ForceShow = forceShow
            }.Run(candidates);
        }

        protected override void OnDestroy() => bars.Dispose();

        // The original ShowHUD and DoProgress share this rule for buildings
        // and mines. Selection and hover do not override the damaged filter;
        // unfinished sites are deliberately excluded.
        internal static bool ShowsBar(C3Health health, C3LifeState life, bool complete, bool visible) =>
            visible && complete && life.IsAlive && health.CurrentHitPoints > 0 &&
            health.MaximumHitPoints > 0 && health.CurrentHitPoints < health.MaximumHitPoints;

        // The original lifts the bar's top above the building's root by the
        // raw custom AABB's Y span plus a tenth of its X/Z diagonal, both in
        // the anchor's horizontal pixels. The axes are the AABB's own, as
        // the script reads them, whatever space the box is in.
        internal static float Lift(C3Selectable selectable)
        {
            float3 size = selectable.UsesCustomRayBounds != 0
                ? selectable.CustomRayBoundsMaximum - selectable.CustomRayBoundsMinimum
                : selectable.LocalBoundsExtents * 2f;
            return math.abs(size.y) + math.length(size.xz) * .1f;
        }

        [BurstCompile]
        private partial struct CollectBars : IJobEntity
        {
            public NativeList<C3HealthBar> Bars;
            [ReadOnly] public ComponentLookup<WorldEntityIdentity> Identities;
            [ReadOnly] public ComponentLookup<C3ConstructionSite> Sites;
            public C3ClientFogView Fog;
            public bool ForceShow;

            private void Execute(Entity entity, in C3Building building, in C3Health health,
                in C3LifeState life, in C3Selectable selectable, in LocalTransform transform)
            {
                if (!ForceShow && (selectable.UsesCustomRayTransform == 0 || selectable.UsesCustomSpaceBounds == 0)) return;
                bool complete = !Sites.HasComponent(entity) || Sites[entity].Status == C3ConstructionStatus.Complete;
                if (!ShowsBar(health, life, complete, Fog.IsVisible(transform.Position.xz))) return;
                Bars.Add(new C3HealthBar
                {
                    Entity = entity,
                    Id = Identities.HasComponent(entity) ? Identities[entity].Id.Value : 0,
                    HealthRatio = math.saturate(health.CurrentHitPoints / (float)health.MaximumHitPoints)
                });
            }
        }
    }
}
