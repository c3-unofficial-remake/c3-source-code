// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Gameplay;
using Unity.Mathematics;

namespace C3Objects
{
    public enum C3EnvironmentResourceKind : byte
    {
        Wood = 1,
        Stone = 2
    }

    public interface IC3ObjectCatalog
    {
        IReadOnlyList<C3ConstructionAssetMetadata> ConstructionAssetMetadata {
            get;
        }

        bool TryGetResourcePoint(string objectSid, out float2 point);
    }
}
