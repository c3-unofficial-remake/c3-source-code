// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Lua;
using Unity.Mathematics;

namespace C3Scripting
{
    internal sealed partial class C3ClientScripts
    {
        // Why the "country/object" building may not stand unturned at the
        // point, as the client's placement ghost judges the ground and the
        // buildings there (C3ConstructionPlacementResult); Valid where it may.
        [C3ScriptFunction("terrain.placement")]
        private string Placement(string definition, float2 point) =>
            C3ServerScripts.PlacementVerdict(Client.World, definition, point, "client.terrain.placement");
    }
}
