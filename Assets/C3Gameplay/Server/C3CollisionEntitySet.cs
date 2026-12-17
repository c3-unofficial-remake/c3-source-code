// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;

namespace C3Gameplay
{
    // Collision's four-pair rule makes traversal order observable. Retain the
    // slot order and LIFO hole reuse of the previous HashSet, including its
    // reset when the last member is removed. A multihash iterator cannot do this.
    internal struct C3CollisionEntitySet : IDisposable
    {
        private UnsafeList<Entity> slots;
        private UnsafeList<int> holes;
        private UnsafeHashMap<Entity, int> indices;

        public C3CollisionEntitySet(int capacity)
        {
            slots = new UnsafeList<Entity>(capacity, Allocator.Persistent);
            holes = new UnsafeList<int>(capacity, Allocator.Persistent);
            indices = new UnsafeHashMap<Entity, int>(capacity, Allocator.Persistent);
        }
        public int Count => slots.Length - holes.Length;

        public bool Add(Entity entity)
        {
            if (indices.ContainsKey(entity)) return false;
            if (Count == indices.Capacity) indices.Capacity = Math.Max(4, indices.Capacity * 2);
            int index;
            if (holes.Length > 0)
            {
                index = holes[holes.Length - 1];
                holes.Length--;
                slots[index] = entity;
            }
            else
            {
                index = slots.Length;
                slots.Add(entity);
            }
            indices.Add(entity, index);
            return true;
        }

        public bool Remove(Entity entity)
        {
            if (!indices.TryGetValue(entity, out int index)) return false;
            indices.Remove(entity);
            slots[index] = Entity.Null;
            holes.Add(index);
            if (Count == 0) Clear();
            return true;
        }

        public void Clear()
        {
            slots.Clear();
            holes.Clear();
            indices.Clear();
        }

        public void Dispose()
        {
            slots.Dispose();
            holes.Dispose();
            indices.Dispose();
        }

        public Enumerator GetEnumerator() => new(slots);

        public struct Enumerator
        {
            private UnsafeList<Entity> slots;
            private int index;
            internal Enumerator(UnsafeList<Entity> values) { slots = values; index = -1; }
            public Entity Current => slots[index];
            public bool MoveNext()
            {
                while (++index < slots.Length)
                    if (slots[index] != Entity.Null) return true;
                return false;
            }
        }
    }
}

