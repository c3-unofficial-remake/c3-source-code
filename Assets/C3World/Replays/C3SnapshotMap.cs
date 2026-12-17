// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using System.Linq;
using Unity.Mathematics;

namespace C3World
{
    // What a pinned snapshot holds beside the world snapshot: the terrain as the editor left it, kept as the
    // world's is (C3TerrainChunks), and each side's start and Starting set
    // as packed row tables; the rules are the snapshot row's.
    internal sealed class C3SnapshotMap
    {
        internal C3SnapshotMap(WorldTerrainBlueprint terrain, IReadOnlyDictionary<PlayerSlotId, float2> starts,
            IReadOnlyDictionary<PlayerSlotId, C3StartingSetMode> startingSets)
        {
            Terrain = terrain;
            Starts = starts;
            StartingSets = startingSets;
        }

        internal WorldTerrainBlueprint Terrain { get; }
        internal IReadOnlyDictionary<PlayerSlotId, float2> Starts { get; }
        internal IReadOnlyDictionary<PlayerSlotId, C3StartingSetMode> StartingSets { get; }

        // The starts and Starting sets. Any thread.
        internal byte[] EncodeStarts()
        {
            var tables = new List<C3SnapshotTable>();
            var writer = new C3SnapshotWriter("", default, new C3SnapshotStrings(), tables);
            writer.Rows("starts", Starts.Select(pair => new StartRow { Slot = pair.Key.Value, Position = pair.Value }).ToArray());
            writer.Rows("sets", StartingSets.Select(pair => new SetRow { Slot = pair.Key.Value, Mode = (byte)pair.Value }).ToArray());
            return C3RowTables.Pack(tables);
        }

        // Any thread; the file is another machine's, so every count is checked.
        internal static C3SnapshotMap Decode(WorldTerrainBlueprint terrain, byte[] starts)
        {
            C3SnapshotReader tables = C3RowTables.Unpack(starts, _ => C3ControlSet.MaximumSlot);
            var points = new Dictionary<PlayerSlotId, float2>();
            foreach (StartRow row in tables.Rows<StartRow>("starts")) points[new PlayerSlotId(row.Slot)] = row.Position;
            var sets = new Dictionary<PlayerSlotId, C3StartingSetMode>();
            foreach (SetRow row in tables.Rows<SetRow>("sets")) sets[new PlayerSlotId(row.Slot)] = (C3StartingSetMode)row.Mode;
            return new C3SnapshotMap(terrain, points, sets);
        }

        [C3SnapshotRow("snapshot-start")]
        private struct StartRow
        {
            public uint Slot;
            public float2 Position;
        }

        [C3SnapshotRow("snapshot-starting-set")]
        private struct SetRow
        {
            public uint Slot;
            public byte Mode;
        }
    }
}
