// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Gameplay;
using C3Lua;
using C3World;
using Unity.Entities;
using Unity.Mathematics;

namespace C3Scripting
{
    // An event the player's client shows: its kind (C3ReplicatedEventKind),
    // the tick it happened, the IDs of its source and target (0 for none),
    // where it happened and how high, the source's weapon slot, and for an
    // impact the medium it struck (C3ExplosionMedium).
    [C3LuaRecord]
    internal sealed class C3ScriptEvent
    {
        public C3ReplicatedEventKind Kind;
        public double Tick;
        public double Source;
        public double Target;
        public float2 Position;
        public float Height;
        public int Weapon;
        public C3ExplosionMedium Medium;
    }

    internal sealed partial class C3ClientScripts
    {
        // The events the client shows this frame (shots, impacts, deaths,
        // completions), oldest first: each comes once, as its tick is shown.
        [C3ScriptFunction("events")]
        private List<C3ScriptEvent> Events()
        {
            EntityManager entities = Entities;
            var answer = new List<C3ScriptEvent>();
            using EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<C3ClientEventTrackState>(),
                ComponentType.ReadOnly<C3VisualEvent>());
            if (query.IsEmpty) return answer;
            foreach (C3VisualEvent shown in entities.GetBuffer<C3VisualEvent>(query.GetSingletonEntity(), isReadOnly: true))
            {
                C3ReplicatedEvent value = shown.Value;
                answer.Add(new C3ScriptEvent
                {
                    Kind = value.Kind, Tick = value.Tick, Source = value.SourceEntityId, Target = value.TargetEntityId,
                    Position = value.Position.xz, Height = value.Position.y, Weapon = value.WeaponSlot,
                    Medium = value.Kind == C3ReplicatedEventKind.Impact ? (C3ExplosionMedium)(value.Data & 0xffu) : C3ExplosionMedium.Default
                });
            }
            return answer;
        }

        // The height a shot meets at a point as the client's replica lays
        // it: the water's surface over water, else the ground's.
        [C3ScriptFunction("terrain.surface")]
        private double Surface(float2 at)
        {
            EntityManager entities = Entities;
            using EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<C3CombatTerrain>());
            if (query.IsEmpty) throw new C3LuaException("client.terrain.surface: the match's terrain has not arrived.");
            return C3CombatMath.SurfaceHeight(ref query.GetSingleton<C3CombatTerrain>().Blob.Value, at);
        }
    }
}
