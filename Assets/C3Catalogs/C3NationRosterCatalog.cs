// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;

namespace C3Gameplay
{
    // Resolved country choices, independent of definition numbering and the
    // original's member-array slots.
    public sealed class C3NationRosterCatalog
    {
        private readonly Dictionary<string, C3NationUnitId> peasants = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(string Country, int Role), C3NationUnitId> roles = new();

        [C3ProcessShared("the empty roster, never changed")]
        public static C3NationRosterCatalog Empty { get; } = new(
            Array.Empty<(C3NationUnitId Id, int Priority, C3ObjectUsage Usage, int Role)>());

        internal C3NationRosterCatalog(IReadOnlyList<(C3NationUnitId Id, int Priority, C3ObjectUsage Usage, int Role)> members)
        {
            foreach (var member in members.OrderBy(member => member.Priority).ThenBy(member => member.Id.ObjectSid.ToString(), StringComparer.Ordinal))
            {
                string country = member.Id.NationSid.ToString();
                if (member.Usage == C3ObjectUsage.Peasant) peasants.TryAdd(country, member.Id);
                if (member.Role > 0) roles.TryAdd((country, member.Role), member.Id);
            }
        }

        public bool TryGetPeasant(string country, out C3NationUnitId id) => peasants.TryGetValue(country, out id);
        public bool TryGetRole(string country, int role, out C3NationUnitId id) =>
            roles.TryGetValue((country.ToLowerInvariant(), role), out id);
        // C3Runtime.C3ProcessSharedAttribute, which this assembly cannot see;
        // C3StaticStateTests matches it by name.
        [System.AttributeUsage(System.AttributeTargets.Field | System.AttributeTargets.Property)]
        private sealed class C3ProcessSharedAttribute : System.Attribute
        {
            public C3ProcessSharedAttribute(string reason) => Reason = reason;

            public string Reason { get; }
        }
    }
}
