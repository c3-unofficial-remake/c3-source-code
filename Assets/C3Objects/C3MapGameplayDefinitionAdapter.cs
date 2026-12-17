// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using C3Gameplay;

namespace C3Objects
{
    internal static class C3MapGameplayDefinitionAdapter
    {
        public static Dictionary<string, string> InferPlayerCountries(
            IReadOnlyList<C3MapObjectRecord> records,
            C3NationUnitCatalog catalog)
        {
            Dictionary<string, HashSet<string>> objectSidsByPlayer =
                new(StringComparer.OrdinalIgnoreCase);
            foreach (C3MapObjectRecord record in records)
            {
                if (!record.TryGetKind(out C3MapObjectKind kind) ||
                    (kind != C3MapObjectKind.Unit &&
                     kind != C3MapObjectKind.Building) ||
                    string.IsNullOrWhiteSpace(record.PlayerName) ||
                    string.IsNullOrWhiteSpace(record.BaseName))
                {
                    continue;
                }

                if (!objectSidsByPlayer.TryGetValue(
                        record.PlayerName,
                        out HashSet<string> objectSids))
                {
                    objectSids = new HashSet<string>(
                        StringComparer.OrdinalIgnoreCase);
                    objectSidsByPlayer.Add(record.PlayerName, objectSids);
                }

                objectSids.Add(record.BaseName);
            }

            Dictionary<string, string> countries =
                new(StringComparer.OrdinalIgnoreCase);
            foreach ((string playerName, HashSet<string> objectSids) in
                     objectSidsByPlayer)
            {
                Dictionary<string, int> votes =
                    new(StringComparer.Ordinal);
                foreach (string objectSid in objectSids)
                {
                    if (!TryResolveObjectSid(
                            catalog,
                            objectSid,
                            out _,
                            out IReadOnlyList<string> candidates) ||
                        candidates.Count != 1)
                    {
                        continue;
                    }

                    string country = candidates[0];
                    votes.TryGetValue(country, out int current);
                    votes[country] = current + 1;
                }

                if (TryFindUniqueWinner(votes, out string? countrySid))
                {
                    countries.Add(playerName, countrySid);
                }
            }

            return countries;
        }

        private static bool TryDefinitionId(
            C3MapObjectKind kind,
            string baseName,
            string? playerCountry,
            C3NationUnitCatalog catalog,
            out C3NationUnitId definitionId)
        {
            if ((kind != C3MapObjectKind.Unit &&
                 kind != C3MapObjectKind.Building) ||
                string.IsNullOrWhiteSpace(baseName))
            {
                definitionId = default;
                return false;
            }

            if (!TryResolveObjectSid(
                    catalog,
                    baseName,
                    out string objectSid,
                    out IReadOnlyList<string> candidates))
            {
                definitionId = default;
                return false;
            }

            if (candidates.Count == 1)
            {
                definitionId = new C3NationUnitId(
                    candidates[0],
                    objectSid);
                return true;
            }

            if (!string.IsNullOrWhiteSpace(playerCountry) &&
                Contains(candidates, playerCountry))
            {
                definitionId = new C3NationUnitId(
                    playerCountry,
                    objectSid);
                return true;
            }

            for (int index = 0; index < candidates.Count; index++)
            {
                string candidate = candidates[index];
                if (!objectSid.StartsWith(
                        candidate,
                        StringComparison.Ordinal) &&
                    !objectSid.EndsWith(
                        candidate,
                        StringComparison.Ordinal))
                {
                    continue;
                }

                definitionId = new C3NationUnitId(
                    candidate,
                    objectSid);
                return true;
            }

            definitionId = default;
            return false;
        }

        public static bool TryRuntimeDefinition(
            C3MapObjectKind kind,
            string baseName,
            string? playerCountry,
            C3NationUnitCatalog catalog,
            out C3NationUnitId sourceId,
            out C3NationUnitIndex definitionIndex,
            [NotNullWhen(true)] out C3NationUnit? definition)
        {
            if (TryDefinitionId(
                    kind,
                    baseName,
                    playerCountry,
                    catalog,
                    out sourceId))
            {
                return catalog.TryResolve(
                    sourceId,
                    out definitionIndex,
                    out definition);
            }

            sourceId = default;
            definitionIndex = default;
            definition = null;
            if ((kind != C3MapObjectKind.Unit &&
                 kind != C3MapObjectKind.Building) ||
                string.IsNullOrWhiteSpace(baseName) ||
                !TryResolveObjectSid(
                    catalog,
                    baseName,
                    out string objectSid,
                    out _))
            {
                return false;
            }

            return catalog.TryResolveEquivalentObject(
                objectSid,
                out definitionIndex,
                out definition);
        }

        private static bool TryResolveObjectSid(
            C3NationUnitCatalog catalog,
            string baseName,
            out string objectSid,
            out IReadOnlyList<string> candidates)
        {
            objectSid = baseName.Trim().ToLowerInvariant();
            candidates = catalog.CountryCandidates(objectSid);
            if (candidates.Count > 0)
            {
                return true;
            }

            int separator = objectSid.LastIndexOf('_');
            if (separator <= 0 || separator == objectSid.Length - 1)
            {
                return false;
            }

            for (int index = separator + 1; index < objectSid.Length; index++)
            {
                char value = objectSid[index];
                if (value < '0' || value > '9')
                {
                    return false;
                }
            }

            string withoutVariant = objectSid[..separator];
            IReadOnlyList<string> baseCandidates =
                catalog.CountryCandidates(withoutVariant);
            if (baseCandidates.Count == 0)
            {
                return false;
            }

            objectSid = withoutVariant;
            candidates = baseCandidates;
            return true;
        }

        private static bool TryFindUniqueWinner(
            IReadOnlyDictionary<string, int> votes,
            [NotNullWhen(true)] out string? winner)
        {
            winner = null;
            int highest = 0;
            bool tied = false;
            foreach ((string country, int count) in votes)
            {
                if (count > highest)
                {
                    winner = country;
                    highest = count;
                    tied = false;
                }
                else if (count == highest)
                {
                    tied = true;
                }
            }

            return winner != null && !tied;
        }

        private static bool Contains(
            IReadOnlyList<string> candidates,
            string countrySid)
        {
            for (int index = 0; index < candidates.Count; index++)
            {
                if (string.Equals(
                        candidates[index],
                        countrySid,
                        StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
