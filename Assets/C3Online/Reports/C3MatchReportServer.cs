// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using C3Gameplay;
using C3Lobby;
using Unity.Collections;
using Unity.Entities;
using UnityEngine;

namespace C3World
{
    internal sealed class C3MatchReportServer : IC3ServerMatchReport
    {
        private readonly C3ServerSession session;
        private readonly Guid id;
        private readonly C3OnlineMatchReport report;
        private readonly C3MatchResultSystem results;
        private readonly ulong initialTick;
        private readonly ushort ticksPerSecond;
        private readonly C3LiveScoreDelay<C3MatchReportEvent> scores = new(C3LiveScoreDelay<C3MatchReportEvent>.Interval);
        private C3MatchReportDestination? destination;
        private string[] members = Array.Empty<string>();
        private Task? started;
        private Task? ended;
        private C3MatchReportEndReason? endReason;
        private ulong endTick;
        private C3MatchReportPlayer[]? endedPlayers;
        private int endedEnemyKills;
        private string? recordedHash;

        internal C3MatchReportServer(C3ServerSession session, Guid id, IWorldSource source)
        {
            this.session = session;
            this.id = id;
            WorldBootstrap world = session.Bootstrap;
            report = new C3OnlineMatchReport(source, world.Blueprint, world.StartRules, (source as C3MatchWorldSource)?.ReportMatchId);
            results = session.World.GetExistingSystemManaged<C3MatchResultSystem>();
            C3SimulationClock clock = Clock();
            ticksPerSecond = clock.TicksPerSecond;
            initialTick = clock.Tick;
            results.ResultsChanged += Decided;
        }

        public Task? Pending { get; private set; }

        public void Connect(IC3MatchReportTarget target, string[]? roomMembers = null)
        {
            C3MatchReportDestination connected = (C3MatchReportDestination)target;
            destination = connected;
            if (roomMembers != null) members = roomMembers;
            C3OnlineMatchReport.Try(() =>
            {
                started = Pending = connected.Send(id, report.Event(connected.Room, C3MatchReportKind.Started, null,
                    initialTick, ticksPerSecond, Players(false)), report.MapReady);
                if (endReason != null) SendEnd();
                else if (results.IsFinished) Finish(C3MatchReportEndReason.Decided);
                if (recordedHash != null) Pending = SendRecorded();
            });
        }

        public void Stopped() => Finish(C3MatchReportEndReason.Stopped);

        private void Finish(C3MatchReportEndReason reason)
        {
            if (endReason != null) return;
            C3OnlineMatchReport.Try(() =>
            {
                endReason = reason;
                endTick = Clock().Tick;
                endedPlayers = Standings(Players(true));
                endedEnemyKills = EnemyKills();
                if (destination != null) SendEnd();
            });
        }

        // Called every frame: samples the live score while external spectators
        // may watch and sends each sample once their delay has passed it, so
        // the coordinator never shows more than they see. Nothing goes once
        // the match ends: its end report carries the final standings.
        public void Update(double now)
        {
            if (endReason != null || destination == null) return;
            if (session.SpectatorStream?.Policy is not { } policy || !C3LiveScoreDelay<C3MatchReportEvent>.Publishes(policy))
            {
                scores.Clear();
                return;
            }

            C3OnlineMatchReport.Try(() =>
            {
                C3MatchReportDestination target = destination;
                if (scores.SampleDue(now))
                {
                    C3SimulationClock clock = Clock();
                    scores.Add(now, report.Event(target.Room, C3MatchReportKind.Score, null, clock.Tick, ticksPerSecond,
                        Standings(Players(false, countriesOnly: true))));
                }

                if (scores.TryTake(now, C3SpectatorDelays.Seconds(policy.Delay), out C3MatchReportEvent score))
                    Pending = target.Send(id, score, started);
            });
        }

        // The match file is closed: its hash goes after the end report.
        public void Recorded(string path)
        {
            Pending = Task.Run(async () =>
            {
                try
                {
                    using FileStream file = File.OpenRead(path);
                    using SHA256 sha = SHA256.Create();
                    recordedHash = BitConverter.ToString(sha.ComputeHash(file)).Replace("-", string.Empty).ToLowerInvariant();
                }
                catch (Exception exception)
                {
                    Debug.LogWarning($"C3 match {id:D}: the match file could not be hashed: {exception.Message}");
                    return;
                }

                if (destination != null) await SendRecorded().ConfigureAwait(false);
            });
        }

        private Task SendRecorded()
        {
            C3MatchReportDestination target = destination!;
            C3MatchReportEvent recorded = report.Event(target.Room, C3MatchReportKind.Recorded, null, endTick, ticksPerSecond,
                Array.Empty<C3MatchReportPlayer>());
            recorded.MatchFileSha256 = recordedHash;
            return target.Send(id, recorded, ended ?? started);
        }

        private void SendEnd()
        {
            C3MatchReportDestination target = destination!;
            C3MatchReportEvent end = report.Event(target.Room, C3MatchReportKind.Ended, null,
                endTick, ticksPerSecond, endedPlayers!, endReason);
            end.EnemyKills = endedEnemyKills;
            ended = Pending = target.Send(id, end, started);
        }

        private int EnemyKills()
        {
            int kills = 0;
            foreach (C3PlayerEconomyState economy in C3PlayerEconomies.Of(session.World.EntityManager).All)
                kills = checked(kills + economy.EnemyKills);
            return kills;
        }

        private void Decided()
        {
            if (results.IsFinished) Finish(C3MatchReportEndReason.Decided);
        }

        private C3SimulationClock Clock()
        {
            using EntityQuery query = session.World.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3SimulationClock>());
            return query.GetSingleton<C3SimulationClock>();
        }

        // Each country's score, population and army, as its statistics count them.
        private C3MatchReportPlayer[] Standings(C3MatchReportPlayer[] players)
        {
            EntityManager entities = session.World.EntityManager;
            C3PlayerEconomies economies = C3PlayerEconomies.Of(entities);
            C3NationUnitCatalog definitions = C3WorldCatalogAccess.Get(entities).NationUnits;
            foreach (C3MatchReportPlayer player in players)
            {
                if (player.Slot == 0 || !economies.TryGet(player.Slot, out C3PlayerEconomyState? economy)) continue;
                player.Score = economy.Score;
                player.Population = economy.Population;
                player.Army = C3PlayerStatistics.Army(economy, definitions);
            }

            return players;
        }

        // countriesOnly: one entry a country and no observers, as the live
        // score lists them; a defeated country has its result.
        private C3MatchReportPlayer[] Players(bool terminal, bool countriesOnly = false)
        {
            C3RosterView roster = session.Players.Roster;
            CanonicalWorldBlueprint blueprint = session.Bootstrap.Blueprint;
            List<C3MatchReportPlayer> values = new();
            foreach (C3RosterCountry country in roster.Countries)
            {
                WorldParticipant participant = blueprint.Participants.First(item => item.SlotId == country.Slot);
                C3PlayerResult result = C3PlayerResults.Of(results.Results, country.Slot);
                C3MatchReportOutcome? outcome = terminal ? C3OnlineMatchReport.Result(result) ?? C3MatchReportOutcome.Out
                    : countriesOnly ? C3OnlineMatchReport.Result(result) : null;
                double? minute = terminal ? OutMinute(country.Slot, result) : null;
                bool controlled = false;
                for (int index = 0; index < roster.Players.Count; index++)
                {
                    C3RosterPlayer player = roster.Players[index];
                    if (!player.Controls.Contains(country.Slot)) continue;
                    values.Add(C3OnlineMatchReport.Player(participant, player.Name, null, Member(index), outcome, minute));
                    controlled = true;
                    if (countriesOnly) break;
                }

                if (controlled) continue;
                string name = country.NameKey is { Length: > 0 } key
                    ? C3Bot.C3BotPlayerNames.English(key) : participant.DisplayName;
                values.Add(C3OnlineMatchReport.Player(participant, name, country.Bot, null, outcome, minute));
            }

            for (int index = 0; index < roster.Players.Count && !countriesOnly; index++)
            {
                C3RosterPlayer player = roster.Players[index];
                if (player.Controls.IsEmpty)
                    values.Add(C3OnlineMatchReport.Player(null, player.Name, null, Member(index), terminal ? C3MatchReportOutcome.Out : null, null));
            }

            return report.Labelled(values.ToArray(), session.Options.Install);
        }

        private string? Member(int index) => index < members.Length ? members[index] : null;

        private double? OutMinute(PlayerSlotId slot, C3PlayerResult result)
        {
            EntityManager entities = session.World.EntityManager;
            using EntityQuery query = entities.CreateEntityQuery(
                ComponentType.ReadOnly<C3PlayerResourceLedger>(), ComponentType.ReadOnly<C3PlayerMatchState>());
            using NativeArray<Entity> players = query.ToEntityArray(Allocator.Temp);
            foreach (Entity player in players)
            {
                if (entities.GetComponentData<C3PlayerResourceLedger>(player).PlayerSlot != slot.Value) continue;
                ulong outAt = entities.GetComponentData<C3PlayerMatchState>(player).OutTickPlusOne;
                if (outAt != 0) return (outAt - 1) / (60d * ticksPerSecond);
                break;
            }

            return result == C3PlayerResult.Playing ? endTick / (60d * ticksPerSecond) : null;
        }

        internal static string[] Members(C3LobbyStart start, C3LobbyHost lobby, C3CentralRoom room)
        {
            var roomMember = room.Members.Where(member => !member.server && !member.signallingOnly)
                .Select(member => (Player: member.member == room.You ? C3LobbyState.HostPlayer : lobby.PlayerOf(member.member),
                    Id: member.member))
                .Where(member => member.Player.HasValue && start.Credentials.ContainsKey(member.Player.Value))
                .ToDictionary(member => start.Credentials[member.Player!.Value], member => member.Id);
            return start.Roster.Players.Select(player =>
                roomMember.TryGetValue(player.Credential, out string id) ? id : string.Empty).ToArray();
        }

        public void Dispose() => results.ResultsChanged -= Decided;
    }

    // The live score's samples on the wall clock, held back by the external
    // spectators' delay.
    internal sealed class C3LiveScoreDelay<T>
    {
        // How often the live score is sampled.
        internal const double Interval = 10;

        private readonly double interval;
        private readonly Queue<(double At, T Sample)> samples = new();
        private double? lastSample;

        internal C3LiveScoreDelay(double interval) => this.interval = interval;

        // A match that started with external spectators off never streams to
        // them, and one switched to off lets no one new watch: either way the
        // live score stays home.
        internal static bool Publishes(C3SpectatorPolicy policy) =>
            policy.Available && policy.Mode != C3SpectatorsRule.Off;

        internal bool SampleDue(double now) => lastSample is not { } last || now - last >= interval;

        internal void Add(double now, T sample)
        {
            lastSample = now;
            samples.Enqueue((now, sample));
        }

        // The newest sample at least delaySeconds old, once; older ones go
        // with it.
        internal bool TryTake(double now, double delaySeconds, out T sample)
        {
            sample = default!;
            bool found = false;
            while (samples.Count > 0 && samples.Peek().At <= now - delaySeconds)
            {
                sample = samples.Dequeue().Sample;
                found = true;
            }

            return found;
        }

        internal void Clear()
        {
            samples.Clear();
            lastSample = null;
        }
    }
}
