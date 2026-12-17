// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using UnityEngine;
using Unity.Profiling;

namespace C3Presentation
{
    internal enum C3TemplatePriority : byte
    {
        PlacementPreview,
        WaitingEntity,
        // The editor palette's pictures: after anything drawn in the world.
        Picture
    }

    internal sealed class C3DynamicTemplateQueue : IDisposable
    {
        internal const double FrameBudgetMilliseconds = 2d;
        private static readonly ProfilerMarker UpdateMarker = new("C3.Presentation.DynamicTemplates.Update");
        private readonly CancellationTokenSource lifetime = new();
        internal readonly Dictionary<C3ReplicaRenderCatalog.DynamicTemplateKey, Request> requests = new();
        private readonly List<Request> pending = new();
        private Task? active;

        public void Enqueue(
            C3ReplicaRenderCatalog.DynamicTemplateKey key,
            C3TemplatePriority priority,
            Func<C3FrameBudget, CancellationToken, ValueTask> prepare)
        {
            if (requests.TryGetValue(key, out Request existing))
            {
                if (priority < existing.Priority) existing.Priority = priority;
                return;
            }

            Request request = new(priority, prepare);
            requests.Add(key, request);
            pending.Add(request);
        }

        public bool IsIdle => pending.Count == 0 && active is null or { IsCompleted: true };

        // Called only by the replica presentation system. One preparation owns
        // the main-thread budget, including its continuations on later frames.
        public void Update(double budgetMilliseconds = FrameBudgetMilliseconds)
        {
            using var marker = UpdateMarker.Auto();
            if (lifetime.IsCancellationRequested || active is { IsCompleted: false } || pending.Count == 0)
                return;

            int next = 0;
            for (int index = 1; index < pending.Count; index++)
                if (pending[index].Priority < pending[next].Priority) next = index;

            Request request = pending[next];
            pending.RemoveAt(next);
            active = PrepareAsync(request, budgetMilliseconds);
        }

        private async Task PrepareAsync(Request request, double budgetMilliseconds)
        {
            try
            {
                await request.Prepare(new C3FrameBudget(budgetMilliseconds), lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                // Retain the failed request so polling cannot retry every frame.
                Debug.LogException(exception);
            }
        }

        public void Dispose()
        {
            if (lifetime.IsCancellationRequested) return;
            lifetime.Cancel();
            lifetime.Dispose();
            pending.Clear();
            requests.Clear();
        }

        internal sealed class Request
        {
            public Request(C3TemplatePriority priority, Func<C3FrameBudget, CancellationToken, ValueTask> prepare)
            {
                Priority = priority;
                Prepare = prepare;
            }

            public C3TemplatePriority Priority;
            public readonly Func<C3FrameBudget, CancellationToken, ValueTask> Prepare;
        }
    }
}
