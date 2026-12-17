// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using C3Gameplay;
using C3Objects;
using C3World;
using C3UI.Controls;
using C3UI.Localization;
using UnityEngine;

namespace C3UI.Screens.UnitControl
{
    /// <summary>
    /// The original's unit-control hint as tooltip content.
    /// </summary>
    public static class UnitControlTooltips
    {
        // A stat's hint is the text key it carries (C3InterfaceLooks).
        internal static C3TooltipContent? Stat(C3UiText text, UnitControlStatState stat)
        {
            string key = stat.Hint;
            if (key.Length == 0) return null;
            string title = text.Key(key, key);
            return new C3TooltipContent(new C3TooltipName(title + ": " + (stat.Zero ? "0" : stat.Value)),
                description: text.Key("ui." + key + ".description", string.Empty));
        }

        /// <summary>
        /// "Wood: 1350   Stone: 1350   Time: 114": each amount orange, red when
        /// the player has less; the time only follows a price, as in the original.
        /// A command that charges each of <paramref name="count"/> selected objects
        /// shows the price for one and the count, "Food: 3750×10", red when the
        /// player has less than the whole sum.
        /// </summary>
        public static C3TooltipContent Production(
            C3UiText text,
            C3TooltipName title,
            IReadOnlyList<C3ResourceCost> costs,
            C3PlayerResourceLedger? resources,
            string time = "",
            string description = "",
            IReadOnlyList<C3TooltipRequirement>? requirements = null,
            string? error = null,
            string hotkey = "",
            int count = 1)
        {
            var pairs = new List<C3TooltipCost>(costs.Count + 1);
            string times = count > 1 ? "×" + count.ToString(CultureInfo.InvariantCulture) : string.Empty;
            foreach (C3ResourceCost cost in costs)
                pairs.Add(new C3TooltipCost(ResourceLabel(text, cost.Kind), cost.Amount.ToString(CultureInfo.InvariantCulture) + times,
                    shortfall: resources is { } ledger && ledger.Available(cost.Kind) < (long)cost.Amount * count));
            if (pairs.Count > 0 && time.Length > 0)
                pairs.Add(new C3TooltipCost(text.Key("unitpanel.hint.time", "Time"), time));
            return new C3TooltipContent(title, hotkey, pairs, description, requirements, error ?? string.Empty);
        }

        // What the player has not built or researched yet; without an
        // economy, every requirement.
        internal static IReadOnlyList<C3TooltipRequirement> Requirements(C3UiText text,
            IReadOnlyList<C3Prerequisite> prerequisites, C3PlayerEconomyState? economy, C3ResearchCatalog research,
            C3UnitControlLocalization? localization, IReadOnlyList<C3Research>? unlockers = null)
        {
            List<C3TooltipName> buildings = new();
            List<C3TooltipName> upgrades = new();
            foreach (C3Prerequisite requirement in prerequisites)
            {
                switch (requirement)
                {
                    case C3Prerequisite.CompletedObject building when economy == null || economy.Count(building.Definition).Completed == 0:
                        buildings.Add(new C3TooltipName(localization?.UnitName(building.Definition.ObjectSid.ToString()) ?? building.Definition.ObjectSid.ToString()));
                        break;
                    case C3Prerequisite.CompletedResearch completed:
                        if (research.TryGet(completed.Research, out var definition) &&
                            (economy == null || economy.Research(definition).Availability != C3ResearchAvailability.Completed))
                            upgrades.Add(localization?.ResearchTitle(definition) ??
                                new C3TooltipName(completed.Research.ToString()));
                        break;
                }
            }
            if (unlockers != null)
                foreach (C3Research unlocker in unlockers)
                    if (!prerequisites.Any(requirement =>
                            requirement is C3Prerequisite.CompletedResearch completed && completed.Research.Equals(unlocker.Id)))
                        upgrades.Add(localization?.ResearchTitle(unlocker) ?? new C3TooltipName(unlocker.Id.ToString()));
            List<C3TooltipRequirement> result = new();
            if (buildings.Count > 0) result.Add(new C3TooltipRequirement(
                text.Key("unitpanel.hint.prerequisitbuildings", "Requires buildings"), buildings));
            if (upgrades.Count > 0) result.Add(new C3TooltipRequirement(
                text.Key("unitpanel.hint.prerequisitupgrades", "Requires upgrades"), upgrades));
            return result;
        }

        public static string ResourceLabel(C3UiText text, C3ResourceKind kind) => text.ResourceLabel(kind);

        /// <summary>
        /// The original's building time, whole seconds: 1.06 × its build progress per hit ×
        /// buildtime / the build time a hit adds before its frame difference.
        /// </summary>
        public static string BuildingTime(float buildTime, C3RuleCatalog rules) =>
            Mathf.Floor(1.06f * rules.ProgressPerConstructHit / rules.ConstructHitBuildTime * buildTime + 0.5f)
                .ToString("0", CultureInfo.InvariantCulture);

        /// <summary>The original's unit time: the build time cut to two decimals, a trailing zero dropped.</summary>
        public static string UnitTime(float buildTime) =>
            (Mathf.Floor(buildTime * 100) / 100).ToString("0.##", CultureInfo.InvariantCulture);
    }
}
