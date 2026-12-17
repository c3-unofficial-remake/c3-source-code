// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using C3World;
using C3Runtime;

namespace C3UI.Screens.Lobby
{
    // Fixtures for the design gallery (Window > C3 UI > Multiplayer) and the
    // Ranked and Rankings previews, which have no backend yet.
    public static class C3MultiplayerPreviewData
    {
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly (string Name, string Host)[] RoomNames =
        {
            ("Cossack Brothers", "KozakUA"), ("Dnieper Line", "SichRider"), ("King's Host", "Teuton123"),
            ("Hetman's Challenge", "Hetman_77"), ("Danube War", "Musketeer"), ("Black Forest Skirmish", "Dnipro"),
            ("Carpathian Winds", "BlackCossack"), ("Brest Defenders", "Wolyn"), ("Sevastopol Siege", "SteppeWolf"),
            ("Lviv Meeting", "Zaporozhets"), ("Moldavian Stand", "OldGuard"), ("Northern Steppes", "CrimsonRifle"),
            ("Sich Warriors", "Strauss"), ("Golden Horde", "VanDijk"), ("Carpathian Pass", "NordLancer"),
            ("Rhine Crossing", "Sarmatian"), ("Baltic Shore", "Castilian"), ("Vienna 1683", "Highlander"),
            ("Poltava Fields", "Janissary94"), ("Island Hopping", "WingedHussar"), ("No Rush 20", "DonCossack"),
            ("Ranked Warmup", "Royalist"), ("Old School 2v2", "BalkanLion"), ("Highland Clash", "DanubeRider"),
            ("Thousand Peasants", "CrimeaTatar"), ("Fortress Europe", "Medic"), ("Quick 1v1", "NordKing"),
            ("Winter Campaign", "Vistula"), ("Mediterranean", "Frontier"), ("Last Stand", "Svan"),
            ("Friday Night", "Grenadier")
        };

        // The base game's shapes and sizes, by the original's numbers.
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly string[] Shapes =
            { "land", "mediterranean", "peninsulas", "islands", "continents", "continent", "coast", "lakes", "rivers" };
        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly string[] Sizes = { "normal", "large", "huge", "tiny" };

        public static List<C3MultiplayerRoom> Rooms()
        {
            var rooms = new List<C3MultiplayerRoom>();
            for (int index = 0; index < RoomNames.Length; index++)
            {
                (string name, string host) = RoomNames[index];
                int capacity = 2 + index % 4 * 2;
                rooms.Add(new C3MultiplayerRoom(
                    $"preview-{index}", name, host, index * 3 % 8,
                    new C3MapGenerator.MapParameters(C3MapGenerator.MapParameters.DefaultSeed, 1,
                        new Dictionary<string, string> { ["shape"] = Shapes[index % Shapes.Length], ["size"] = Sizes[index % Sizes.Length] }),
                    index % 2 == 0 ? C3VanillaPresets.StartingResources.Millions : C3VanillaPresets.StartingResources.FiveThousand,
                    new[] { C3VanillaPresets.PeaceTime.None, C3VanillaPresets.PeaceTime.Minutes10, C3VanillaPresets.PeaceTime.Minutes20, C3VanillaPresets.PeaceTime.Minutes30 }[index % 4], index % 5 == 2, 1 + index * 7 % capacity, capacity,
                    index % 3 == 0 ? null : 24 + index * 17 % 70,
                    // One room of another build, as a lenient build lists it.
                    otherBuild: index == 2 ? "4f2a91c0d3b5e6f7a8b9c0d1e2f3a4b5c6d7e8f9/nightly" : null));
            }

            return rooms;
        }

        public static List<C3MultiplayerUser> Users()
        {
            string[] names =
            {
                "KozakUA", "SichRider", "Teuton123", "Hetman_77", "Musketeer", "Dnipro", "BlackCossack", "Wolyn",
                "SteppeWolf", "Zaporozhets", "OldGuard", "CrimsonRifle", "Strauss", "VanDijk", "NordLancer"
            };
            var users = new List<C3MultiplayerUser>();
            for (int index = 0; index < names.Length; index++)
            {
                users.Add(new C3MultiplayerUser(names[index], (C3MultiplayerUserStatus)(index % 3)));
            }

            return users;
        }

        public static readonly IReadOnlyList<(string Sender, string Text)> Chat = new[]
        {
            ("SichRider", "anyone for 2v2 on Continents?"), ("Teuton123", "me, give me a sec"),
            ("Hetman_77", "no rush 20 please, last game was a mess"), ("Wolyn", "gg Dnipro, that pikeman wall was evil"),
            ("Dnipro", "haha thanks, wp"), ("OldGuard", "Vienna 1683 room needs 2 more"), ("Strauss", "joining"),
            ("KozakUA", "is 18th century balance still broken?"), ("Musketeer", "artillery is fine, just build walls"),
            ("SteppeWolf", "lf partner for ranked 2v2, 1900+"), ("VanDijk", "gl hf all")
        };
    }
}
