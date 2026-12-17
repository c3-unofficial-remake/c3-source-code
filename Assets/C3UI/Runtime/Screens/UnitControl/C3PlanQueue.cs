// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;

namespace C3UI.Screens.UnitControl
{
    // One planned unit, building or research: the unit control command it
    // came from and how many the player still wants.
    public sealed class C3PlanItem
    {
        internal C3PlanItem(UnitControlCommand command, bool countable)
        {
            Command = command;
            Countable = countable;
        }

        public UnitControlCommand Command { get; }
        public int Count { get; internal set; }
        // Wanted without end, shown as ∞ as an infinite production order is:
        // what is made takes nothing off it and it never drops on its own.
        // Its count waits for it to be finite again.
        public bool Pinned { get; internal set; }
        // False for a research the player makes once; a building's own
        // upgrade counts, one for each building of its kind.
        public bool Countable { get; }
        internal bool Same(UnitControlCommand command) => Command.Kind == command.Kind && Command.Value == command.Value;
    }

    // The player's plan queue: a reminder of what to make next,
    // in the order added. It orders nothing itself: the player makes each
    // item from the unit control or with a click on it, and an item drops
    // once made, unless pinned (∞). The client
    // reports it on its player-view track, which replays it and a save or
    // rejoin restores.
    public sealed class C3PlanQueue
    {
        private readonly List<C3PlanItem> items = new();
        // How many of each thing the player had made at the last look; a
        // thing not here has not been looked at since it was planned.
        private readonly Dictionary<(UnitControlCommandKind, string), int> made = new();

        public IReadOnlyList<C3PlanItem> Items => items;
        // As many items, and as many of one, as a save or rejoin keeps
        // (C3PlayerViewSample): more would be lost there.
        public const int MaximumItems = C3World.C3PlayerViewSample.MaximumPlans;
        public const int MaximumCount = C3World.C3PlayerViewSample.MaximumPlanCount;
        public bool Full => items.Count >= MaximumItems;

        // Whether a command is made more than once: by default anything but a
        // research. The game's catalogs tell a building's own upgrade apart.
        public Func<UnitControlCommand, bool> CountableWhen { get; set; } =
            command => command.Kind != UnitControlCommandKind.Research;
        // Changes with every edit, so a view redraws only on one.
        public int Revision { get; private set; }

        public static bool Plans(UnitControlCommandKind kind) =>
            kind is UnitControlCommandKind.Produce or UnitControlCommandKind.Build or UnitControlCommandKind.Research;

        // The last item gets one more when it is the same thing; anything
        // else goes after it, so the queue keeps the order the player planned
        // in. False for a command that is not a thing to make, and for a new
        // item once the queue is full.
        public bool Add(UnitControlCommand command)
        {
            if (!Plans(command.Kind) || command.Value.Length == 0) return false;
            if (items.Count > 0 && items[^1].Same(command))
            {
                Increase(items.Count - 1, 1);
                return true;
            }
            if (Full) return false;
            items.Add(new C3PlanItem(command, CountableWhen(command)) { Count = 1 });
            Revision++;
            return true;
        }

        public void Increase(int index, int amount)
        {
            if (index < 0 || index >= items.Count || amount <= 0) return;
            C3PlanItem item = items[index];
            if (item.Pinned) return;
            int count = item.Countable ? (int)Math.Min((long)item.Count + amount, MaximumCount) : 1;
            if (count == item.Count) return;
            item.Count = count;
            Revision++;
        }

        // Fewer of it; at none it drops. An ∞ item drops at once, as the unit
        // control cancels an infinite order whole rather than counting it
        // down.
        public void Decrease(int index, int amount)
        {
            if (index < 0 || index >= items.Count || amount <= 0) return;
            C3PlanItem item = items[index];
            item.Count -= amount;
            if (item.Pinned || item.Count <= 0) items.RemoveAt(index);
            Revision++;
        }

        // Fewer of it, never below one: the wheel only counts and never
        // drops an item, so an ∞ item or one counted once stays as it is.
        public void Lower(int index, int amount)
        {
            if (index < 0 || index >= items.Count || amount <= 0) return;
            C3PlanItem item = items[index];
            if (item.Pinned) return;
            int count = Math.Max(1, item.Count - amount);
            if (count == item.Count) return;
            item.Count = count;
            Revision++;
        }

        // ∞ and back to the count it had, at least one.
        public void TogglePin(int index)
        {
            if (index < 0 || index >= items.Count) return;
            C3PlanItem item = items[index];
            item.Pinned = !item.Pinned;
            if (!item.Pinned && item.Countable) item.Count = Math.Max(item.Count, 1);
            Revision++;
        }

        public void Drop(int index)
        {
            if (index < 0 || index >= items.Count) return;
            items.RemoveAt(index);
            Revision++;
        }

        // How many of a thing the player has made so far, over the match:
        // each one made since the last look goes to the first item of it in
        // the queue with any left, then the next; an ∞ item takes all that
        // reach it and keeps wanting more. A loss only lowers the mark. An
        // item made in full drops. Nothing else drops an item, so one waiting
        // for resources stays.
        public void Observe(UnitControlCommand command, int count)
        {
            var key = (command.Kind, command.Value);
            bool seen = made.TryGetValue(key, out int previous);
            made[key] = count;
            if (!seen || count <= previous) return;
            int left = count - previous;
            for (int index = 0; index < items.Count && left > 0;)
            {
                C3PlanItem item = items[index];
                if (!item.Same(command) || item.Count == 0 && !item.Pinned) { index++; continue; }
                if (item.Pinned) break;
                int taken = Math.Min(left, item.Count);
                item.Count -= taken;
                left -= taken;
                Revision++;
                if (item.Count == 0) items.RemoveAt(index);
                else index++;
            }
        }

        // What the rest of an item still lacks, in the given resource order:
        // its price for each one not yet under way (queued, building or being
        // researched, which is paid already) beyond what is held.
        public static IEnumerable<(C3World.C3ResourceKind Kind, int Amount)> Missing(
            IReadOnlyList<C3Gameplay.C3ResourceCost> price, int count, int underway,
            IEnumerable<C3World.C3ResourceKind> order, Func<C3World.C3ResourceKind, int> held)
        {
            long unpaid = Math.Max(0, count - underway);
            foreach (C3World.C3ResourceKind kind in order)
            {
                long needed = 0;
                foreach (C3Gameplay.C3ResourceCost cost in price)
                    if (cost.Kind == kind) needed += cost.Amount * unpaid;
                long lacking = needed - held(kind);
                if (lacking > 0) yield return (kind, (int)Math.Min(lacking, int.MaxValue));
            }
        }

        // Forgets what was made so far: the next look counts from then, as
        // when the player starts commanding another country.
        public void ForgetMade() => made.Clear();

        public void Clear()
        {
            if (items.Count == 0) return;
            items.Clear();
            made.Clear();
            Revision++;
        }

        // The queue as a save, a rejoin or a recording holds it, in place of
        // this one. Each item counts from what is made after it.
        public void Restore(IEnumerable<(UnitControlCommand Command, int Count, bool Pinned)> restored)
        {
            items.Clear();
            made.Clear();
            foreach (var (command, count, pinned) in restored)
                if (!Full && Plans(command.Kind) && command.Value.Length > 0)
                {
                    bool countable = CountableWhen(command);
                    items.Add(new C3PlanItem(command, countable)
                        { Count = countable ? Math.Min(count, MaximumCount) : Math.Min(count, 1), Pinned = pinned });
                }
            Revision++;
        }
    }
}
