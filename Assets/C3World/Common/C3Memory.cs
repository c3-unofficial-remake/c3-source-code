// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Buffers;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace C3World
{
    // Unmanaged memory seen as Memory<T>: a capture's columns live here
    // until the recorder's worker has encoded them, so taking a snapshot
    // allocates nothing large on the managed heap and cannot set off a
    // collection mid-tick. Any thread may read and free it.
    public sealed unsafe class C3Memory<T> : MemoryManager<T> where T : unmanaged
    {
        private T* pointer;
        private int length;

        public C3Memory(int length)
        {
            if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
            this.length = length;
            pointer = length == 0
                ? null
                : (T*)UnsafeUtility.Malloc((long)length * sizeof(T), UnsafeUtility.AlignOf<T>(), Allocator.Persistent);
        }

        public T* Pointer => pointer;
        public int Length => length;

        public override Span<T> GetSpan() => new(pointer, length);

        public override MemoryHandle Pin(int elementIndex = 0) => new(pointer + elementIndex);

        public override void Unpin()
        {
        }

        public void Dispose() => ((IDisposable)this).Dispose();

        protected override void Dispose(bool disposing)
        {
            if (pointer != null) UnsafeUtility.Free(pointer, Allocator.Persistent);
            pointer = null;
            length = 0;
        }
    }

}
