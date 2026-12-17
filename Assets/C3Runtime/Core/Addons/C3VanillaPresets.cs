// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

namespace C3Runtime
{
    // The ids of the base package's preset rows (vanilla/presets.luau), for
    // code and tests that name one. The engine never depends on a row being
    // there: an addon may add rows, and the data's default row stands in for
    // an empty id (C3World.C3MatchPresets).
    public static class C3VanillaPresets
    {
        public static class StartingResources
        {
            public const string OneThousand = "one-thousand";
            public const string FourThousand = "four-thousand";
            public const string FiveThousand = "five-thousand";
            public const string Millions = "millions";
            public const string Random = "random";
            public const string FromMap = "from-map";
        }

        public static class PeaceTime
        {
            public const string None = "none";
            public const string Minutes10 = "minutes10";
            public const string Minutes15 = "minutes15";
            public const string Minutes20 = "minutes20";
            public const string Minutes30 = "minutes30";
            public const string Minutes45 = "minutes45";
            public const string Minutes60 = "minutes60";
            public const string Minutes90 = "minutes90";
            public const string Minutes120 = "minutes120";
            public const string Minutes180 = "minutes180";
            public const string Minutes240 = "minutes240";
        }

        public static class StartingUnits
        {
            public const string Default = "default";
            public const string Army = "army";
            public const string BigArmy = "big-army";
            public const string HugeArmy = "huge-army";
            public const string ArmyOfPeasants = "army-of-peasants";
            public const string DifferentNations = "different-nations";
            public const string Towers = "towers";
            public const string Cannons = "cannons";
            public const string CannonsAndHowitzers = "cannons-and-howitzers";
            public const string Barracks18 = "barracks18";
            public const string Barracks17 = "barracks17";
            public const string Village = "village";
            public const string LogCabins = "log-cabins";
            public const string Union = "union";
        }

        public static class PopulationLimit
        {
            public const string Default = "default";
            public const string Units500 = "units500";
            public const string Units750 = "units750";
            public const string Units1000 = "units1000";
            public const string Units1500 = "units1500";
            public const string Units2200 = "units2200";
            public const string Units3000 = "units3000";
            public const string Units5000 = "units5000";
            public const string Units8000 = "units8000";
            public const string NoHousing = "no-housing";
        }

        public static class GameSpeed
        {
            public const string Normal = "normal";
            public const string Fast = "fast";
            public const string VeryFast = "very-fast";
            public const string UltraFast = "ultra-fast";
        }

        public static class TimeLimit
        {
            public const string Minutes30 = "minutes30";
            public const string Minutes45 = "minutes45";
            public const string Minutes60 = "minutes60";
            public const string Minutes90 = "minutes90";
            public const string Minutes120 = "minutes120";
            public const string Minutes240 = "minutes240";
            public const string Minutes480 = "minutes480";
        }
    }
}
