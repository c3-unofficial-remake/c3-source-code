// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using System.Linq;
using C3World;
using Unity.Entities;
using UnityEngine;

namespace C3Runtime
{
    internal static class C3MatchPerformance
    {
        internal static IWorldSource? Source(C3MatchLaunch launch) => launch switch
        {
            OfflineMatchLaunch offline => offline.Source,
            DedicatedServerLaunch server => server.Source,
            RemoteClientLaunch remote => remote.Source,
            ReplayLaunch replay => replay.Source,
            SpectatorStreamLaunch spectator => spectator.Source,
            _ => null
        };

        // A generated match's setup: the one its map was generated from, or
        // the setup list its world file keeps, as a joiner's world from its
        // server or a continued match's. Null for a map's world.
        internal static C3MatchSetup? GeneratedSetup(IWorldSource? source) => source switch
        {
            C3GeneratedWorldSource generated => generated.Setup,
            C3MatchWorldSource { Setup: { Length: > 0 } setup } => C3MatchSetup.FromArguments(setup),
            _ => null
        };

        internal static string MapName(C3MatchLaunch launch)
        {
            return Source(launch) switch
            {
                C3GeneratedWorldSource generated => Path.GetFileNameWithoutExtension(generated.Generated.MaskName),
                C3MatchWorldSource saved => saved.Name,
                _ => "unknown"
            };
        }

        internal static void Start(C3Match match, C3WorldSession session, string map)
        {
            string kind = session.IsEditorMode ? "editor" : match switch
            {
                OfflineMatch => "offline",
                ServerProcessMatch => "child-server",
                RemoteClientMatch => "remote",
                ReplayMatch => "replay",
                _ => "server"
            };
            C3RosterView roster = session is C3ServerSession server ? server.Players.Roster : ((C3ClientSession)session).Roster;
            using var timeQuery = session.World.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3MatchTime>());
            C3MatchTime time = timeQuery.GetSingleton<C3MatchTime>();
            ushort rate;
            if (session is C3ServerSession)
            {
                using var clock = session.World.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3SimulationClock>());
                rate = clock.GetSingleton<C3SimulationClock>().TicksPerSecond;
            }
            else
            {
                using var clock = session.World.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3ReplicaClock>());
                rate = clock.GetSingleton<C3ReplicaClock>().TicksPerSecond;
            }
            Debug.Log(Header(session.Role.ToString().ToLowerInvariant(), kind, map, roster, time.Speed, rate));
            if (session is C3ServerSession authority) authority.StartPerformance();
            else
            {
                var client = (C3ClientSession)session;
                var collector = client.World.GetOrCreateSystemManaged<C3ClientPerformanceSystem>();
                client.World.GetExistingSystemManaged<InitializationSystemGroup>().AddSystemToUpdateList(collector);
                client.World.GetExistingSystemManaged<InitializationSystemGroup>().SortSystems();
                collector.Start(match);
                client.Performance = collector;
            }
        }

        internal static string Header(string role, string kind, string map, C3RosterView roster, float speed, ushort rate)
        {
            C3RosterCountry[] bots = roster.Countries.Where(country => country.Bot != null).ToArray();
            string types = string.Join(",", bots.Select(country => country.Bot!.Id).Distinct().OrderBy(id => id, StringComparer.Ordinal));
            return FormattableString.Invariant(
                $"C3 perf match_start: role={role} kind={kind} map={C3PerformanceEnvironment.Field(map)} players={roster.Players.Count} bots={bots.Length} bot_types={C3PerformanceEnvironment.Field(types)} speed={speed:F2} tick_rate={rate}");
        }
    }
}
