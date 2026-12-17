// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using C3Gameplay;
using C3MapGenerator;
using C3Navigation;
using C3Objects;
using C3Runtime;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace C3World
{
    // A side's starting set: what the match's Starting units rule gives it at
    // its start. Every way a match starts asks Adds.
    internal static class C3StartingSet
    {
        // Auto adds the set to a side the map gives nothing at match start.
        public static bool Adds(C3StartingSetMode mode, bool owned) => mode switch
        {
            C3StartingSetMode.Always => true,
            C3StartingSetMode.Never => false,
            _ => !owned
        };

        // A CreateUnit call draws a displacement and a direction; a building
        // snaps to the half cell. Returns its original X/Z.
        public static (float X, float Z) Place(GeneratorRandom random, C3NationUnit definition, C3StartingCell cell)
        {
            const float displacement = 10f * 0.01875f * 1.1f + 0.25f / 2f;
            float offset = (0.5f - random.Random()) * displacement;
            float angle = random.Random() * 360f * MathF.PI / 180f;
            return definition.Definition.Building
                ? (MathF.Floor(cell.X * 2f) / 2f + 0.25f, MathF.Floor(cell.Z * 2f) / 2f + 0.25f)
                : (cell.X + offset * MathF.Cos(angle), cell.Z - offset * MathF.Sin(angle));
        }

        // The peasants' places around a start point, as the base game's
        // generator stands its own (C3MatchPresets.StartPeasants).
        private static IEnumerable<(float X, float Z)> StartingPeasants(GeneratorRandom random, GeneratorVector2 spawn,
            C3StartPeasants layout)
        {
            int count = layout.Count;
            float spacing = layout.Spacing, jitter = layout.Jitter;
            for (int index = 0; index < count; index++)
                yield return (spawn.X + index / 3 * spacing + (0.5f - random.Random()) * jitter - count / 3 * spacing * 0.5f,
                    spawn.Z + index % 3 * spacing + (0.5f - random.Random()) * jitter - count % 3 * spacing * 0.5f);
        }

        // A member the original cannot resolve is none: no CreateUnit, no draws.
        public static C3NationUnit? Member(C3NationUnitCatalog catalog, C3NationRosterCatalog rosters, C3StartingCell cell)
        {
            C3NationUnitId id;
            if (cell.Role > 0)
            {
                if (!rosters.TryGetRole(cell.CountrySid, cell.Role, out id)) return null;
            }
            else id = new C3NationUnitId(cell.CountrySid, cell.BaseName);
            return catalog.TryGet(id, out C3NationUnit definition) ? definition : null;
        }

        // The research a side of this nation starts with, of the ids its
        // start option names, each with or without the nation's prefix as
        // every nation shares it (C3EconomyRules.ResearchSuffix): one the
        // nation lacks, or one the side cannot be given at the start
        // (C3EconomyRules.Grantable), warns and is skipped.
        public static IEnumerable<C3ResearchId> Research(C3ResearchCatalog catalog, string countrySid, IEnumerable<string> ids)
        {
            foreach (string id in ids)
            {
                C3Research? research = null;
                bool known = !string.IsNullOrWhiteSpace(id) && (catalog.TryGet(new C3ResearchId(countrySid, id), out research) ||
                    catalog.TryGet(new C3ResearchId(countrySid, countrySid + id), out research));
                if (known && C3EconomyRules.Grantable(research!)) yield return research!.Id;
                else UnityEngine.Debug.LogWarning(known
                    ? $"C3 start research '{id}' of nation '{countrySid}' cannot be given at the start; skipped."
                    : $"C3 start research '{id}' is unknown to nation '{countrySid}'; skipped.");
            }
        }

        // Gives each start's side its starting set where Adds says so, in a
        // world about to start from a map: the rules' start option at the
        // start, and its resources. A side owns what the world holds of it
        // alive. On the main thread, between ticks.
        public static void Add(EntityManager entities, WorldBootstrap bootstrap, C3MatchRules rules, string gameRoot,
            C3GameInstallation install, IEnumerable<C3TerritoryStart> starts)
        {
            entities.CompleteAllTrackedJobs();
            C3WorldCatalogs catalogs = bootstrap.Catalogs;
            var owned = new HashSet<PlayerSlotId>();
            using (EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadOnly<WorldEntityOwner>(),
                       ComponentType.ReadOnly<C3NationUnitIndex>()))
            using (NativeArray<Entity> all = query.ToEntityArray(Allocator.Temp))
            {
                foreach (Entity entity in all)
                    if (!entities.HasComponent<C3LifeState>(entity) || entities.GetComponentData<C3LifeState>(entity).IsAlive)
                        owned.Add(entities.GetComponentData<WorldEntityOwner>(entity).SlotId);
            }

            C3StartPreset option = catalogs.Presets.StartOptions[rules.StartingUnits];
            bool peasants = option.Peasants;
            C3StartingSettings? settings = null;
            var random = new GeneratorRandom();
            var objects = (C3ObjectCatalog)catalogs.Objects;
            // Plan and validate every side before mutating the world, so a
            // failure leaves no partial starting sets behind.
            var planned = new List<(PlayerSlotId Owner, IReadOnlyList<(C3ResourceKind Kind, int Amount)>? Resources,
                List<(C3NationUnit Definition, List<(float2, float)> Poses, WorldNavigationObstacle? Obstacle)> Members,
                C3ResearchId[] Research)>();
            foreach (C3TerritoryStart start in starts)
            {
                WorldParticipant? side = null;
                foreach (WorldParticipant participant in bootstrap.Blueprint.Participants)
                    if (participant.SlotId == start.Owner) side = participant;
                if (side == null || C3MercenaryPlayer.Is(side) || !Adds(start.StartingSet, owned.Contains(start.Owner)))
                    continue;
                var spawn = new GeneratorVector2(start.Position.x, -start.Position.y);
                var members = new Dictionary<C3NationUnitId, (C3NationUnit Definition, List<(float2, float)> Poses)>();
                void Put(C3NationUnit definition, float x, float z)
                {
                    if (!members.TryGetValue(definition.Id, out var alike))
                        members.Add(definition.Id, alike = (definition, new List<(float2, float)>()));
                    alike.Poses.Add((new float2(x, -z), C3ObjectPalette.DefaultYaw(catalogs, definition) ?? 0f));
                }

                settings ??= C3StartingSettings.Load(gameRoot, install, rules);
                IReadOnlyList<(C3ResourceKind Kind, int Amount)>? resources = null;
                if (peasants)
                {
                    if (!catalogs.NationRosters.TryGetPeasant(side.CountrySid, out C3NationUnitId peasantId) ||
                        !catalogs.NationUnits.TryGet(peasantId, out C3NationUnit peasant))
                        throw new InvalidDataException($"Nation '{side.CountrySid}' has no peasant.");
                    foreach ((float x, float z) in StartingPeasants(random, spawn, catalogs.Presets.StartPeasants))
                        Put(peasant, x, z);
                }
                else
                {
                    C3StartingPlan plan = settings.Plan(rules.StartingUnits, side.CountrySid, spawn.X, spawn.Z);
                    resources = plan.Resources;
                    foreach (C3StartingCell cell in plan.Cells)
                    {
                        if (Member(catalogs.NationUnits, catalogs.NationRosters, cell) is not { } definition) continue;
                        (float x, float z) = Place(random, definition, cell);
                        Put(definition, x, z);
                    }
                }

                var materialized = new List<(C3NationUnit, List<(float2, float)>, WorldNavigationObstacle?)>(members.Count);
                foreach ((C3NationUnit definition, List<(float2, float)> poses) in members.Values)
                {
                    WorldNavigationObstacle? obstacle = definition.Definition.Building
                        ? C3CanonicalWorldImport.ImportNavigationObstacle(
                            objects.ResolveBuildingNavigationMask(definition.Id.ObjectSid.ToString()))
                        : null;
                    materialized.Add((definition, poses, obstacle));
                }

                C3ResearchId[] granted = Research(catalogs.Research, side.CountrySid,
                    settings.Research(option.Id, side.CountrySid)).ToArray();
                planned.Add((start.Owner, resources, materialized, granted));
            }

            C3ResearchSystem researchSystem = entities.World.GetExistingSystemManaged<C3ResearchSystem>();
            foreach (var entry in planned)
            {
                if (entry.Resources != null) Credit(entities, entry.Owner, entry.Resources);
                foreach ((C3NationUnit definition, List<(float2, float)> poses, WorldNavigationObstacle? obstacle) in entry.Members)
                    C3ObjectPlacementAuthority.Materialize(entities, bootstrap, definition, entry.Owner, poses, obstacle);
                // After the set, so its units take what the research gives.
                researchSystem.Grant(entry.Owner.Value, entry.Research);
            }
        }

        private static void Credit(EntityManager entities, PlayerSlotId side,
            IReadOnlyList<(C3ResourceKind Kind, int Amount)> resources)
        {
            using EntityQuery query = entities.CreateEntityQuery(ComponentType.ReadWrite<C3PlayerResourceLedger>());
            using NativeArray<Entity> all = query.ToEntityArray(Allocator.Temp);
            foreach (Entity entity in all)
            {
                C3PlayerResourceLedger ledger = entities.GetComponentData<C3PlayerResourceLedger>(entity);
                if (ledger.PlayerSlot != side.Value) continue;
                foreach ((C3ResourceKind kind, int amount) in resources)
                    if (amount > 0) ledger.Credit(kind, amount);
                entities.SetComponentData(entity, ledger);
            }
        }
    }
}
