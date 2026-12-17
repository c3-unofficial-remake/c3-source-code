// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using C3Lua;
using C3World;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Scripting
{
    // How near a captor takes an object, an owner's unit protects one and
    // a captor holds a captured gun's shots: the game rules'.
    [C3LuaRecord]
    internal sealed class C3ScriptCaptureRules
    {
        public float CaptureRadius;
        public float ProtectionRadius;
        public float BlockShotRadius;
    }

    internal sealed partial class C3ServerScripts
    {
        // Changes a match rule as Continue would. Cheats can be set by
        // the match's script and the console.
        [C3ScriptFunction("rules.set")]
        private void SetRule(string key, string value)
        {
            if (key == "cheats") Trusted("server.rules.set");
            Edit(new C3WorldEdit { RuleKey = key, RuleValue = value }, "server.rules.set");
        }

        // The game rules' capture distances.
        [C3ScriptFunction("rules.capture")]
        private C3ScriptCaptureRules CaptureRules()
        {
            C3RuleCatalog rules = C3WorldCatalogAccess.Get(Entities).Rules;
            return new C3ScriptCaptureRules
            {
                CaptureRadius = rules.CaptureRadius, ProtectionRadius = rules.ProtectionRadius, BlockShotRadius = rules.BlockShotRadius
            };
        }

        // The tick the match's peace ends at, from its peace-time rule; 0
        // for a match without peace.
        [C3ScriptFunction("rules.peace_ends")]
        private double PeaceEnds()
        {
            using EntityQuery query = Entities.CreateEntityQuery(ComponentType.ReadOnly<C3PeacePeriod>());
            return query.TryGetSingleton(out C3PeacePeriod peace) ? peace.EndTick : 0;
        }

        // The side whose territory holds the point, as peace keeps it: the
        // slot it was claimed under (a teammate's where a team shares its
        // start); nil on a neutral region, unclaimed ground or off the map.
        [C3ScriptFunction("rules.territory")]
        private double? Territory(float2 point)
        {
            using EntityQuery query = Entities.CreateEntityQuery(ComponentType.ReadOnly<C3CombatTerritoryGrid>());
            if (!query.TryGetSingleton(out C3CombatTerritoryGrid grid) || !grid.Blob.IsCreated) return null;
            return grid.Blob.Value.TryGetOwner(point, out uint owner) ? owner : null;
        }
    }
}
