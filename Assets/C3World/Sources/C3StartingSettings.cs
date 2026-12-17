// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Lua;
using C3Runtime;

namespace C3World
{
    // What a non-default start option gives, read the way the original
    // reads its starting settings.
    internal sealed class C3StartingSettings
    {
        // Four times the original's default object radius, in tiles.
        public const float CellSize = 10f * 0.01875f * 4f;

        private readonly C3StartDefinition[] starts;
        private readonly C3NationDefinition[] nations;

        private C3StartingSettings(C3GameplayData data)
        {
            starts = data.Starts;
            nations = data.Nations;
        }

        public static C3StartingSettings Load(string gameRoot, C3GameInstallation install, C3MatchRules rules) =>
            new(C3WorldCatalogLoader.LoadDataAsync(gameRoot, C3MatchAddons.Set(install, rules)).GetAwaiter().GetResult());

        // The original adds the option's resources once per player and again
        // for every matching country group: the group lookup re-reads the option's
        // addresources, so country-level addresources are never applied.
        public C3StartingPlan Plan(string option, string countrySid, float startX, float startZ)
        {
            var resources = new List<(C3ResourceKind, int)>();
            var cells = new List<C3StartingCell>();
            foreach (C3StartDefinition start in starts)
            {
                if (start.Option != option) continue;
                AddResources(resources, start.Grants);
                foreach (C3StartLayout layout in start.Layouts)
                {
                    if (!Array.Exists(layout.Nations, nation =>
                            nations[nation.Index].Id.Equals(countrySid, StringComparison.OrdinalIgnoreCase))) continue;
                    AddResources(resources, start.Grants);
                    AddCells(cells, layout, countrySid, startX, startZ);
                }
            }

            return new C3StartingPlan(resources, cells);
        }

        // The research a player of this nation starts with under the option:
        // the option's own for every player, then each layout's that names
        // the nation, each once, in that order. Ids are within the nation.
        public IReadOnlyList<string> Research(string option, string countrySid)
        {
            var research = new List<string>();
            void Add(string[] ids)
            {
                foreach (string id in ids)
                    if (!research.Contains(id)) research.Add(id);
            }
            foreach (C3StartDefinition start in starts)
            {
                if (start.Option != option) continue;
                Add(start.Research);
                foreach (C3StartLayout layout in start.Layouts)
                    if (Array.Exists(layout.Nations, nation =>
                            nations[nation.Index].Id.Equals(countrySid, StringComparison.OrdinalIgnoreCase)))
                        Add(layout.Research);
            }

            return research;
        }

        private static void AddResources(List<(C3ResourceKind, int)> target, C3ResourceAmount[] source)
        {
            foreach (C3ResourceAmount amount in source) target.Add((amount.Resource, amount.Value));
        }

        private void AddCells(List<C3StartingCell> target, C3StartLayout layout,
            string countrySid, float startX, float startZ)
        {
            string[] rows = layout.Mask;
            int width = 0;
            foreach (string row in rows) width = Math.Max(width, row.Length);
            float left = startX - width * CellSize / 2f;
            float top = startZ - rows.Length * CellSize / 2f;
            for (int rowIndex = 0; rowIndex < rows.Length; rowIndex++)
            {
                string row = rows[rowIndex];
                for (int column = 0; column < row.Length; column++)
                {
                    char key = row[column];
                    if (key is '.' or ' ') continue;
                    foreach (C3StartLegend legend in layout.Legend)
                    {
                        if (legend.Key.Length != 1 || legend.Key[0] != key) continue;
                        string name = legend.Object ?? string.Empty;
                        // The original leaves the unit id at zero and creates nothing without a role or base name.
                        if (legend.AiRole <= 0 && string.IsNullOrWhiteSpace(name)) break;
                        // Mask columns are one-based in the original's loop.
                        target.Add(new C3StartingCell(
                            legend.Nation.HasValue ? nations[legend.Nation.Index].Id : countrySid,
                            legend.AiRole, name.Trim(),
                            left + (column + 1) * CellSize, top + rowIndex * CellSize));
                        break;
                    }
                }
            }
        }
    }

    internal sealed class C3StartingPlan
    {
        public C3StartingPlan(IReadOnlyList<(C3ResourceKind Kind, int Amount)> resources,
            IReadOnlyList<C3StartingCell> cells)
        {
            Resources = resources;
            Cells = cells;
        }

        public IReadOnlyList<(C3ResourceKind Kind, int Amount)> Resources { get; }
        public IReadOnlyList<C3StartingCell> Cells { get; }
    }

    // One CreateUnit call of the original: a role or base name in a country at an original X/Z.
    internal readonly struct C3StartingCell
    {
        public C3StartingCell(string countrySid, int role, string baseName, float x, float z)
        {
            CountrySid = countrySid;
            Role = role;
            BaseName = baseName;
            X = x;
            Z = z;
        }

        public string CountrySid { get; }
        public int Role { get; }
        public string BaseName { get; }
        public float X { get; }
        public float Z { get; }
    }
}
