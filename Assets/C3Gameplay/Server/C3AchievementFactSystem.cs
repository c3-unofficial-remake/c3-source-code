// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using C3World;
using Unity.Entities;

namespace C3Gameplay
{
    // Where the server's systems report a fact toward a slot's achievements
    // (C3AchievementFact); the match's players send each to the clients that
    // play the slot as it is reported. A fact no client receives is lost.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    public partial class C3AchievementFactSystem : SystemBase, IC3SnapshotSection
    {
        public event Action<PlayerSlotId, C3AchievementFact>? Reported;

        protected override void OnCreate() => Enabled = false;

        protected override void OnUpdate() { }

        public void Report(PlayerSlotId slot, C3AchievementFact fact)
        {
            if (slot.IsValid) Reported?.Invoke(slot, fact);
        }

        // The enemy that last hit each building, which set it burning if it
        // burns out, even after the match continues from a save.
        private readonly Dictionary<ulong, uint> burners = new();

        public string SnapshotSection => "achievement-facts";

        public void WriteSnapshot(C3SnapshotWriter writer)
        {
            SavedBurner[] rows = new SavedBurner[burners.Count];
            int index = 0;
            foreach ((ulong building, uint slot) in burners)
                rows[index++] = new SavedBurner { Building = building, Slot = slot };
            writer.SortedRows("burners", rows);
        }

        public void ReadSnapshot(C3SnapshotReader reader)
        {
            burners.Clear();
            foreach (SavedBurner row in reader.Rows<SavedBurner>("burners"))
                if (!burners.TryAdd(row.Building, row.Slot))
                    throw new InvalidDataException("A building has more than one burner.");
        }

        [C3SnapshotRow("achievement-burner")]
        private struct SavedBurner
        {
            public ulong Building;
            public uint Slot;
        }

        public void Hit(ulong building, uint slot) => burners[building] = slot;

        public void Forget(ulong building) => burners.Remove(building);

        // A building burnt out in its slow death: it counts for whoever set it
        // burning.
        public void BurntOut(ulong building)
        {
            if (burners.Remove(building, out uint slot))
                Report(new PlayerSlotId(slot), new C3AchievementFact(C3AchievementFactKind.BuildingBurnt));
        }

        // The fact for the slot of the world's player entity, if any.
        public static void Report(World world, uint slot, C3AchievementFact fact)
        {
            if (slot == 0) return;
            world.GetExistingSystemManaged<C3AchievementFactSystem>()?.Report(new PlayerSlotId(slot), fact);
        }
    }
}
