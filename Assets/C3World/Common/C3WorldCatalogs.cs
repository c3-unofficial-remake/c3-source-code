// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using C3Objects;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Unity.Entities;

namespace C3World
{
    /// <summary>
    /// Catalog instances owned by one world. Loading is performed by the world
    /// source; this type only carries the resulting immutable lookup data.
    /// </summary>
    public sealed class C3WorldCatalogs
    {
        // No catalogs, for tests decoding what names no definitions.
        internal C3WorldCatalogs()
        {
            Match = C3MatchCatalog.ForExport(null, null, NationSids);
        }

        // A file's numbering alone, for reading what it names without the
        // data (C3MatchCatalog.Names).
        internal C3WorldCatalogs(C3SidTable names)
        {
            Match = C3MatchCatalog.Names(names);
        }

        public C3WorldCatalogs(
            IC3ObjectCatalog objects,
            C3GameplayDefinitionCatalog definitions,
            C3WeaponCatalog weapons,
            C3NationCatalog nations,
            C3NationUnitCatalog gameplayDefinitions,
            C3ConstructionCatalog construction,
            C3ProductionCatalog production,
            C3ResearchCatalog research,
            C3EconomyCatalog economy,
            C3FormationCatalog formations,
            C3CollisionTags collisionTags,
            C3SoundLibrary sounds,
            C3MarketDefinition market,
            string[] nationSids,
            C3NationRosterCatalog countryRosters)
        {
            Objects = objects;
            GameplayDefinitions = definitions;
            Weapons = weapons;
            Nations = nations;
            NationUnits = gameplayDefinitions;
            Construction = construction;
            Production = production;
            Research = research;
            Economy = economy;
            Formations = formations;
            CollisionTags = collisionTags;
            Sounds = sounds;
            Market = market;
            NationRosters = countryRosters;
            NationSids = Array.AsReadOnly(
                (string[])nationSids.Clone());
            Match = C3MatchCatalog.ForExport(gameplayDefinitions, research, NationSids);
        }

        private C3WorldCatalogs(C3WorldCatalogs export, C3MatchCatalog match)
        {
            Objects = export.Objects;
            GameplayDefinitions = export.GameplayDefinitions;
            Weapons = export.Weapons;
            Nations = export.Nations;
            NationUnits = match.Definitions;
            Construction = export.Construction;
            Production = export.Production;
            Research = export.Research;
            Economy = export.Economy;
            Formations = export.Formations;
            CollisionTags = export.CollisionTags;
            Sounds = export.Sounds;
            Market = export.Market;
            NationRosters = export.NationRosters;
            NationSids = export.NationSids;
            Presets = export.Presets;
            Rules = export.Rules;
            Data = export.Data;
            Match = match;
        }

        // These catalogs in a stored numbering (C3MatchCatalog.For), or
        // themselves when it is already theirs.
        // The last such numbering is kept, so the worlds and presentation of
        // one match share its catalog and blob.
        internal C3WorldCatalogs Numbered(C3SidTable table)
        {
            C3MatchCatalog numbered = C3MatchCatalog.For(table, Match);
            if (ReferenceEquals(numbered, Match)) return this;
            lock (Match)
            {
                if (lastNumbered == null || !lastNumbered.Match.SameNumbering(numbered))
                    lastNumbered = new C3WorldCatalogs(this, numbered);
                return lastNumbered;
            }
        }

        private C3WorldCatalogs? lastNumbered;

        public IC3ObjectCatalog Objects { get; } = null!;
        public C3GameplayDefinitionCatalog GameplayDefinitions { get; } = null!;
        public C3WeaponCatalog Weapons { get; } = null!;
        public C3NationCatalog Nations { get; } = null!;
        public C3NationUnitCatalog NationUnits { get; } = null!;
        public C3ConstructionCatalog Construction { get; } = null!;
        public C3ProductionCatalog Production { get; } = null!;
        public C3ResearchCatalog Research { get; } = null!;
        public C3EconomyCatalog Economy { get; } = null!;
        public C3FormationCatalog Formations { get; } = null!;
        public C3CollisionTags CollisionTags { get; }
        public C3SoundLibrary Sounds { get; } = null!;
        public C3MarketDefinition Market { get; } = null!;
        public C3NationRosterCatalog NationRosters { get; } = C3NationRosterCatalog.Empty;
        public IReadOnlyList<string> NationSids { get; } =
            Array.Empty<string>();
        // The values the preset rules and generated map settings take; set by the builder.
        public C3MatchPresets Presets { get; internal set; } = C3MatchPresets.None;
        // The data's match-wide values; set by the builder.
        public C3RuleCatalog Rules { get; internal set; } = new();
        // The C3GameplayData these were built from, which bots read whole
        // (C3BotGameplayData); set by the builder. This assembly does not
        // reach the Lua records.
        internal object? Data { get; set; }
        // Source-format lookup data owned by the import adapter, never serialized.
        internal object? ImportMetadata { get; set; }
        // The match's numbering of definitions, research and countries; the
        // gameplay definitions above are laid out in it.
        public C3MatchCatalog Match { get; }
    }

    /// <summary>
    /// The single seam where externally loaded catalogs enter a world.
    /// The catalogs themselves remain immutable data and do not own a world.
    /// </summary>
    public static class C3WorldCatalogAccess
    {
        public static C3WorldCatalogs Get(EntityManager entityManager) =>
            TryGet(entityManager, out C3WorldCatalogs? catalogs)
                ? catalogs
                : throw new InvalidOperationException("The world has no catalogs.");

        public static bool TryGet(
            EntityManager entityManager,
            [NotNullWhen(true)] out C3WorldCatalogs? catalogs)
        {
            catalogs = entityManager.World.GetExistingSystemManaged<C3WorldCatalogSystem>()?.Catalogs;
            return catalogs != null;
        }

        // An entity's gameplay definition, by its C3NationUnitIndex.
        public static C3NationUnit CountryUnitOf(EntityManager entityManager, Entity entity) =>
            Get(entityManager).NationUnits.DefinitionAt(
                entityManager.GetComponentData<C3NationUnitIndex>(entity));

        public static C3NationUnitId IdOf(EntityManager entityManager, Entity entity) =>
            CountryUnitOf(entityManager, entity).Id;

        public static void Set(World world, C3WorldCatalogs catalogs) =>
            world.GetOrCreateSystemManaged<C3WorldCatalogSystem>().Catalogs =
                catalogs ?? throw new ArgumentNullException(nameof(catalogs));

        // Authority worlds only; a replica reads its catalog from its bootstrap.
        public static NamedIdCatalog NamedIds(EntityManager entityManager) =>
            entityManager.World.GetExistingSystemManaged<C3WorldCatalogSystem>()?.NamedIds ??
            throw new InvalidOperationException("The world has no named ID catalog.");

        public static void SetNamedIds(World world, NamedIdCatalog catalog) =>
            world.GetOrCreateSystemManaged<C3WorldCatalogSystem>().NamedIds =
                catalog ?? throw new ArgumentNullException(nameof(catalog));
    }

    // Holds what C3WorldCatalogAccess hands out for as long as the world
    // lives. It never updates.
    [DisableAutoCreation]
    public sealed partial class C3WorldCatalogSystem : SystemBase
    {
        internal C3WorldCatalogs? Catalogs { get; set; }
        internal NamedIdCatalog? NamedIds { get; set; }

        protected override void OnCreate() => Enabled = false;

        protected override void OnUpdate()
        {
        }
    }
}
