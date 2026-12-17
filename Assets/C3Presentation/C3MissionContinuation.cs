// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Linq;
using System.Threading.Tasks;
using C3Runtime;
using C3World;
using UnityEngine;

namespace C3Presentation
{
    internal sealed class C3MissionContinuation : IDisposable
    {
        private readonly C3Session session;
        private C3ClientSession? client;
        internal Func<C3MatchStart, Task>? Launcher { get; set; }
        internal Task? Loading { get; private set; }

        private C3MissionContinuation(C3Session session) => this.session = session;

        // Watches every match session's holder makes current.
        internal static C3MissionContinuation Start(C3Session session)
        {
            var continuation = new C3MissionContinuation(session);
            session.Match.Changed += continuation.Changed;
            return continuation;
        }

        private void Changed(C3Match? match)
        {
            if (client != null) client.Mission.CheckpointLoadRequested -= Requested;
            client = match is ReplayMatch ? null : match?.Sessions.OfType<C3ClientSession>().FirstOrDefault();
            if (client != null) client.Mission.CheckpointLoadRequested += Requested;
        }

        private void Requested(ulong tick)
        {
            if (session.Flow.Transitioning || Loading is { IsCompleted: false } || client == null || client.Players.IsSpectator) return;
            Loading = ContinueAsync(tick);
        }

        private async Task ContinueAsync(ulong tick)
        {
            C3Match? previous = session.Match.Current;
            try
            {
                // A network callback runs inside the world's update; leave it before replacing that world.
                await Task.Yield();
                if (previous == null || session.Match.Current != previous || session.Flow.Transitioning) return;
                string path = previous.ReplayPath ?? throw new InvalidOperationException("The mission recording is not local to this session.");
                C3MatchStart start = session.Flow.Continue(path, tick, false, null, null, unloadFirst: true);
                if (Launcher is { } launch) await launch(start);
                else
                {
                    using C3MatchFlow.Transition? transition = session.Flow.TryBeginTransition();
                    if (transition == null) return;
                    IWorldSource? source = await start.OpenWorld(session.Lifetime);
                    C3Match resumed = await start.Launch(source, session.Lifetime);
                    await session.Flow.WaitForStartAsync(resumed, session.Lifetime);
                }
            }
            catch (OperationCanceledException) when (session.Lifetime.IsCancellationRequested) { }
            catch (Exception exception) { Debug.LogException(exception); }
        }

        public void Dispose()
        {
            session.Match.Changed -= Changed;
            Changed(null);
            Launcher = null;
        }
    }
}
