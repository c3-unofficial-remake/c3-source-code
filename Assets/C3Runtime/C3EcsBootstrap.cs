// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Entities;
using UnityEngine.Scripting;

namespace C3Runtime
{
    [Preserve]
    public sealed class C3EcsBootstrap : ICustomBootstrap
    {
        public bool Initialize(string defaultWorldName)
        {
            World.DefaultGameObjectInjectionWorld = new World(
                "C3 Process Infrastructure",
                WorldFlags.Game);
            return true;
        }
    }
}
