// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;

namespace C3World
{
    // A country of a save, as its picked checkpoint seats it: the slot
    // it owns, its player's name, nation (the original's country sid), team
    // and colour, and the bot that played it, if any, with its name key.
    // A nation drawn at Start of an undecided match is empty
    // (C3MatchMeta.HiddenNations).
    public readonly struct C3SavedCountry : IEquatable<C3SavedCountry>
    {
        public C3SavedCountry(PlayerSlotId slot, string name, string nation, int team, int color, C3BotType? bot,
            string? nameKey = null)
        {
            if (nameKey != null && (bot == null || !C3RosterCountry.IsValidNameKey(nameKey)))
                throw new ArgumentException("Only a bot country has a name key, a short one.", nameof(nameKey));
            if (!slot.IsValid || slot.Value > C3ControlSet.MaximumSlot)
                throw new ArgumentOutOfRangeException(nameof(slot), slot, "The country slot is invalid.");
            Slot = slot;
            Name = name ?? throw new ArgumentNullException(nameof(name));
            Nation = nation ?? throw new ArgumentNullException(nameof(nation));
            Team = team;
            Color = color;
            Bot = bot;
            NameKey = nameKey;
        }

        public PlayerSlotId Slot { get; }
        public string Name { get; }
        public string Nation { get; }
        public int Team { get; }
        public int Color { get; }
        public C3BotType? Bot { get; }
        // C3RosterCountry.NameKey.
        public string? NameKey { get; }

        public bool Equals(C3SavedCountry other) => Slot == other.Slot && Name == other.Name &&
            Nation == other.Nation && Team == other.Team && Color == other.Color && Equals(Bot, other.Bot) &&
            NameKey == other.NameKey;
        public override bool Equals(object? obj) => obj is C3SavedCountry other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Slot, Name, Nation, Team, Color, Bot, NameKey);
    }

    // A file a room sends whole: where it is on this machine, its size and
    // its SHA-256 digest, which the receiver checks its copy against.
    public sealed class C3SaveFile
    {
        public C3SaveFile(string path, long size, byte[] digest)
        {
            if (size <= 0) throw new ArgumentOutOfRangeException(nameof(size));
            if (digest.Length != C3SavedGame.DigestBytes) throw new ArgumentException("A digest is 32 bytes.", nameof(digest));
            Path = path;
            Size = size;
            Digest = digest;
        }

        public string Path { get; }
        public long Size { get; }
        public byte[] Digest { get; }

        public static C3SaveFile Of(string path)
        {
            using FileStream file = File.OpenRead(path);
            using SHA256 sha = SHA256.Create();
            return new C3SaveFile(path, file.Length, sha.ComputeHash(file));
        }
    }

    // The minimap terrain a room previews a save on, and the map it covers.
    public readonly struct C3SaveTerrain
    {
        public C3SaveTerrain(byte[] image, int mapWidth, int mapHeight)
        {
            Image = image;
            MapWidth = mapWidth;
            MapHeight = mapHeight;
        }

        public byte[] Image { get; }
        public int MapWidth { get; }
        public int MapHeight { get; }
    }

    // A save a room or Custom Game continues, as the room shows it: its name
    // (the host's alone; joiners get none), the SHA-256 digest of the save
    // file, which names this pick, the countries its picked checkpoint
    // seats and the rules it was written under. Joiners never receive the
    // save: the match server sends its world as they join.
    public sealed class C3SavedGame : IEquatable<C3SavedGame>
    {
        public const int DigestBytes = 32;

        public C3SavedGame(string name, byte[] digest, IReadOnlyList<C3SavedCountry> countries,
            ulong? tick = null, C3MatchRules? rules = null, bool unplayed = false, IReadOnlyList<string>? addons = null,
            bool played = true)
        {
            Played = played;
            Addons = addons ?? Array.Empty<string>();
            if (digest.Length != DigestBytes) throw new ArgumentException("A digest is 32 bytes.", nameof(digest));
            Name = name ?? throw new ArgumentNullException(nameof(name));
            Digest = digest;
            Countries = countries;
            Tick = tick;
            Rules = rules ?? C3MatchRules.Default;
            Unplayed = unplayed;
        }

        public string Name { get; }
        public byte[] Digest { get; }
        public IReadOnlyList<C3SavedCountry> Countries { get; }
        // Null continues the last saved checkpoint.
        public ulong? Tick { get; }
        public C3MatchRules Rules { get; }
        // No human has played it yet (an imported battle, mission or map):
        // players sit in its countries as in a fresh room, not by name.
        public bool Unplayed { get; }
        // A match played it (C3MatchMeta.played): its environment rules and
        // sky are its own, where a map's stay a choice.
        public bool Played { get; }
        // The common addons a match on the save loads: the ones its file
        // recorded (C3MatchAddons.Requirements). Known where the save's
        // file is; empty on a joiner, who has the room's list.
        public IReadOnlyList<string> Addons { get; }

        // Reads a continuable save off the main thread: see Prepare.
        public static Task<(C3SavedGame Room, C3SaveFile Save, C3SaveTerrain? Terrain)> PrepareAsync(string path,
            C3GameInstallation install, CancellationToken cancellationToken, ulong? tick = null) =>
            Task.Run(() => Prepare(path, install, tick), cancellationToken);

        // The room's save, the save file itself and its minimap terrain,
        // which joiners preview the save on.
        public static (C3SavedGame Room, C3SaveFile Save, C3SaveTerrain? Terrain) Prepare(string path,
            C3GameInstallation install, ulong? tick = null, C3StepTimes? steps = null)
        {
            IReadOnlyList<C3SavedCountry> countries;
            C3MatchRules rules;
            string name;
            bool unplayed, played;
            C3SaveTerrain? terrain;
            IReadOnlyList<string> addons;
            using (C3MatchContainerReader archive = C3MatchContainerReader.Open(path))
            {
                addons = Array.ConvertAll(archive.Meta.addons, addon => addon.id);
                countries = CountriesOf(archive, tick);
                rules = C3WorldSnapshot.ReadRules(archive, tick);
                name = NameOf(archive, path);
                unplayed = archive.Meta.humans == 0;
                played = archive.Meta.played;
                terrain = TerrainOf(archive);
                steps?.Mark("read");
            }

            C3SaveFile save = C3SaveFile.Of(path);
            steps?.Mark("hash save");
            return (new C3SavedGame(name, save.Digest, countries, tick, rules, unplayed, addons, played), save, terrain);
        }

        // The save's starting world as a match server sends it to the
        // players that join (C3PreJoinServerSystem.ServeWorld): a world file
        // with the world the match started on, its catalog numbering, the
        // players and the minimap terrain, never the replay feed, snapshots,
        // statistics or screenshots. Written in working, read and removed.
        // Off the main thread.
        public static byte[] WorldCopy(string path, string working) => Copy(working, temporary =>
        {
            using C3MatchContainerReader archive = C3MatchContainerReader.Open(path);
            WriteWorld(archive, temporary);
        });

        // A generated match's starting world, as its server generated it,
        // in the same world file a save's copy is. install: the server's,
        // whose addons the world's rules name.
        internal static byte[] WorldCopy(C3MatchWorld world, C3SidTable sids, string[] setup, string working,
            C3GameInstallation? install) =>
            Copy(working, temporary =>
            {
                C3MatchMeta meta = new()
                {
                    build = C3Build.Commit,
                    ticksPerSecond = world.Blueprint.Timing.SimulationTicksPerSecond,
                    map = new C3MatchMap
                        { name = world.Name, width = world.Blueprint.Terrain.Width, height = world.Blueprint.Terrain.Height },
                    setup = setup, cheats = world.Rules.Cheats, finished = true,
                    addons = world.Rules.Addons.Count == 0
                        ? Array.Empty<C3MatchAddon>()
                        : C3MatchAddons.Requirements((install ?? throw new InvalidOperationException(
                            "A server whose rules name addons copies its world with its installation's.")).Addons, world.Rules.Addons)
                };
                meta.AddSection(C3MatchWorldCodec.Section);
                using var writer = new C3MatchContainerWriter(temporary, meta);
                writer.Transaction(file =>
                {
                    file.WriteSids(sids);
                    foreach ((string entry, byte[] bytes) in C3MatchWorldCodec.Encode(world)) file.Append(entry, bytes);
                });
            });

        private static byte[] Copy(string working, Action<string> write)
        {
            Directory.CreateDirectory(working);
            string temporary = System.IO.Path.Combine(working, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                write(temporary);
                return File.ReadAllBytes(temporary);
            }
            finally
            {
                File.Delete(temporary);
            }
        }

        // The countries a save's checkpoint (the last saved without a tick)
        // seats, the rules it was written under, its name and whether nobody
        // played it yet (Unplayed) and its minimap terrain, off the main
        // thread: Custom Game continues the save itself.
        public static Task<(IReadOnlyList<C3SavedCountry> Countries, C3MatchRules Rules, string Name, bool Unplayed,
            C3SaveTerrain? Terrain, C3AddonNeed[] Addons)> ReadCheckpointAsync(string path, CancellationToken cancellationToken,
            ulong? tick = null) => Task.Run(() =>
        {
            using C3MatchContainerReader archive = C3MatchContainerReader.Open(path);
            return (CountriesOf(archive, tick), C3WorldSnapshot.ReadRules(archive, tick), NameOf(archive, path),
                archive.Meta.humans == 0, TerrainOf(archive), C3MatchAddons.Needs(archive.Meta.addons));
        }, cancellationToken);

        private static C3SaveTerrain? TerrainOf(C3MatchContainerReader archive) =>
            archive.Contains(C3MatchContainer.PreviewEntry) && archive.Meta.map.width > 0 && archive.Meta.map.height > 0
                ? new C3SaveTerrain(archive.Read(C3MatchContainer.PreviewEntry), archive.Meta.map.width,
                    archive.Meta.map.height)
                : null;

        // The name Save Game (or an import) gave it, else its file's, as listed.
        internal static string NameOf(C3MatchContainerReader archive, string path) =>
            archive.Meta.name.Length != 0 ? archive.Meta.name : System.IO.Path.GetFileNameWithoutExtension(path);

        private static IReadOnlyList<C3SavedCountry> CountriesOf(C3MatchContainerReader archive, ulong? tick)
        {
            List<C3SavedCountry> countries = new();
            Dictionary<uint, C3MatchFilePlayer> players = new();
            foreach (C3MatchFilePlayer player in archive.Meta.players) players[(uint)player.slot] = player;
            HashSet<uint> random = archive.Meta.HiddenNations();
            foreach (C3RosterCountry country in C3WorldSnapshot.ReadCountries(archive, tick))
            {
                players.TryGetValue(country.Slot.Value, out C3MatchFilePlayer? player);
                countries.Add(new C3SavedCountry(country.Slot,
                    player?.name ?? country.Bot?.Name ?? country.Slot.ToString(),
                    random.Contains(country.Slot.Value) ? string.Empty : player?.country ?? string.Empty,
                    player?.team ?? 0, player?.color ?? 0, country.Bot, country.NameKey));
            }

            return countries;
        }

        // A fresh container holds only what it is given: nothing deleted from
        // the save lingers in its free pages.
        private static void WriteWorld(C3MatchContainerReader archive, string destination)
        {
            C3MatchMeta source = archive.Meta;
            C3MatchMeta meta = new()
            {
                build = source.build, ticksPerSecond = source.ticksPerSecond,
                map = source.map, setup = source.setup, cheats = source.cheats, finished = true, addons = source.addons,
                players = Array.ConvertAll(source.players, player => new C3MatchFilePlayer
                {
                    slot = player.slot, name = player.name, country = player.country, color = player.color, team = player.team,
                    nameKey = player.nameKey, bot = player.bot, botKey = player.botKey, botAddon = player.botAddon
                })
            };
            meta.AddSection(C3MatchWorldCodec.Section);
            using var writer = new C3MatchContainerWriter(destination, meta);
            writer.Transaction(copy =>
            {
                // Joiners number the match as the save does.
                copy.WriteSids(archive.Sids);
                foreach ((string name, byte[] bytes) in archive.ReadEach(
                             archive.Names.Where(name => name.StartsWith(C3MatchWorldCodec.Prefix, StringComparison.Ordinal))))
                    copy.Append(name, bytes);
                if (archive.Contains(C3MatchContainer.MinimapEntry))
                    C3MatchContainer.AppendImage(copy.Database, "minimap", 0, archive.Read(C3MatchContainer.MinimapEntry));
            });
        }

        public bool Equals(C3SavedGame? other)
        {
            if (other is null || Name != other.Name || Tick != other.Tick ||
                Unplayed != other.Unplayed || Played != other.Played ||
                !Rules.Equals(other.Rules) ||
                !Digest.AsSpan().SequenceEqual(other.Digest) ||
                Countries.Count != other.Countries.Count) return false;
            for (int index = 0; index < Countries.Count; index++)
                if (!Countries[index].Equals(other.Countries[index])) return false;
            return true;
        }

        public override bool Equals(object? obj) => obj is C3SavedGame other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Name, Digest[0], Digest[1], Countries.Count, Tick);
    }
}
