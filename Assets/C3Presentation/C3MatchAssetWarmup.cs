// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Gameplay;
using C3Objects;
using C3Runtime;
using C3World;
using UnityEngine;

namespace C3Presentation
{
    // While a setup screen shows, prepares what a match of its chosen
    // countries draws into the shared object set, so Start Game finds it
    // made. A match started meanwhile prepares into the same set and takes
    // whatever is done or in flight.
    internal static class C3MatchAssetWarmup
    {
        // The menu keeps its frame; the parsing runs on workers.
        private const double MenuMilliseconds = 2d;

        // progress: background work's view of the session's load
        // (C3LoadProgress.Quiet); a launch overlapping it reports its own phases.
        public static async Task WarmAsync(C3Process process, string gameRoot, IReadOnlyList<C3MatchCountry> countries,
            int season, bool cheats, C3LoadProgress? progress, CancellationToken cancellationToken)
        {
            if (countries.Count == 0) return;
            using var timing = C3LoadProfiler.Measure(progress, "warm-up/match objects");
            var budget = new C3FrameBudget(MenuMilliseconds, progress);
            C3WorldCatalogs catalogs = await C3WorldCatalogLoader.LoadAsync(gameRoot, cancellationToken, progress);
            var objects = (C3ObjectCatalog)catalogs.Objects;
            var resolver = new C3ObjectVisualResolver(objects);
            // As the generated world declares them (C3GeneratedWorldSource).
            IReadOnlyList<WorldParticipant> participants = C3MercenaryPlayer.With(catalogs.Rules, countries.Select((country, index) =>
                new WorldParticipant(new PlayerSlotId(checked((uint)index + 1)), $"player{index}",
                    country.CountrySid, checked((byte)country.Team), checked((byte)country.Color))).ToArray());
            C3MatchVisualPlan plan = await Task.Run(() =>
                C3MatchVisualPlan.Build(catalogs, ContentIds(catalogs), participants, resolver, cheats), cancellationToken);
            var colors = participants.ToDictionary(participant => participant.DisplayName,
                participant => (int)participant.Color, StringComparer.OrdinalIgnoreCase);
            C3ObjectSeason objectSeason = C3ObjectSeasons.OfMap(season);
            // The match of this choice prepares under the same set.
            string set = C3SharedObjectResources.SetKey(participants.Select(participant => participant.CountrySid),
                objectSeason);
            C3ObjectRenderResources shared = await process.ObjectResources.AcquireAsync(
                process, gameRoot, set, budget, cancellationToken);
            try
            {
                await C3MapObjectBuilder.PrepareAsync(process, Matrix4x4.identity, gameRoot, "warm-up", plan.Records,
                    C3MapObjectBuilder.ResolveShader(null), objects, resolver, objectSeason, colors, budget,
                    cancellationToken, sharedResources: shared, sharedSet: set);
            }
            finally
            {
                C3SharedObjectResources.Return(shared);
            }
        }

        // The content a match's world names, for a plan made before there is
        // one: its records are the same, its ids are thrown away.
        private static NamedIdCatalog ContentIds(C3WorldCatalogs catalogs)
        {
            var content = new HashSet<ContentKey> { new(catalogs.Rules.Balloon.Content) };
            for (int index = 0; index < catalogs.NationUnits.Count; index++)
            {
                C3NationUnitId id = catalogs.NationUnits.DefinitionAt(index).Id;
                content.Add(new ContentKey($"c3.object:{id.NationSid}/{id.ObjectSid}"));
            }

            foreach (C3ConstructionDefinition definition in catalogs.Construction.Definitions)
                if (definition.Wall != null)
                    foreach (C3WallPieceDefinition piece in definition.Wall.Pieces)
                        content.Add(piece.ContentKey);
            return new NamedIdCatalog(Array.Empty<DefinitionKey>(), content.ToArray());
        }
    }
}
