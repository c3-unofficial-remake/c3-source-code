// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Gameplay;
using System;
using C3Bot;
using C3World;
using Unity.Collections;

namespace C3Perception
{
    // A team's last sight of an entity it does not see now.
    internal struct C3Sighting
    {
        public ulong Id;
        public ulong Tick;
        public float X;
        public float Z;
        public int Definition;
        public int Cell;
        public byte Owner;
        public C3PerceivedFlags Flags;
        // A wall piece's sprite, or a building's quarter turns.
        public byte Shape;
    }

    // What a team saw of one resource kind in one cell.
    internal struct C3CellResource
    {
        public double Amount;
        // Of the positions, so a patch's centre is what is left.
        public float SumX;
        public float SumZ;
        public int Count;
    }

    internal struct C3SeenDeposit
    {
        public ulong Id;
        public ulong Tick;
        public float X;
        public float Z;
        public int Cell;
        public C3ResourceKind Kind;
        public bool Free;
    }

    // An army as a save keeps it: what a continue matches the first
    // build's armies to, so a bot that followed one keeps following it.
    internal struct C3SavedArmy
    {
        public int Id;
        public float X;
        public float Z;
        public byte Owner;
        public C3ObjectMedium Medium;
    }

    // What memory saw happen since the last build.
    internal struct C3MemoryEvent
    {
        public ulong Tick;
        public ulong Id;
        public float X;
        public float Z;
        public int Definition;
        public C3BotEventKind Kind;
        public byte Slot;
        public byte Reason;
    }

    // What one team saw and no longer sees: sightings, the
    // explored cells, each cell's resources and the deposits as last seen,
    // the deaths it saw and the slots it met. Simulation state: changed only
    // by these rules, from the fog's updates, and saved with the world. The
    // rules hold no world: a feed hands them what the team's sight did, so
    // either world can keep a team's memory. One owner thread at a time.
    internal struct C3TeamMemory : IDisposable
    {
        public int Team;
        public NativeHashMap<ulong, C3Sighting> Sightings;
        public NativeParallelMultiHashMap<int, ulong> SightingsByCell;
        public NativeArray<byte> Explored;
        // Cell * ResourceKinds + kind.
        public NativeArray<C3CellResource> Resources;
        // The tick each cell's resources were last seen; 0 for never.
        public NativeArray<ulong> ResourceTicks;
        public NativeHashMap<ulong, C3SeenDeposit> Deposits;
        // By cell: the edges the buildings and walls it last saw close, bit d
        // towards C3PerceptionRoutes.Neighbour(d).
        public NativeArray<byte> Closed;
        // Deaths the team saw, by Loss(slot, definition).
        public NativeHashMap<long, int> Losses;
        public NativeList<C3SavedArmy> Armies;
        public NativeList<C3MemoryEvent> Events;
        // Every other slot's object the team ever saw: what makes a sight
        // its first.
        public NativeHashSet<ulong> Seen;
        // The slots the team has met, a bit a slot, then the next army id:
        // in a container, so a job's copy of this struct writes them too.
        public NativeArray<ulong> State;

        public ulong Met
        {
            readonly get => State[0];
            set => State[0] = value;
        }

        public int NextArmy
        {
            readonly get => (int)State[1];
            set => State[1] = (ulong)value;
        }

        public static C3TeamMemory Create(int team, int cellCount, Allocator allocator)
        {
            C3TeamMemory memory = new()
            {
                Team = team,
                State = new NativeArray<ulong>(2, allocator),
                Sightings = new NativeHashMap<ulong, C3Sighting>(256, allocator),
                SightingsByCell = new NativeParallelMultiHashMap<int, ulong>(256, allocator),
                Explored = new NativeArray<byte>(cellCount, allocator),
                Resources = new NativeArray<C3CellResource>(cellCount * C3PerceptionRules.ResourceKinds, allocator),
                ResourceTicks = new NativeArray<ulong>(cellCount, allocator),
                Closed = new NativeArray<byte>(cellCount, allocator),
                Deposits = new NativeHashMap<ulong, C3SeenDeposit>(32, allocator),
                Losses = new NativeHashMap<long, int>(32, allocator),
                Armies = new NativeList<C3SavedArmy>(allocator),
                Events = new NativeList<C3MemoryEvent>(allocator),
                Seen = new NativeHashSet<ulong>(256, allocator)
            };
            memory.NextArmy = 1;
            return memory;
        }

        public readonly bool IsCreated => Sightings.IsCreated;

        public static long Loss(int slot, int definition) => (long)slot << 32 | (uint)definition;

        // The team sees another slot's object: the first time, an event.
        public void Sight(ulong id, byte owner, int definition, float x, float z, ulong tick)
        {
            if (!Seen.Add(id)) return;
            Events.Add(new C3MemoryEvent
            {
                Kind = C3BotEventKind.FirstSeen, Tick = tick, Id = id, Slot = owner, Definition = definition, X = x, Z = z
            });
        }

        // The entity left the team's sight where it stands now.
        public void Lose(in C3Sighting sighting)
        {
            Forget(sighting.Id);
            Sightings.Add(sighting.Id, sighting);
            SightingsByCell.Add(sighting.Cell, sighting.Id);
        }

        // The team sees the entity again, or saw it die.
        public void Forget(ulong id)
        {
            if (!Sightings.TryGetValue(id, out C3Sighting old)) return;
            Sightings.Remove(id);
            if (!SightingsByCell.TryGetFirstValue(old.Cell, out ulong member, out NativeParallelMultiHashMapIterator<int> iterator))
                return;
            do
            {
                if (member != id) continue;
                SightingsByCell.Remove(iterator);
                return;
            } while (SightingsByCell.TryGetNextValue(out member, ref iterator));
        }

        // The cell is in sight: it is explored, and what memory placed there
        // and the team does not see there now is gone. The feed calls this
        // after it has told memory of every entity the team now sees.
        public void See(int cell)
        {
            Explored[cell] = 1;
            if (!SightingsByCell.TryGetFirstValue(cell, out ulong id, out NativeParallelMultiHashMapIterator<int> iterator))
                return;
            do Sightings.Remove(id);
            while (SightingsByCell.TryGetNextValue(out id, ref iterator));
            SightingsByCell.Remove(cell);
        }

        // A visible cell's resources as they are now.
        public void SeeResources(int cell, NativeSlice<C3CellResource> now, ulong tick)
        {
            ResourceTicks[cell] = tick;
            int first = cell * C3PerceptionRules.ResourceKinds;
            for (int kind = 0; kind < C3PerceptionRules.ResourceKinds; kind++) Resources[first + kind] = now[kind];
        }

        public void SeeDeposit(in C3SeenDeposit deposit) => Deposits[deposit.Id] = deposit;

        // A cell in sight with a remembered deposit not there now.
        public void ForgetDeposit(ulong id) => Deposits.Remove(id);

        // Another slot's object died in the team's sight.
        public void SeeDeath(in C3MemoryEvent death)
        {
            Forget(death.Id);
            long key = Loss(death.Slot, death.Definition);
            Losses[key] = (Losses.TryGetValue(key, out int count) ? count : 0) + 1;
            Events.Add(death);
        }

        // The team sees an object of a slot: the first one is a meeting.
        public void Meet(byte slot, ulong tick)
        {
            if (slot is 0 or > 64 || (Met & 1UL << (slot - 1)) != 0) return;
            Met |= 1UL << (slot - 1);
            Events.Add(new C3MemoryEvent { Kind = C3BotEventKind.SlotMet, Slot = slot, Tick = tick });
        }

        // Everything is in sight (a reveal): every cell explored, no sighting
        // stands where the team sees.
        public void Reveal()
        {
            for (int cell = 0; cell < Explored.Length; cell++) Explored[cell] = 1;
            Sightings.Clear();
            SightingsByCell.Clear();
        }

        // Makes this a copy of another team's memory: what a build reads
        // while the simulation changes the original.
        public void CopyFrom(in C3TeamMemory source)
        {
            Team = source.Team;
            Sightings.Clear();
            foreach (KVPair<ulong, C3Sighting> pair in source.Sightings) Sightings.Add(pair.Key, pair.Value);
            SightingsByCell.Clear();
            Explored.CopyFrom(source.Explored);
            Resources.CopyFrom(source.Resources);
            ResourceTicks.CopyFrom(source.ResourceTicks);
            Closed.CopyFrom(source.Closed);
            Deposits.Clear();
            foreach (KVPair<ulong, C3SeenDeposit> pair in source.Deposits) Deposits.Add(pair.Key, pair.Value);
            Losses.Clear();
            foreach (KVPair<long, int> pair in source.Losses) Losses.Add(pair.Key, pair.Value);
            Armies.CopyFrom(source.Armies);
            Events.CopyFrom(source.Events);
            Seen.Clear();
            State.CopyFrom(source.State);
        }

        public void Clear()
        {
            Sightings.Clear();
            SightingsByCell.Clear();
            for (int cell = 0; cell < Explored.Length; cell++)
            {
                Explored[cell] = 0;
                ResourceTicks[cell] = 0;
                Closed[cell] = 0;
            }

            for (int index = 0; index < Resources.Length; index++) Resources[index] = default;
            Deposits.Clear();
            Losses.Clear();
            Armies.Clear();
            Events.Clear();
            Seen.Clear();
            Met = 0;
            NextArmy = 1;
        }

        public void Dispose()
        {
            if (!IsCreated) return;
            Sightings.Dispose();
            SightingsByCell.Dispose();
            Explored.Dispose();
            Resources.Dispose();
            ResourceTicks.Dispose();
            Closed.Dispose();
            Deposits.Dispose();
            Losses.Dispose();
            Armies.Dispose();
            Events.Dispose();
            Seen.Dispose();
            State.Dispose();
        }
    }
}
