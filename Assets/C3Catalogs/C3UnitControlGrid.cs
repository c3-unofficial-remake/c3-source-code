// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3World;

namespace C3Gameplay
{
    // A building's unit-control panel as the original lays it out: three
    // rows, eight columns or more for research authored further right,
    // production at its slot of eight a row, research at its row and column.
    // The HUD and the editor's research window share it.
    public static class C3UnitControlGrid
    {
        public const int Rows = 3;
        public const int MinimumColumns = 8;

        public static int Columns(C3ResearchCatalog catalog, C3NationUnitId host, int minimum = MinimumColumns)
        {
            int columns = minimum;
            foreach (C3ResearchId id in catalog.Menu(host))
                if (catalog.TryGet(id, out C3Research? research))
                    columns = System.Math.Max(columns, research.Column + 1);
            return columns;
        }

        public static int ProductionCell(int hudSlot, int columns) =>
            hudSlot / MinimumColumns * columns + hudSlot % MinimumColumns;

        // Where a command authored for a taken cell goes: the first free cell
        // from its row's start on, round the panel; -1 when it is full.
        public static int FreeCell(int preferred, int columns, int length, System.Func<int, bool> taken)
        {
            if (!taken(preferred)) return preferred;
            int row = preferred / columns * columns;
            for (int offset = 0; offset < length; offset++)
                if (!taken((row + offset) % length)) return (row + offset) % length;
            return -1;
        }

        // A port's fleet repair keeps the third row's first cell; what was
        // there moves on (FreeCell).
        public static bool KeepsCell(C3Research research, bool port) =>
            port && research.Effect is C3ResearchEffect.Healing { TargetDefinitions: { Count: > 1 } };

        // A research's authored cell; a port's fleet repair the third row's first.
        public static int ResearchCell(C3Research research, int columns, bool port) =>
            KeepsCell(research, port)
                ? 2 * columns
                : research.Row * columns + research.Column;
    }
}
