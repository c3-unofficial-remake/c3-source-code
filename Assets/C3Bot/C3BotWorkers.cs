// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Concurrent;
using System.Threading;

namespace C3Bot
{
    // The think workers of one bot system: dedicated
    // threads below normal priority, not Unity jobs, since a think spans
    // ticks and would hold a job worker the simulation needs. A seat passes
    // whole between the main thread and one worker; nothing is shared.
    internal sealed class C3BotWorkers : IDisposable
    {
        private readonly BlockingCollection<C3LuaBot> queue;
        private readonly Thread[] threads;
        // Released once for every think a worker ran to its end.
        private readonly SemaphoreSlim settled;

        private C3BotWorkers(BlockingCollection<C3LuaBot> queue, Thread[] threads, SemaphoreSlim settled)
        {
            this.queue = queue;
            this.threads = threads;
            this.settled = settled;
        }

        public static C3BotWorkers Start(int count)
        {
            BlockingCollection<C3LuaBot> queue = new();
            SemaphoreSlim settled = new(0);
            Thread[] threads = new Thread[Math.Max(1, count)];
            for (int index = 0; index < threads.Length; index++)
                threads[index] = new Thread(() => Run(queue, settled))
                {
                    Name = $"C3 bot think {index + 1}",
                    IsBackground = true,
                    Priority = ThreadPriority.BelowNormal
                };
            C3BotWorkers workers = new(queue, threads, settled);
            foreach (Thread thread in threads) thread.Start();
            return workers;
        }

        // As many as the machine spares, up to one a seat of a 4-player game.
        public static int DefaultCount => Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

        private static void Run(BlockingCollection<C3LuaBot> queue, SemaphoreSlim settled)
        {
            foreach (C3LuaBot bot in queue.GetConsumingEnumerable())
            {
                if (!bot.TryTake()) continue;
                bot.Work();
                settled.Release();
            }
        }

        // The seat's queued think goes to the first free worker.
        public void Enqueue(C3LuaBot bot) => queue.Add(bot);

        // Waits until a worker has settled a think, or the time is up.
        public bool Wait(int milliseconds) => settled.Wait(milliseconds);

        // The seats' scripts are cancelled first, so this returns within
        // a call's limit.
        public void Dispose()
        {
            queue.CompleteAdding();
            foreach (Thread thread in threads) thread.Join();
            queue.Dispose();
            settled.Dispose();
        }
    }
}
