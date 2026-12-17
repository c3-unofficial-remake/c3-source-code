// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Entities;

namespace C3Gameplay
{
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    [UpdateInGroup(typeof(InitializationSystemGroup), OrderFirst = true)]
    public partial class C3GameplayEventBootstrapSystem : SystemBase
    {
        protected override void OnUpdate()
        {
            if (SystemAPI.HasSingleton<C3GameplayEventQueue>())
            {
                Enabled = false;
                return;
            }

            Entity queue = EntityManager.CreateEntity(
                typeof(C3GameplayEventQueue));
            EntityManager.AddBuffer<C3GameplayEvent>(queue);
            EntityManager.SetName(queue, "C3 Gameplay Event Queue");
            Enabled = false;
        }
    }
}
