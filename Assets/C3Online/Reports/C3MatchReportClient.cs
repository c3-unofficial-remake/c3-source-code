// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using C3Lobby;
using C3Replication;
using Unity.Entities;
using UnityEngine;

namespace C3World
{
    internal sealed class C3MatchReportClient : IC3ClientMatchReport
    {
        private readonly C3ClientSession session;
        private readonly IWorldSource source;
        private readonly WorldBootstrap world;
        private readonly C3MatchReportDestination destination;
        private C3OnlineMatchReport? report;
        private Guid matchId;
        private WorldParticipant? country;
        private string nickname = string.Empty;
        private ushort ticksPerSecond;
        private Task? started;
        private bool finished;
        private bool disposed;
        private double? outMinute;

        internal C3MatchReportClient(C3ClientSession session, IWorldSource source, WorldBootstrap world,
            C3MatchReportDestination destination)
        {
            this.session = session;
            this.source = source;
            this.world = world;
            this.destination = destination;
            session.Players.ResultsChanged += ResultChanged;
        }

        public void Loaded() =>
            C3Runtime.C3Background.Run("match report load", () => LoadedAsync(), CancellationToken.None);

        private async Task LoadedAsync()
        {
            while (!disposed && !session.Players.IsJoined)
                await Awaitable.NextFrameAsync();
            if (disposed || session.Control.Hello is not { } hello || hello.MatchId == Guid.Empty) return;
            C3OnlineMatchReport.Try(() =>
            {
                int self = session.Players.Player!.Value;
                matchId = hello.MatchId;
                ticksPerSecond = hello.TicksPerSecond;
                nickname = session.Roster.Players[self].Name;
                PlayerSlotId slot = session.Roster.Players[self].Controls.Primary;
                country = world.Blueprint.Participants.FirstOrDefault(item => item.SlotId == slot);
                report = new C3OnlineMatchReport(source, world.Blueprint, world.StartRules);
                ulong tick = Tick();
                started = destination.Send(matchId, report.Event(destination.Room, C3MatchReportKind.Started,
                    country?.SlotId.Value ?? 0, tick, ticksPerSecond,
                    new[] { C3OnlineMatchReport.Player(country, nickname, null, null, null, null) }), report.MapReady);
                ResultChanged();
            });
        }

        private void ResultChanged()
        {
            if (started == null || finished) return;
            C3OnlineMatchReport.Try(() =>
            {
                C3PlayerResult result = Result();
                if (result is C3PlayerResult.Defeated or C3PlayerResult.Surrendered)
                    outMinute ??= Tick() / (60d * ticksPerSecond);
                if (!session.Players.MatchDecided) return;
                C3MatchReportEndReason reason = result == C3PlayerResult.Victorious ? C3MatchReportEndReason.Won :
                    country == null ? C3MatchReportEndReason.Decided : C3MatchReportEndReason.Lost;
                Finish(C3MatchReportKind.Ended, reason);
            });
        }

        public void Left(C3MatchLeft how) => Finish(C3MatchReportKind.Left, how switch
        {
            C3MatchLeft.HostGone => C3MatchReportEndReason.HostGone,
            C3MatchLeft.LostConnection => C3MatchReportEndReason.LostConnection,
            _ => C3MatchReportEndReason.Left
        });

        private void Finish(C3MatchReportKind kind, C3MatchReportEndReason reason)
        {
            if (started == null || finished) return;
            finished = true;
            C3OnlineMatchReport.Try(() =>
            {
                ulong tick = Tick();
                C3MatchReportOutcome outcome = C3OnlineMatchReport.Result(Result()) ?? C3MatchReportOutcome.Out;
                double? minute = outMinute;
                if (minute == null && country != null && outcome != C3MatchReportOutcome.Won) minute = tick / (60d * ticksPerSecond);
                _ = destination.Send(matchId, report!.Event(destination.Room, kind, country?.SlotId.Value ?? 0,
                    tick, ticksPerSecond, new[] { C3OnlineMatchReport.Player(country, nickname, null, null, outcome, minute) },
                    reason), started);
            });
        }

        private C3PlayerResult Result() => country == null ? C3PlayerResult.Playing :
            C3PlayerResults.Of(session.Players.Results, country.SlotId);

        private ulong Tick()
        {
            using EntityQuery query = session.World.EntityManager.CreateEntityQuery(ComponentType.ReadOnly<C3ReplicaClock>());
            return query.TryGetSingleton(out C3ReplicaClock clock) ? clock.LatestServerTick : 0;
        }

        public void Dispose()
        {
            disposed = true;
            session.Players.ResultsChanged -= ResultChanged;
        }
    }
}
