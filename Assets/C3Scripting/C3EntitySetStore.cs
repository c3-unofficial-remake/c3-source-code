// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Lua;
using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;

namespace C3Scripting
{
    // How a set takes another's members.
    internal enum C3SetOperation : byte
    {
        Assign,
        Add,
        Remove,
        Intersect
    }

    // The entity sets one world's script host holds by handle: a script holds handles and never a member,
    // and every operation over the members runs in Burst. A host level
    // backs them with its own world and its own filters: the server's over
    // the authoritative world, a client's over its replica.
    internal sealed class C3EntitySetStore : System.IDisposable
    {
        private readonly List<NativeList<Entity>> sets = new() { default };
        private readonly List<bool> live = new() { false };
        private readonly Stack<int> unused = new();
        private bool disposed;

        public NativeList<Entity> this[int handle] => handle > 0 && handle < sets.Count && live[handle]
            ? sets[handle]
            : throw new C3LuaException($"No entity set has the handle {handle}.");

        public int Make()
        {
            if (unused.TryPop(out int handle))
            {
                live[handle] = true;
                sets[handle].Clear();
                return handle;
            }
            sets.Add(new NativeList<Entity>(Allocator.Persistent));
            live.Add(true);
            return sets.Count - 1;
        }

        public void Free(int handle)
        {
            if (handle <= 0 || handle >= sets.Count || !live[handle]) return;
            live[handle] = false;
            sets[handle].Clear();
            unused.Push(handle);
        }

        // into takes from's members by operation; a member is never twice in a set.
        public void Combine(int into, int from, C3SetOperation operation)
        {
            NativeList<Entity> target = this[into], source = this[from];
            // A set with itself: the job may not read and write one list.
            if (into == from)
            {
                if (operation == C3SetOperation.Remove) target.Clear();
                return;
            }
            using var scratch = new NativeParallelHashSet<Entity>(source.Length + target.Length + 1, Allocator.TempJob);
            new CombineJob { Into = target, From = source.AsArray(), Operation = operation, Scratch = scratch }.Run();
        }

        // Fills a set with entities, as a query found them.
        public void Assign(int handle, NativeArray<Entity> entities)
        {
            NativeList<Entity> set = this[handle];
            set.Clear();
            set.AddRange(entities);
        }

        [BurstCompile]
        private struct CombineJob : IJob
        {
            public NativeList<Entity> Into;
            [ReadOnly] public NativeArray<Entity> From;
            public C3SetOperation Operation;
            public NativeParallelHashSet<Entity> Scratch;

            public void Execute()
            {
                switch (Operation)
                {
                    case C3SetOperation.Assign:
                        Into.Clear();
                        foreach (Entity entity in From)
                            if (Scratch.Add(entity)) Into.Add(entity);
                        return;
                    case C3SetOperation.Add:
                        foreach (Entity entity in Into) Scratch.Add(entity);
                        foreach (Entity entity in From)
                            if (Scratch.Add(entity)) Into.Add(entity);
                        return;
                    case C3SetOperation.Remove:
                    case C3SetOperation.Intersect:
                    {
                        foreach (Entity entity in From) Scratch.Add(entity);
                        bool keep = Operation == C3SetOperation.Intersect;
                        int kept = 0;
                        for (int index = 0; index < Into.Length; index++)
                            if (Scratch.Contains(Into[index]) == keep) Into[kept++] = Into[index];
                        Into.ResizeUninitialized(kept);
                        return;
                    }
                }
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            foreach (NativeList<Entity> set in sets)
                if (set.IsCreated) set.Dispose();
        }
    }
}
