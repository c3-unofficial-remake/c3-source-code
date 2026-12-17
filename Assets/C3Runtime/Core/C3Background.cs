// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace C3Runtime
{
    // The one way to start work nobody awaits: a
    // fault is logged with the work's name instead of being lost, as an
    // async void method's would be. quietOn: the cancellation that is no
    // fault, its owner's ending; a cancellation by any other is logged.
    public static class C3Background
    {
        public static void Run(string name, Func<Task> work, CancellationToken quietOn)
        {
            CancellationToken cancellationToken = quietOn;
            Task task;
            try
            {
                task = work();
            }
            catch (Exception exception)
            {
                Fault(name, exception, cancellationToken);
                return;
            }

            task.ContinueWith(ended => Fault(name, Failure(ended), cancellationToken), CancellationToken.None,
                TaskContinuationOptions.NotOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        // A cancelled task carries no exception: awaiting it throws one.
        private static Exception Failure(Task ended)
        {
            try
            {
                ended.GetAwaiter().GetResult();
                return new InvalidOperationException("The work ended without a failure.");
            }
            catch (Exception exception)
            {
                return exception;
            }
        }

        private static void Fault(string name, Exception exception, CancellationToken cancellationToken)
        {
            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested) return;
            Debug.LogException(exception);
            Debug.LogError($"C3 {name} failed: {exception.Message}");
        }
    }
}
