// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Entities;

namespace C3Gameplay
{
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(InitializationSystemGroup), OrderLast = true)]
    public partial class C3CombatBootstrapSystem : SystemBase
    {
        private EntityQuery outboxes;
        private EntityQuery terrains;

        protected override void OnCreate()
        {
            outboxes = GetEntityQuery(
                ComponentType.ReadOnly<C3CombatWorkQueueState>());
            terrains = GetEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
        }

        protected override void OnDestroy()
        {
            if (terrains.CalculateEntityCount() == 1)
            {
                C3CombatTerrain terrain = terrains.GetSingleton<C3CombatTerrain>();
                if (terrain.Blob.IsCreated)
                {
                    terrain.Blob.Dispose();
                }
            }

            // A temporary query: a system query would also decide when this system runs.
            using EntityQuery territories = EntityManager.CreateEntityQuery(
                ComponentType.ReadOnly<C3World.C3CombatTerritoryGrid>());
            if (territories.CalculateEntityCount() == 1)
            {
                C3World.C3CombatTerritoryGrid territory =
                    territories.GetSingleton<C3World.C3CombatTerritoryGrid>();
                if (territory.Blob.IsCreated)
                {
                    territory.Blob.Dispose();
                }
            }
        }

        protected override void OnUpdate()
        {
            if (!outboxes.IsEmpty)
            {
                Enabled = false;
                return;
            }

            Entity outbox = EntityManager.CreateEntity(
                typeof(C3CombatWorkQueueState));
            EntityManager.AddBuffer<C3CombatEvent>(outbox);
            EntityManager.AddBuffer<C3DamageRequest>(outbox);
            EntityManager.AddBuffer<C3CaptureRequest>(outbox);
            EntityManager.AddBuffer<C3DeferredDestruction>(outbox);
            EntityManager.AddBuffer<C3CombatDecisionWork>(outbox);
            EntityManager.AddBuffer<C3CombatTurnWork>(outbox);
            EntityManager.AddBuffer<C3CombatReleaseWork>(outbox);
            EntityManager.AddBuffer<C3ProjectileLaunchRequest>(outbox);
            EntityManager.SetName(outbox, "C3 Combat Outbox");

            Enabled = false;
        }
    }
}
