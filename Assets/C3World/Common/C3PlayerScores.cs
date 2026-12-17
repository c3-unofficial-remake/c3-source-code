// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using Unity.Entities;

namespace C3World
{
    // Public scores, independent of the private economy and presentation fog.
    public sealed class C3PlayerScores
    {
        private readonly Dictionary<uint, int> values = new();
        public ulong Tick { get; internal set; }
        public IReadOnlyDictionary<uint, int> Values => values;

        // A score per slot, at most one each.
        internal static C3PlayerScores Of(ulong tick, IEnumerable<(uint Slot, int Score)> scores)
        {
            var result = new C3PlayerScores { Tick = tick };
            foreach ((uint slot, int score) in scores)
            {
                if (slot == 0 || slot > C3ControlSet.MaximumSlot || score < 0 || !result.values.TryAdd(slot, score))
                    throw new C3WireFormatException("Invalid player score.");
            }

            return result;
        }
    }
}
