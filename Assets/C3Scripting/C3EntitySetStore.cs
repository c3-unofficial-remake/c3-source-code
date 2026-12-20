// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3Lua;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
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
    // the authoritative world, a client's over its replica. A handle is a
    // slot and its generation: a slot is reused, and a handle of a freed
    // set never reaches the set that took its slot.
    internal sealed class C3EntitySetStore : System.IDisposable
    {
        // A handle's low bits are its slot, the rest its generation: a
        // generation that wraps would let a stale handle through.
        private const int SlotBits = 24;
        private const long SlotMask = (1L << SlotBits) - 1;

        private readonly List<NativeList<Entity>> sets = new() { default };
        private readonly List<long> generations = new() { 0 };
        private readonly Stack<int> unused = new();
        private bool disposed;

        // How many sets are live.
        public int Count { get; private set; }

        public NativeList<Entity> this[long handle] => Slot(handle) is var slot and > 0
            ? sets[slot]
            : throw new C3LuaException("The entity set was freed.");

        // The bytes a set's members take, its spare capacity too.
        public long Bytes(long handle) => (long)this[handle].Capacity * UnsafeUtility.SizeOf<Entity>();

        // The bytes every live set takes.
        public long AllBytes()
        {
            long bytes = 0;
            foreach (NativeList<Entity> set in sets)
                if (set.IsCreated) bytes += (long)set.Capacity * UnsafeUtility.SizeOf<Entity>();
            return bytes;
        }

        // The handle's slot while its set is live, else 0.
        private int Slot(long handle)
        {
            long slot = handle & SlotMask;
            return !disposed && slot > 0 && slot < sets.Count && sets[(int)slot].IsCreated && generations[(int)slot] == handle >> SlotBits
                ? (int)slot
                : 0;
        }

        public long Make()
        {
            if (!unused.TryPop(out int slot))
            {
                if (sets.Count > SlotMask) throw new C3LuaException("Too many entity sets are live.");
                sets.Add(default);
                generations.Add(0);
                slot = sets.Count - 1;
            }
            sets[slot] = new NativeList<Entity>(Allocator.Persistent);
            Count++;
            return generations[slot] << SlotBits | (long)slot;
        }

        // Frees a live set and its memory; a handle already freed does nothing.
        public void Free(long handle)
        {
            int slot = Slot(handle);
            if (slot == 0) return;
            sets[slot].Dispose();
            sets[slot] = default;
            generations[slot]++;
            unused.Push(slot);
            Count--;
        }

        // Gives back the spare capacity of a set far larger than its members.
        public void Trim(long handle)
        {
            NativeList<Entity> set = this[handle];
            if (set.Capacity > 2 * set.Length + 64) set.SetCapacity(set.Length);
        }

        // into takes from's members by operation; a member is never twice in a set.
        public void Combine(long into, long from, C3SetOperation operation)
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
        public void Assign(long handle, NativeArray<Entity> entities)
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
