// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using C3Lobby;
using C3Runtime;
using C3MapGenerator;
using UnityEngine;

namespace C3World
{
    internal sealed class C3OnlineMatchReport
    {
        private readonly C3MatchReportMap map;
        private readonly C3MatchReportSettings settings;
        private readonly C3MatchRules rules;
        private readonly Guid? previous;
        // The slots whose nation the lobby drew; a map's own nations are picked.
        private readonly HashSet<uint> drawn;

        internal C3OnlineMatchReport(IWorldSource source, CanonicalWorldBlueprint blueprint, C3MatchRules rules, Guid? previous = null)
        {
            MapParameters? parameters = source switch
            {
                C3GeneratedWorldSource { Setup: { } setup } => setup.Map,
                C3MatchWorldSource saved when Array.IndexOf(saved.Setup, "-c3-map") is int index &&
                    index >= 0 && index + 1 < saved.Setup.Length => SavedMap(saved.Setup[index + 1]),
                _ => null
            };
            settings = new C3MatchReportSettings(parameters);
            map = new C3MatchReportMap { Width = blueprint.Terrain.Width, Height = blueprint.Terrain.Height };
            MapReady = NameMapAsync(source, parameters, rules);
            drawn = source switch
            {
                C3GeneratedWorldSource { Setup: { } setup } => setup.RandomNationSlots(),
                C3MatchWorldSource saved when saved.Setup.Length != 0 => DrawnIn(saved.Setup),
                _ => new HashSet<uint>()
            };
            this.rules = rules;
            this.previous = previous;
        }

        // The start waits for the label off the simulation path. Later
        // reports already wait for the start and share the same map.
        internal Task MapReady { get; }

        private async Task NameMapAsync(IWorldSource source, MapParameters? parameters, C3MatchRules rules)
        {
            string? title = null;
            try
            {
                title = source switch
                {
                    C3GeneratedWorldSource generated => await C3MapLabels.EnglishAsync(generated.Install, rules,
                        parameters ?? generated.Generated.Parameters).ConfigureAwait(false),
                    C3MatchWorldSource { SaveTitle: { } saved } => saved,
                    C3MatchWorldSource world when parameters != null =>
                        await C3MapLabels.EnglishAsync(world.Install, rules, parameters).ConfigureAwait(false),
                    C3MatchWorldSource world => world.Name,
                    _ => null
                };
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"C3 match report: the map's labels are unavailable: {exception.Message}");
            }

            map.Label = title;
            map.Name = title ?? "Generated map";
        }

        internal C3MatchReportEvent Event(string room, C3MatchReportKind kind, uint? slot,
            ulong tick, ushort ticksPerSecond, C3MatchReportPlayer[] players, C3MatchReportEndReason? reason = null) =>
            new()
            {
                RoomId = room,
                Kind = kind,
                Reporter = new C3MatchReportReporter
                {
                    Type = slot.HasValue ? C3MatchReportReporterType.Client : C3MatchReportReporterType.Server,
                    Slot = slot
                },
                PreviousMatchId = previous,
                Map = map,
                Settings = settings,
                Rules = rules,
                Tick = tick,
                DurationSeconds = (double)tick / Math.Max(1, (int)ticksPerSecond),
                Players = players,
                EndReason = reason
            };

        internal static C3MatchReportPlayer Player(WorldParticipant? country, string nickname, C3BotType? bot,
            string? member, C3MatchReportOutcome? result, double? outMinute)
        {
            int slash = bot?.Id.IndexOf('/') ?? -1;
            return new C3MatchReportPlayer
            {
                Slot = country?.SlotId.Value ?? 0,
                Spectator = country == null,
                Nickname = nickname,
                Team = country?.Team ?? 0,
                Color = country?.Color,
                Bot = bot != null,
                BotType = slash > 0 ? bot!.Id[..slash] : bot?.Id,
                Difficulty = slash > 0 ? bot!.Id[(slash + 1)..] : null,
                Nation = country?.CountrySid,
                RoomMemberId = string.IsNullOrEmpty(member) ? null : member,
                Result = result,
                OutMinute = outMinute
            };
        }

        // A saved setup's map table also holds the room's preview, which is
        // no map setting.
        private static MapParameters SavedMap(string text)
        {
            Dictionary<string, string> values = C3MatchArgument.Read(text);
            values.Remove(C3MatchSetup.PreviewKey);
            return C3MapSettings.FromMap(values);
        }

        // A saved match's setup this build cannot read draws nothing it knows of.
        private static HashSet<uint> DrawnIn(string[] setup)
        {
            try { return C3MatchSetup.FromArguments(setup).RandomNationSlots(); }
            catch (FormatException exception)
            {
                Debug.LogWarning($"C3 match report: the saved setup's drawn nations are unknown: {exception.Message}");
                return new HashSet<uint>();
            }
        }

        // What the coordinator names the countries by: each nation's English
        // name, whether the lobby picked it, and each player colour's RGB.
        internal C3MatchReportPlayer[] Labelled(C3MatchReportPlayer[] players, C3GameInstallation? install)
        {
            foreach (C3MatchReportPlayer player in players)
            {
                if (player.Nation == null) continue;
                player.NationName = C3SeatLabels.NationName(install, player.Nation);
                player.NationChosen = !drawn.Contains(player.Slot);
                if (player.Color is { } color) player.ColorRgb = C3SeatLabels.ColorRgb(install, color);
            }

            return players;
        }

        internal static C3MatchReportOutcome? Result(C3PlayerResult result) => result switch
        {
            C3PlayerResult.Victorious => C3MatchReportOutcome.Won,
            C3PlayerResult.Defeated => C3MatchReportOutcome.Lost,
            C3PlayerResult.Surrendered => C3MatchReportOutcome.Out,
            _ => null
        };

        internal static void Try(Action report)
        {
            try { report(); }
            catch (Exception exception)
            {
                Debug.LogWarning($"C3 could not prepare a match report: {C3CoordinatorApi.SafeFailureMessage(exception)}");
            }
        }
    }
}
