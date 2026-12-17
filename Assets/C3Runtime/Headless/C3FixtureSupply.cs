// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using C3World;
using Unity.Collections;
using Unity.Entities;

namespace C3Runtime
{
    // Measurement fixture of the whole-army battle4 benchmark: stock battle4
    // exhausts ammunition and upkeep before the guns arrive. The resource
    // owner applies the grant through its delivery requests.
    internal static class C3FixtureSupply
    {
        public static void Grant(EntityManager entities, int amount)
        {
            using EntityQuery players = entities.CreateEntityQuery(
                ComponentType.ReadOnly<C3PlayerResourceLedger>(),
                ComponentType.ReadWrite<C3ResourceDeliveryRequest>());
            using NativeArray<Entity> ledgers = players.ToEntityArray(Allocator.Temp);
            foreach (Entity player in ledgers)
            {
                DynamicBuffer<C3ResourceDeliveryRequest> deliveries =
                    entities.GetBuffer<C3ResourceDeliveryRequest>(player);
                foreach (C3ResourceKind kind in new[]
                         {
                             C3ResourceKind.Food, C3ResourceKind.Gold,
                             C3ResourceKind.Iron, C3ResourceKind.Coal
                         })
                {
                    deliveries.Add(new C3ResourceDeliveryRequest
                    {
                        Source = C3ResourceStatistic.Gathered,
                        Kind = kind,
                        Amount = amount
                    });
                }
            }
        }
    }
}
