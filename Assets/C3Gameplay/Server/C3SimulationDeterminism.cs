// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Entities;

namespace C3Gameplay
{
    // A server world's simulation options, a singleton the session copies in
    // when it builds the world (C3ServerOptions); tests set them per world
    // before stepping. A world without them simulates by Default.
    internal struct C3SimulationOptions : IComponentData
    {
        // Regression goldens use a controlled schedule (editor only).
        public bool ForceSequential;
        // Scenarios turn the move spread off to check exact cells.
        public bool MoveSpread;

        public static C3SimulationOptions Default => new() { MoveSpread = true };

        public static C3SimulationOptions Of(EntityManager entityManager)
        {
            using EntityQuery query = entityManager.CreateEntityQuery(ComponentType.ReadOnly<C3SimulationOptions>());
            return query.TryGetSingleton(out C3SimulationOptions options) ? options : Default;
        }

        public static void Set(EntityManager entityManager, C3SimulationOptions options)
        {
            using EntityQuery query = entityManager.CreateEntityQuery(ComponentType.ReadWrite<C3SimulationOptions>());
            if (query.TryGetSingletonEntity<C3SimulationOptions>(out Entity entity))
                entityManager.SetComponentData(entity, options);
            else
                entityManager.CreateSingleton(options, "C3 Simulation Options");
        }
    }

    // Player builds always use parallel production scheduling.
    internal static class C3SimulationDeterminism
    {
        internal static bool ForceSequential(EntityManager entityManager) =>
#if UNITY_EDITOR
            C3SimulationOptions.Of(entityManager).ForceSequential;
#else
            false;
#endif
    }
}
