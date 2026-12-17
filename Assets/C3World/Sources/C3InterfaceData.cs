// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using C3Lua;
using UnityEngine;

namespace C3World
{
    // The interface's view of a gameplay stage result. The participant
    // picker can read it before a match catalog exists (C3Process.Interface).
    internal sealed class C3InterfaceData
    {
        // Sixteen playable seats plus the mercenary slot.
        public const int MinimumPlayerColors = 17;

        [C3Runtime.C3ProcessShared("immutable interface data for each gameplay stage result")]
        private static readonly ConditionalWeakTable<Task<C3GameplayData>, Lazy<C3InterfaceData>> shared = new();

        public static C3InterfaceData For(string gameRoot, C3Runtime.C3AddonSet? addons = null) =>
            From(C3WorldCatalogLoader.LoadDataAsync(gameRoot, addons));

        internal static async Task<C3InterfaceData> ForAsync(string gameRoot, C3Runtime.C3AddonSet addons)
        {
            Task<C3GameplayData> loading = C3WorldCatalogLoader.LoadDataAsync(gameRoot, addons);
            await loading.ConfigureAwait(false);
            return From(loading);
        }

        private static C3InterfaceData From(Task<C3GameplayData> data) =>
            shared.GetValue(data, load => new Lazy<C3InterfaceData>(() =>
                new C3InterfaceData(load.GetAwaiter().GetResult()))).Value;

        internal static C3InterfaceData? Ready(string gameRoot, C3Runtime.C3AddonSet? addons = null)
        {
            var loading = C3WorldCatalogLoader.ObserveData(gameRoot, addons ?? C3Runtime.C3AddonSet.Empty);
            if (loading.IsFaulted) _ = loading.Exception;
            return loading.IsCompletedSuccessfully ? From(loading) : null;
        }

        [C3Runtime.C3ProcessShared("immutable interface data for each match's catalogs")]
        private static readonly ConditionalWeakTable<C3WorldCatalogs, C3InterfaceData> matches = new();

        // A match's own interface settings, from its catalogs' data; null
        // for catalogs built without it.
        internal static C3InterfaceData? Of(C3WorldCatalogs catalogs) =>
            catalogs.Data is C3GameplayData data ? matches.GetValue(catalogs, _ => new C3InterfaceData(data)) : null;

        // The interface settings of the match a client world plays: its own,
        // never the menu's, whose addons may differ; the process's only
        // before the match's catalogs arrive.
        internal static C3InterfaceData Of(C3Runtime.C3Process process, Unity.Entities.EntityManager client) =>
            C3WorldCatalogAccess.TryGet(client, out C3WorldCatalogs? catalogs) && Of(catalogs) is { } match
                ? match
                : process.Interface;

        [C3Runtime.C3ProcessShared("the interface placeholders before gameplay data is available")]
        internal static readonly C3InterfaceData Empty = new();

        public Color[] PlayerColors { get; } = new[] { Color.white };
        // The locale key naming each colour, empty where content names none.
        public string[] PlayerColorNames { get; } = Array.Empty<string>();
        public float AlarmIntervalSeconds { get; } = float.PositiveInfinity;
        // The text key naming a nation, by id, where the data gives one.
        public IReadOnlyDictionary<string, string> NationLabels { get; } = new Dictionary<string, string>();
        // How the panels show the data's kinds (C3RuleCatalog.Interface).
        public C3InterfaceLooks Looks { get; } = new();
        // The HUD material a research shows, by its id, and an object, by
        // its alias.
        public IReadOnlyDictionary<string, string> ResearchIcons { get; } = new Dictionary<string, string>();
        public IReadOnlyDictionary<string, string> ObjectIcons { get; } = new Dictionary<string, string>();

        private C3InterfaceData() { }

        private C3InterfaceData(C3GameplayData gameplay)
        {
            // Validated with the rest of the gameplay data.
            C3GameRules data = gameplay.Rules;
            PlayerColors = data.PlayerColors.Select(color => new Color(color.Red, color.Green, color.Blue)).ToArray();
            PlayerColorNames = data.PlayerColors.Select(color => color.Name ?? string.Empty).ToArray();
            AlarmIntervalSeconds = data.AlarmInterval;
            var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (C3NationDefinition nation in gameplay.Nations)
                if (!string.IsNullOrEmpty(nation.Label)) labels[nation.Id] = nation.Label!;
            NationLabels = labels;
            Looks = C3GameplayCatalogBuilder.Interface(gameplay.Interface);
            var research = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (C3NationDefinition nation in gameplay.Nations)
            foreach (C3ResearchDefinition row in nation.Research)
                if (!string.IsNullOrEmpty(row.Icon)) research.TryAdd(row.Id, row.Icon);
            ResearchIcons = research;
            var objects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (C3ObjectDefinition row in gameplay.Objects)
                if (!string.IsNullOrEmpty(row.Icon)) objects.TryAdd(row.Alias, row.Icon);
            ObjectIcons = objects;
        }

        internal static void Validate(C3GameRules data)
        {
            if (data.PlayerColors.Length < MinimumPlayerColors || data.PlayerColors.Any(color =>
                    !float.IsFinite(color.Red) || !float.IsFinite(color.Green) || !float.IsFinite(color.Blue) ||
                    color.Red < 0 || color.Green < 0 || color.Blue < 0) ||
                !float.IsFinite(data.AlarmInterval) || data.AlarmInterval <= 0)
                throw new InvalidDataException("Invalid exported interface settings.");
        }
    }
}
