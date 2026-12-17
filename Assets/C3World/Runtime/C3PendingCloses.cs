// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace C3World
{
    // Closes still finishing behind their owner, a match's or a server's
    // recording above all: the owner's own close waits for them, so a quit
    // never cuts a file. A close nobody awaits logs its failure as it
    // happens; an awaited one leaves it to its awaiter. Main thread only.
    internal sealed class C3PendingCloses
    {
        private readonly List<Task> pending = new();

        public Task Add(Task closing, bool awaited)
        {
            pending.RemoveAll(task => task.IsCompleted);
            pending.Add(closing);
            if (!awaited)
            {
                closing.ContinueWith(failed => Debug.LogException(failed.Exception!.GetBaseException()),
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            return closing;
        }

        // Completes once every close has, whatever it ended with: each
        // failure is its awaiter's or already logged. Needs no main thread.
        public Task All() => Task.WhenAll(pending.Select(task => task.ContinueWith(_ => { }, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default)));
    }
}
