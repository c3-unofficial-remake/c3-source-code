// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

namespace C3Gameplay
{
    // What a unit can be ordered to do now: the command panel enables its
    // buttons by these, and a bot's own rows carry them as bits.
    public static class C3CommandRules
    {
        // Standing ground holds a weapon in place.
        public static bool CanStandGround(bool armed) => armed;

        // A unit of a type that recruits squads, in none yet, on land; the
        // officers and the troops at hand the squad command checks itself.
        public static bool CanFormUp(bool recruits, ulong squad, bool land) => recruits && squad == 0 && land;

        // A land unit that takes orders can walk aboard a moored ferry.
        public static bool CanBoard(bool land, bool takesOrders) => land && takesOrders;

        public static bool HasRoom(int aboard, int capacity) => aboard < capacity;

        public static bool CanUnload(bool moored, int aboard) => moored && aboard > 0;

        // A moored ferry with room takes more aboard.
        public static bool CanFill(bool moored, int aboard, int capacity) => moored && HasRoom(aboard, capacity);
    }
}
