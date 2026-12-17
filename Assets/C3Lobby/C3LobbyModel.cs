// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using C3MapGenerator;
using C3World;

namespace C3Lobby
{
    // The room's data as every member sees it: the state the host broadcasts
    // and the joiners render.

    // What a seat is. A player in an Open seat plays; in a Spectator seat it
    // watches. Closed and AI seats hold no player, and an Open seat without
    // one is an absent player: it produces nothing at start. A Spectator seat
    // always holds a player; the room shows it as an open seat whose nation
    // is Spectator, as the original's country list adds one.
    public enum C3LobbySeatKind : byte { Open, Closed, Ai, Spectator }

    // What a proposal asks to change: a room option (C3RoomOptions) by key
    // and value name, or a detail of a seat (the argument is the seat index).
    public enum C3LobbySetting : byte
    {
        Option = 1,
        SeatKind = 2,
        SeatNation = 3,
        SeatTeam = 4,
        // A joiner asks for a room addon (C3AddonSharing.Request): the
        // server proposes it for the host to send, never a joiner.
        Addon = 5,
        // A member points the room at an option and the value it holds:
        // a chat line, never a change (C3LobbyProposal.Pointing).
        Point = 6,
        // The match restrictions as a whole (C3MatchContentRules), as the
        // proposer drafted them.
        Content = 7,
        // The nation pool as a whole: its mode and its nations.
        NationPool = 8
    }

    // Why a request changed nothing.
    public enum C3LobbyRequestRejectReason : byte
    {
        NoSuchSeat = 1,
        // The seat holds a player, or a player cannot sit in that kind of seat.
        SeatUnavailable = 2,
        // Maximum playing seats already play.
        PlayingSeatsFull = 3,
        // The player's seat does not play.
        NotPlaying = 4,
        // Another playing seat has that colour.
        ColourTaken = 5,
        // Only a hosted room's controller changes the room or starts it.
        NotController = 6,
        // A joiner is not ready, or no seat plays.
        CannotStart = 7,
        CannotKick = 8,
        InvalidAssignment = 9,
        InvalidPlayerCount = 10,
        // The room continues a save, which fixes the map, the options and
        // each country's nation, team and colour.
        FixedBySave = 11,
        // A joiner got ready without the room's save.
        MissingSave = 12,
        // A joiner got ready without one of the room's addons, or with another version or content of it.
        MissingAddon = 16,
        // A save a hosted room's controller sends exceeds a match file's size limit.
        SaveTooLarge = 13,
        // A hosted room's server could not receive or continue its
        // controller's pick: it stopped coming, did not match, or does not
        // open as a save.
        SaveFailed = 14,
        // The room's options (C3RoomOptions) do not offer that value now.
        OptionUnavailable = 15,
        // The room's server does not hold that addon in that version, or
        // cannot send it (AddonWanted).
        AddonUnavailable = 17,
        // The room's host does not share addons (C3AddonSharing.Off).
        AddonNotShared = 18,
        // The room's host refused to send the addon.
        AddonRefused = 19,
        // The member's chat lines and pointers came too fast (C3LobbyHost.AdmitChat).
        RateLimited = 20
    }

    public enum C3NationPoolMode : byte { Blacklist, Whitelist }

    // The nations a "Random" seat draws from, of those the match may be
    // played as: a blacklist never draws its nations, a whitelist draws only
    // them. A nation picked by name is not limited. The default blacklist
    // names none.
    public readonly struct C3NationPool : IEquatable<C3NationPool>
    {
        private readonly string[]? ids;

        public C3NationPool(C3NationPoolMode mode, IEnumerable<C3Nation> nations)
        {
            if (!Enum.IsDefined(typeof(C3NationPoolMode), mode)) throw new ArgumentOutOfRangeException(nameof(mode));
            Mode = mode;
            ids = nations.Select(nation => nation.Id).Distinct().OrderBy(id => id, StringComparer.Ordinal).ToArray();
            if (mode == C3NationPoolMode.Whitelist && ids.Length == 0)
                throw new ArgumentException("The nation pool leaves no nation to draw.", nameof(nations));
        }

        internal static C3NationPool? ForSelection(IReadOnlyCollection<C3Nation> included, IEnumerable<C3Nation> excluded)
        {
            if (included.Count == 0) return null;
            var blacklist = new C3NationPool(C3NationPoolMode.Blacklist, excluded);
            var whitelist = new C3NationPool(C3NationPoolMode.Whitelist, included);
            int blackBytes = blacklist.NationsBytes;
            int whiteBytes = whitelist.NationsBytes;
            if (Math.Min(blackBytes, whiteBytes) > C3LobbySettingsCodec.MaximumTextBytes) return null;
            return whiteBytes < blackBytes ? whitelist : blacklist;
        }

        internal bool FitsRoomSettings => NationsBytes <= C3LobbySettingsCodec.MaximumTextBytes;
        private int NationsBytes => Encoding.UTF8.GetByteCount(NationsText);

        public C3NationPoolMode Mode { get; }
        public bool Lists(C3Nation nation) => ids != null && Array.IndexOf(ids, nation.Id) >= 0;

        // A Random seat's nation: one the pool leaves, or any when the
        // nations played (other addons) leave the pool none.
        public C3Nation Draw(Random random, IReadOnlyList<C3Nation> playable)
        {
            C3Nation[] drawable = Drawable(playable);
            return drawable.Length != 0 ? drawable[random.Next(drawable.Length)] : playable[random.Next(playable.Count)];
        }

        // Empty when the pool leaves none of the playable nations.
        public C3Nation[] Drawable(IEnumerable<C3Nation> playable)
        {
            var pool = this;
            return playable.Where(nation => pool.Lists(nation) == (pool.Mode == C3NationPoolMode.Whitelist)).ToArray();
        }

        // Settings text: the mode, then the listed nations' ids.
        public string NationsText => string.Join(",", ids ?? Array.Empty<string>());

        public static C3NationPool Parse(string mode, string nations) =>
            new(C3MatchArgument.ParseEnum<C3NationPoolMode>(mode), nations.Length == 0
                ? Array.Empty<C3Nation>()
                : Array.ConvertAll(nations.Split(','), id => new C3Nation(id)));

        public bool Equals(C3NationPool other) => Mode == other.Mode && NationsText == other.NationsText;
        public override bool Equals(object? obj) => obj is C3NationPool other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Mode, NationsText);
    }

    // Map generation, placement and nation settings shared by every room
    // member: the seed and the generator's fields' values, the map shape
    // among them (MapParameters), where the players start, the locks and
    // the nation pool.
    public readonly struct C3LobbyMap : IEquatable<C3LobbyMap>
    {
        private static readonly IReadOnlyDictionary<string, string> NoValues = new Dictionary<string, string>();
        private readonly IReadOnlyDictionary<string, string>? values;

        public C3LobbyMap(int randkey0, int randkey1, IReadOnlyDictionary<string, string>? values = null, int playerCount = 0,
            C3StartPositions startPositions = C3StartPositions.Random, int assignmentSeed = 0, int fixedPlayerCount = 0,
            C3MapPreview preview = C3MapPreview.Full, bool countriesLocked = false, C3NationPool nationPool = default, bool teamsLocked = false)
        {
            // MapParameters copies the values and checks them.
            this.values = new MapParameters(MapParameters.SeedOf(randkey0, randkey1), 1, values).Values;
            Randkey0 = randkey0;
            Randkey1 = randkey1;
            if (playerCount is < 0 or > C3LobbyState.MaximumPlaying) throw new ArgumentOutOfRangeException(nameof(playerCount));
            if (!Enum.IsDefined(typeof(C3StartPositions), startPositions)) throw new ArgumentOutOfRangeException(nameof(startPositions));
            PlayerCount = playerCount;
            if (fixedPlayerCount is < 0 or > C3LobbyState.MaximumPlaying) throw new ArgumentOutOfRangeException(nameof(fixedPlayerCount));
            FixedPlayerCount = fixedPlayerCount;
            if (!Enum.IsDefined(typeof(C3MapPreview), preview)) throw new ArgumentOutOfRangeException(nameof(preview));
            if (startPositions == C3StartPositions.Manual && preview != C3MapPreview.Full)
                throw new ArgumentException("Manual start positions need the full map preview.", nameof(preview));
            StartPositions = startPositions;
            AssignmentSeed = assignmentSeed;
            Preview = preview;
            CountriesLocked = countriesLocked;
            TeamsLocked = teamsLocked;
            NationPool = nationPool;
        }

        // The generator's fields by their ids, the map shape among them; one left out is its default.
        public IReadOnlyDictionary<string, string> Values => values ?? NoValues;
        public int Randkey0 { get; }
        public int Randkey1 { get; }
        public int PlayerCount { get; }
        // An authored layout supplies its count; zero is a generated layout.
        public int FixedPlayerCount { get; }
        public int SpawnCount(int occupied) => FixedPlayerCount > 0 ? FixedPlayerCount : PlayerCount > 0 ? PlayerCount : occupied;
        public C3StartPositions StartPositions { get; }
        public int AssignmentSeed { get; }
        public C3MapPreview Preview { get; }
        // Players keep the nation the host gives their seat.
        public bool CountriesLocked { get; }
        // Players keep the team the host gives their seat; theirs is a proposal.
        public bool TeamsLocked { get; }
        public C3NationPool NationPool { get; }

        // Manual needs the full preview: any other falls back to Random.
        public C3LobbyMap WithPreview(C3MapPreview preview) => new(Randkey0, Randkey1, Values, PlayerCount,
            StartPositions == C3StartPositions.Manual && preview != C3MapPreview.Full ? C3StartPositions.Random : StartPositions,
            AssignmentSeed, FixedPlayerCount, preview, CountriesLocked, NationPool, TeamsLocked);

        // The same map with other fields.
        public C3LobbyMap WithValues(IReadOnlyDictionary<string, string> values) =>
            new(Randkey0, Randkey1, values, PlayerCount, StartPositions, AssignmentSeed, FixedPlayerCount, Preview,
                CountriesLocked, NationPool, TeamsLocked);

        public C3LobbyMap WithPlayerCount(int playerCount) =>
            new(Randkey0, Randkey1, Values, playerCount, StartPositions, AssignmentSeed, FixedPlayerCount, Preview,
                CountriesLocked, NationPool, TeamsLocked);

        public bool SameTerrain(C3LobbyMap other) => Parameters(1).Equals(other.Parameters(1)) &&
            PlayerCount == other.PlayerCount && FixedPlayerCount == other.FixedPlayerCount;

        // The Custom Game defaults with fresh keys drawn as the original's
        // GenerateMapRandKey does: a non-negative 31-bit random sign-extended
        // into the pair, so key0 is always 0. Wider keys can run RandomExt
        // negative, which the original's own keys never do.
        public static C3LobbyMap Fresh(Random random) => new(0, random.Next(int.MaxValue));

        public MapParameters Parameters(int players) =>
            new(MapParameters.SeedOf(Randkey0, Randkey1), SpawnCount(players), Values);

        [C3Runtime.C3ProcessShared("constant table")]
        private static readonly (string Key, string Default, Func<C3LobbyMap, string> Text)[] PlacementSettings =
        {
            ("start-points", "0", map => map.PlayerCount.ToString(CultureInfo.InvariantCulture)),
            ("start-positions", "random", map => C3MatchArgument.EnumName(map.StartPositions)),
            ("assignment-seed", "0", map => map.AssignmentSeed.ToString(CultureInfo.InvariantCulture)),
            ("fixed-start-points", "0", map => map.FixedPlayerCount.ToString(CultureInfo.InvariantCulture)),
            ("map-preview", "full", map => C3MatchArgument.EnumName(map.Preview)),
            ("lock-countries", "off", map => map.CountriesLocked ? "on" : "off"),
            ("lock-teams", "off", map => map.TeamsLocked ? "on" : "off"),
            ("nation-pool", "blacklist", map => C3MatchArgument.EnumName(map.NationPool.Mode)),
            ("nation-pool-nations", "", map => map.NationPool.NationsText)
        };

        // The nation pool's settings: the room keeps them with the map, a
        // saved preset with the rules.
        [C3Runtime.C3ProcessShared("constant table")]
        public static readonly string[] NationPoolKeys = { "nation-pool", "nation-pool-nations" };

        // Whether a key of a room's settings table is the map's: every key
        // that is no rule's, a generator's fields included.
        public static bool ContainsKey(string key) =>
            !C3MatchRules.IsRule(key) && !C3MatchRules.IsContentKey(key) && !C3ContentSelects.IsSelect(key);

        public Dictionary<string, string> ToMap()
        {
            var values = C3MapSettings.ToMap(Parameters(1));
            values.Remove(C3MapSettings.SpawnCount);
            foreach (var setting in PlacementSettings) values.Add(setting.Key, setting.Text(this));
            return values;
        }

        public static C3LobbyMap FromMap(IReadOnlyDictionary<string, string> values)
        {
            var generator = new Dictionary<string, string>(values);
            var placement = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var setting in PlacementSettings)
            {
                placement.Add(setting.Key, generator.TryGetValue(setting.Key, out string text) ? text : setting.Default);
                generator.Remove(setting.Key);
            }
            MapParameters map = C3MapSettings.FromMap(generator, 1);
            try
            {
                return new C3LobbyMap(map.Randkey0, map.Randkey1, map.Values,
                    int.Parse(placement["start-points"], NumberStyles.None, CultureInfo.InvariantCulture),
                    C3MatchArgument.ParseEnum<C3StartPositions>(placement["start-positions"]),
                    int.Parse(placement["assignment-seed"], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture),
                    int.Parse(placement["fixed-start-points"], NumberStyles.None, CultureInfo.InvariantCulture),
                    C3MatchArgument.ParseEnum<C3MapPreview>(placement["map-preview"]),
                    placement["lock-countries"] switch
                    {
                        "on" => true, "off" => false,
                        _ => throw new FormatException("Invalid lock-countries setting.")
                    },
                    C3NationPool.Parse(placement["nation-pool"], placement["nation-pool-nations"]),
                    placement["lock-teams"] switch
                    {
                        "on" => true, "off" => false,
                        _ => throw new FormatException("Invalid lock-teams setting.")
                    });
            }
            catch (Exception exception) when (exception is ArgumentException or OverflowException)
            {
                throw new FormatException("Invalid map settings.", exception);
            }
        }

        public bool Equals(C3LobbyMap other) => Parameters(1).Equals(other.Parameters(1)) && PlayerCount == other.PlayerCount &&
            StartPositions == other.StartPositions && AssignmentSeed == other.AssignmentSeed && FixedPlayerCount == other.FixedPlayerCount &&
            Preview == other.Preview && CountriesLocked == other.CountriesLocked && TeamsLocked == other.TeamsLocked &&
            NationPool.Equals(other.NationPool);
        public override bool Equals(object? obj) => obj is C3LobbyMap other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Randkey0, Randkey1, Values.Count);
    }

    public readonly struct C3LobbySeat : IEquatable<C3LobbySeat>
    {
        // Team 0 is no team.
        public const int MaximumTeam = 8;

        public C3LobbySeat(C3LobbySeatKind kind, string? bot, int player, C3Nation? nation, int team, int color,
            int order = 0, string? nameKey = null)
        {
            if (nameKey != null && (bot == null || !C3RosterCountry.IsValidNameKey(nameKey)))
                throw new ArgumentOutOfRangeException(nameof(nameKey));
            if (!Enum.IsDefined(typeof(C3LobbySeatKind), kind)) throw new ArgumentOutOfRangeException(nameof(kind));
            if (bot == null ? kind == C3LobbySeatKind.Ai : kind != C3LobbySeatKind.Ai || !C3BotType.IsValidId(bot))
                throw new ArgumentOutOfRangeException(nameof(bot));
            if (player is < -1 or >= C3LobbyState.MaximumPlayers ||
                player >= 0 && kind is not (C3LobbySeatKind.Open or C3LobbySeatKind.Spectator))
                throw new ArgumentOutOfRangeException(nameof(player));
            if (team is < 0 or > MaximumTeam) throw new ArgumentOutOfRangeException(nameof(team));
            if (color is < 0 or >= C3LobbyState.Colours) throw new ArgumentOutOfRangeException(nameof(color));
            Kind = kind;
            Bot = bot;
            Player = player;
            Nation = nation;
            Team = team;
            Color = color;
            Order = order >= 0 ? order : throw new ArgumentOutOfRangeException(nameof(order));
            NameKey = nameKey;
        }

        public C3LobbySeatKind Kind { get; }

        // An AI seat's bot type id, one of the room's bot types.
        public string? Bot { get; }

        // The lobby player in this seat; -1 when empty.
        public int Player { get; }

        // Null: random, drawn at start.
        public C3Nation? Nation { get; }
        public int Team { get; }
        public int Color { get; }

        // When the seat's player sat down or its AI was set, in the room's
        // sequence; 0 while it holds neither. The table lists occupied seats
        // in this order.
        public int Order { get; }

        // An AI seat's player name (C3RosterCountry.NameKey); the host names
        // every AI seat (C3LobbyState).
        public string? NameKey { get; }
        public bool HasPlayer => Player >= 0;
        public bool Occupied => HasPlayer || Kind == C3LobbySeatKind.Ai;

        // A country of the match: an AI, or a player in an Open seat.
        public bool Plays => Kind == C3LobbySeatKind.Ai || Kind == C3LobbySeatKind.Open && HasPlayer;
        public bool Spectates => Kind == C3LobbySeatKind.Spectator && HasPlayer;

        // An AI seat keeps its name through a change of bot type.
        public C3LobbySeat With(C3LobbySeatKind kind, string? bot = null) =>
            new(kind, bot, Player, Nation, Team, Color, Order, bot != null ? NameKey : null);

        public C3LobbySeat WithPlayer(int player) => new(Kind, Bot, player, Nation, Team, Color, Order, NameKey);
        public C3LobbySeat WithNation(C3Nation? nation) => new(Kind, Bot, Player, nation, Team, Color, Order, NameKey);

        public C3LobbySeat WithDetails(C3Nation? nation, int team, int color) =>
            new(Kind, Bot, Player, nation, team, color, Order, NameKey);

        public C3LobbySeat WithOrder(int order) => new(Kind, Bot, Player, Nation, Team, Color, order, NameKey);
        public C3LobbySeat WithNameKey(string? key) => new(Kind, Bot, Player, Nation, Team, Color, Order, key);

        public bool Equals(C3LobbySeat other) => Kind == other.Kind && Bot == other.Bot && Player == other.Player &&
            Nation == other.Nation && Team == other.Team && Color == other.Color && Order == other.Order &&
            NameKey == other.NameKey;
        public override bool Equals(object? obj) => obj is C3LobbySeat other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Kind, Bot, Player, Nation, Team, Color, Order, NameKey);
    }

    public enum C3LobbyRosterKind : byte { Human, Bot, Open, Closed, Spectator }

    // A seat as the online room browser lists it: what the table shows of
    // it, by name only.
    public readonly struct C3LobbyRosterSeat
    {
        public C3LobbyRosterSeat(C3LobbyRosterKind kind, string? nickname, string? bot, string? difficulty,
            string? country, int color, int team, bool ready, string? countryName = null, string? colorRgb = null)
        {
            CountryName = countryName;
            ColorRgb = colorRgb;
            Kind = kind;
            Nickname = nickname;
            Bot = bot;
            Difficulty = difficulty;
            Country = country;
            Color = color;
            Team = team;
            Ready = ready;
        }

        public C3LobbyRosterKind Kind { get; }
        // A seated player's name; null for an empty seat or under Hide names.
        public string? Nickname { get; }
        // An AI seat's bot type id split at its slash: the package, then the
        // difficulty it plays at.
        public string? Bot { get; }
        public string? Difficulty { get; }
        // Null while random.
        public string? Country { get; }
        // The nation and the colour as the coordinator names them (C3SeatLabels).
        public string? CountryName { get; }
        public string? ColorRgb { get; }
        public int Color { get; }
        public int Team { get; }
        public bool Ready { get; }

        public static C3LobbyRosterSeat Of(C3LobbySeat seat, C3LobbyPlayer? player, bool hideNames,
            C3Runtime.C3GameInstallation? install = null)
        {
            C3LobbyRosterKind kind = seat.Kind switch
            {
                C3LobbySeatKind.Ai => C3LobbyRosterKind.Bot,
                C3LobbySeatKind.Closed => C3LobbyRosterKind.Closed,
                C3LobbySeatKind.Spectator => C3LobbyRosterKind.Spectator,
                _ => player.HasValue ? C3LobbyRosterKind.Human : C3LobbyRosterKind.Open
            };
            string? bot = seat.Bot, difficulty = null;
            int slash = bot?.IndexOf('/') ?? -1;
            if (slash > 0)
            {
                difficulty = bot![(slash + 1)..];
                bot = bot[..slash];
            }

            return new C3LobbyRosterSeat(kind, hideNames ? null : player?.Name, bot, difficulty, seat.Nation?.Id,
                seat.Color, seat.Team, player?.Ready ?? false, C3SeatLabels.NationName(install, seat.Nation?.Id),
                C3SeatLabels.ColorRgb(install, seat.Color));
        }
    }

    public enum C3LobbyDownload : byte
    {
        None,
        Map,
        Save,
        Addon
    }

    public readonly struct C3LobbyPlayer : IEquatable<C3LobbyPlayer>
    {
        public C3LobbyPlayer(int id, string name, bool isHost, bool ready, int seat, bool fullyReady = false,
            C3LobbyDownload download = C3LobbyDownload.None, int downloadPercent = 0)
        {
            if (id is < 0 or >= C3LobbyState.MaximumPlayers) throw new ArgumentOutOfRangeException(nameof(id));
            if (seat is < 0 or >= C3LobbyState.MaximumPlayers) throw new ArgumentOutOfRangeException(nameof(seat));
            Id = id;
            Name = name;
            IsHost = isHost;
            Ready = ready;
            FullyReady = ready && fullyReady;
            Seat = seat;
            Download = download;
            DownloadPercent = download == C3LobbyDownload.None ? 0 : Math.Clamp(downloadPercent, 0, 100);
        }

        public int Id { get; }
        public string Name { get; }

        // The room's host, or a hosted room's controller: it changes the
        // room and starts it.
        public bool IsHost { get; }

        // The host is always ready.
        public bool Ready { get; }
        // Ready whatever the host sets: a setting change keeps it.
        public bool FullyReady { get; }

        // Every player has a seat; its kind says whether the player plays.
        public int Seat { get; }

        // What the player still downloads for the room, and how far.
        public C3LobbyDownload Download { get; }
        public int DownloadPercent { get; }

        public C3LobbyPlayer WithDownload(C3LobbyDownload download, int percent) =>
            new(Id, Name, IsHost, Ready, Seat, FullyReady, download, percent);

        public bool Equals(C3LobbyPlayer other) => Id == other.Id && Name == other.Name && IsHost == other.IsHost &&
            Ready == other.Ready && FullyReady == other.FullyReady && Seat == other.Seat &&
            Download == other.Download && DownloadPercent == other.DownloadPercent;
        public override bool Equals(object? obj) => obj is C3LobbyPlayer other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Id, Name, IsHost, Ready, Seat);
    }

    // How a room's addon stands: Required is always on (a hosted room's
    // policy, or the room's save needs it), On and Off are an optional
    // addon its controller turns, On also a host's own pick.
    public enum C3RoomAddonState : byte { Required, On, Off }

    // One of the room's addons as its server holds it:
    // every end of the match holds a common one that is on in the same
    // version; a bot addon only names the bot types the seats are offered;
    // a host one (generator-only) feeds the server's maps alone.
    public readonly struct C3RoomAddon : IEquatable<C3RoomAddon>
    {
        // What a holder of the room's addons is ready with (Held).
        public const int HeldBytes = 32;

        public C3RoomAddon(string id, string version, C3RoomAddonState state = C3RoomAddonState.On, bool bot = false,
            bool host = false)
        {
            Id = id;
            Version = version;
            State = state;
            Bot = bot;
            Host = host;
        }

        public string Id { get; }
        public string Version { get; }
        public C3RoomAddonState State { get; }
        public bool Bot { get; }
        // The server's alone, as a bot addon is: never compared or sent.
        public bool Host { get; }

        // Every end of the match holds it in the server's version.
        public bool Compared => !Bot && !Host && State != C3RoomAddonState.Off;

        // The common addons a match of these rules loads, or on this save
        // the ones it recorded, as this installation holds them (none without its registry);
        // one it does not hold as a common addon has no version.
        public static IReadOnlyList<C3RoomAddon> Of(C3MatchRules rules, C3Runtime.C3AddonRegistry? registry,
            C3SavedGame? save = null)
        {
            IReadOnlyList<string> ids = save?.Addons ?? rules.Addons;
            var addons = new List<C3RoomAddon>();
            foreach (string id in ids)
                addons.Add(registry?.Find(id) is { Refused: null, Manifest: { Common: true } } addon
                    ? new C3RoomAddon(id, addon.Manifest.Version)
                    : new C3RoomAddon(id, string.Empty));
            return addons;
        }

        // What a holder of exactly these addons is ready with, or null
        // when this installation holds another version of one.
        public static byte[]? Held(IReadOnlyList<C3RoomAddon> room, C3Runtime.C3AddonRegistry registry)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            using var content = new System.IO.MemoryStream();
            foreach (C3RoomAddon addon in room)
            {
                if (!addon.Compared) continue;
                if (registry.Find(addon.Id) is not { Refused: null, Manifest: { Common: true } } held ||
                    held.Manifest.Version != addon.Version) return null;
                byte[] name = System.Text.Encoding.UTF8.GetBytes(addon.Id + "\n" + addon.Version + "\n");
                content.Write(name, 0, name.Length);
            }
            return sha.ComputeHash(content.ToArray());
        }

        // The first of these addons this installation does not hold as the room's server does, or null.
        public static C3RoomAddon? Differing(IReadOnlyList<C3RoomAddon> room, C3Runtime.C3AddonRegistry registry)
        {
            for (int count = 1; count <= room.Count; count++)
                if (Held(room.Take(count).ToArray(), registry) == null) return room[count - 1];
            return null;
        }

        public bool Equals(C3RoomAddon other) => Id == other.Id && Version == other.Version && State == other.State &&
            Bot == other.Bot && Host == other.Host;
        public override bool Equals(object? obj) => obj is C3RoomAddon other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Id, Version, State, Bot, Host);
    }

    // A hosted room's addons as its server's configuration names them: the required ones always on, the optional ones
    // its controller turns on and off, the default ones of those on at first.
    public sealed class C3RoomAddonPolicy
    {
        public C3RoomAddonPolicy(IReadOnlyList<string> required, IReadOnlyList<string> optional,
            IReadOnlyList<string> defaults)
        {
            Required = required;
            Optional = optional;
            Default = defaults;
        }

        public IReadOnlyList<string> Required { get; }
        public IReadOnlyList<string> Optional { get; }
        public IReadOnlyList<string> Default { get; }

        // What a policy names: an addon every end holds, one that plays
        // bots, or a generator-only one, which feeds the room's maps alone.
        public static bool RoomAddon(C3Runtime.C3Addon addon) => !addon.Manifest.Core &&
            (addon.Manifest.Common || addon.Manifest.Bots != null || addon.Manifest.GeneratorOnly);

        // The server's policy, read once at its start. With no policy key
        // set, the addons its settings turn on are required. With no optional
        // ones named, every room addon the build bundles is optional but the
        // required and hidden ones and the adapters, which go with their
        // Workshop item, so a release room offers them unlisted.
        // An id it holds no addon of that loads is skipped with a warning, so
        // one configuration serves older builds that lack an addon. One named
        // twice, one that is no room addon, or a default that is not optional
        // is a configuration error.
        public static C3RoomAddonPolicy Read(C3Runtime.C3ServerConfig config, C3Runtime.C3AddonRegistry registry,
            in C3Runtime.C3SettingsValues settings)
        {
            bool Holds(string id, string key)
            {
                if (registry.Find(id) is { Refused: null }) return true;
                UnityEngine.Debug.LogWarning(
                    $"C3 room: {key} names '{id}', which this server holds no loading addon of; the room starts without it.");
                return false;
            }

            foreach (string id in config.HiddenAddons) Holds(id, "hiddenAddons");
            string[] required = config.RequiredAddons.Count == 0 && config.OptionalAddons.Count == 0 &&
                                config.DefaultAddons.Count == 0
                ? registry.Enabled(settings).Where(RoomAddon).Select(addon => addon.Id).ToArray()
                : config.RequiredAddons.Where(id => Holds(id, "requiredAddons")).ToArray();
            string[] optional = config.OptionalAddons.Count != 0
                ? config.OptionalAddons.Where(id => Holds(id, "optionalAddons")).ToArray()
                : registry.Addons.Where(addon => addon.Source == C3Runtime.C3AddonSource.BuiltIn && addon.Refused == null &&
                                                 RoomAddon(addon) && addon.Manifest.Adapts == null &&
                                                 !required.Contains(addon.Id) &&
                                                 !config.HiddenAddons.Contains(addon.Id))
                    .Select(addon => addon.Id).Distinct().ToArray();
            var named = new HashSet<string>();
            foreach ((string argument, List<string> ids) in new[]
                         { ("-c3-required-addon", config.RequiredAddons), ("-c3-optional-addon", config.OptionalAddons) })
                foreach (string id in ids)
                {
                    if (!named.Add(id))
                        throw new C3Runtime.C3CommandLineException(argument, $"The addon policy names '{id}' twice.");
                    if (registry.Find(id) is { Refused: null } addon && !RoomAddon(addon))
                        throw new C3Runtime.C3CommandLineException(argument,
                            $"'{id}' is no common, bot or generator-only addon.");
                }

            var defaults = new List<string>();
            foreach (string id in config.DefaultAddons.Distinct())
            {
                if (!Holds(id, "defaultAddons")) continue;
                if (!optional.Contains(id))
                    throw new C3Runtime.C3CommandLineException("-c3-default-addon",
                        $"The default addon '{id}' is not one of optionalAddons.");
                defaults.Add(id);
            }

            return new C3RoomAddonPolicy(required, optional, defaults.ToArray());
        }

        // The server's settings with the required addons and these optional
        // ones on, and every other room addon off: what the room plays with.
        // A bot addon it does not name stays as the settings have it, on
        // until turned off, so its types are offered as a player's host offers them.
        public C3Runtime.C3SettingsValues Settings(C3Runtime.C3AddonRegistry registry, C3Runtime.C3SettingsValues settings,
            IReadOnlyCollection<string> optionalOn)
        {
            foreach (C3Runtime.C3Addon addon in registry.Addons)
                if (RoomAddon(addon) && (addon.Manifest.Common || addon.Manifest.GeneratorOnly ||
                                         Required.Contains(addon.Id) || Optional.Contains(addon.Id)))
                    settings.SetAddon(addon.Id, Required.Contains(addon.Id) || optionalOn.Contains(addon.Id),
                        registry.EnabledByDefault(addon));
            return settings;
        }
    }

    // An immutable copy of the room: what the host broadcasts and a joiner renders.
    public sealed class C3LobbySnapshot
    {
        public C3LobbySnapshot(string gameName, C3LobbyMap map, C3MatchRules rules, IReadOnlyList<C3LobbySeat> seats,
            IReadOnlyList<C3LobbyPlayer> players, IReadOnlyList<C3BotType> botTypes, IReadOnlyList<int>? assignments = null,
            C3SavedGame? save = null, IReadOnlyList<C3BotType>? missingBotTypes = null, bool savePending = false,
            C3RoomOptions? options = null, IReadOnlyList<C3RoomAddon>? addons = null, bool mapFailed = false,
            C3Runtime.C3AddonSharing addonSharing = C3Runtime.C3AddonSharing.On, uint previewRevision = 0)
        {
            MapFailed = mapFailed;
            PreviewRevision = previewRevision;
            AddonSharing = addonSharing;
            Options = options ?? C3RoomOptions.Build(C3MatchPresets.None, map, continuing: save != null);
            Addons = addons ?? C3RoomAddon.Of(rules, null, save);
            SavePending = savePending;
            MissingBotTypes = missingBotTypes ?? Array.Empty<C3BotType>();
            GameName = gameName;
            Map = map;
            Rules = rules;
            Seats = seats;
            Players = players;
            BotTypes = botTypes;
            Assignments = assignments ?? Array.Empty<int>();
            Save = save;
        }

        // The save the room continues, or null for a generated map. Seat k
        // below its country count plays saved country k; the seats after
        // them only spectate.
        public C3SavedGame? Save { get; }

        // A hosted room's server is receiving or reading its controller's pick.
        public bool SavePending { get; }

        // The room's server could not generate the room's map.
        public bool MapFailed { get; }
        // Local to the host or joiner. A joiner advances it when it receives options.
        internal uint PreviewRevision { get; set; }

        public string GameName { get; }
        public C3LobbyMap Map { get; }
        public C3MatchRules Rules { get; }
        // What the map and rules may be; the room's settings panels show it.
        public C3RoomOptions Options { get; }
        // The room's common addons as its server holds them.
        public IReadOnlyList<C3RoomAddon> Addons { get; }
        // Whether the room's server sends a joiner one it lacks.
        public C3Runtime.C3AddonSharing AddonSharing { get; }
        public IReadOnlyList<C3LobbySeat> Seats { get; }
        public IReadOnlyList<C3LobbyPlayer> Players { get; }

        // What the room's server offers for AI seats; clients show these.
        public IReadOnlyList<C3BotType> BotTypes { get; }
        // The types of AI seats the server does not offer: kept from a save
        // or the previous host, they stand idle in the match.
        public IReadOnlyList<C3BotType> MissingBotTypes { get; }

        public C3BotType? BotType(string id) => C3BotTypes.Find(BotTypes, id) ?? C3BotTypes.Find(MissingBotTypes, id);
        public IReadOnlyList<int> Assignments { get; }

        // The country a seat sees a save's preview as: its saved country's
        // slot when it plays one, else 0, a spectator's. A save nobody played
        // yet shows whole to every seat, as a map preview does.
        public uint SaveSlot(int seat) =>
            Save is { Unplayed: false } save && seat < save.Countries.Count && Seats[seat].Plays
                ? save.Countries[seat].Slot.Value
                : 0;

        public C3LobbyPlayer? Player(int id)
        {
            foreach (C3LobbyPlayer player in Players)
                if (player.Id == id) return player;
            return null;
        }

        // The host, or a hosted room's controller; null in a hosted room
        // nobody controls.
        public C3LobbyPlayer? Host
        {
            get
            {
                foreach (C3LobbyPlayer player in Players)
                    if (player.IsHost) return player;
                return null;
            }
        }

        public string HostName => Host?.Name ?? string.Empty;

        // Why these playing teams cannot start a match: it needs two players
        // on at least two sides. Team 0 is no team, a side of its own.
        public static C3LobbyStartBlock RosterBlock(IEnumerable<int> teams)
        {
            int players = 0;
            int loners = 0;
            var shared = new HashSet<int>();
            foreach (int team in teams)
            {
                players++;
                if (team == 0) loners++;
                else shared.Add(team);
            }
            if (players < 2) return C3LobbyStartBlock.TooFewPlayers;
            return loners + shared.Count < 2 ? C3LobbyStartBlock.OneTeam : C3LobbyStartBlock.None;
        }

        // Why the host cannot start yet; the host is always ready.
        public C3LobbyStartBlock StartBlock
        {
            get
            {
                if (SavePending) return C3LobbyStartBlock.SavePending;
                foreach (C3RoomAddon addon in Addons)
                    if (addon.Version.Length == 0) return C3LobbyStartBlock.MissingAddon;
                var teams = new List<int>();
                foreach (C3LobbySeat seat in Seats) if (seat.Plays) teams.Add(seat.Team);
                // A save's countries nobody takes are played by the AI.
                if (Save == null && RosterBlock(teams) is var roster && roster != C3LobbyStartBlock.None) return roster;
                if (Save == null && MapFailed) return C3LobbyStartBlock.MapFailed;
                if (Save == null && Map.Parameters(Math.Max(1, C3SpawnAssignment.Starts(teams, Map.StartPositions))).Players <
                    C3SpawnAssignment.Least(teams, Map.StartPositions))
                    return C3LobbyStartBlock.TooFewPoints;
                foreach (C3LobbyPlayer player in Players)
                    // Spectators only wait for their automatic save receipt.
                    if (!player.Ready && Seats[player.Seat].Plays) return C3LobbyStartBlock.NotReady;
                return C3LobbyStartBlock.None;
            }
        }

        // The colour after (forward) or before the seat's own that no other
        // playing seat has, wrapping around, as the original checks a doubled
        // colour. The seat's own when none is free.
        public int NextColour(int seat, bool forward) => NextColour(Seats, seat, forward);

        public bool ColourTaken(int seat, int colour) => ColourTaken(Seats, seat, colour);

        // The same room with one seat changed: a client shows its own request
        // until the server's room state answers it. map and rules: the ones the
        // client shows, which may hold its own changes still on their way.
        public C3LobbySnapshot WithSeat(int index, C3LobbySeat seat, C3LobbyMap? map = null, C3MatchRules? rules = null)
        {
            var seats = new C3LobbySeat[Seats.Count];
            for (int each = 0; each < seats.Length; each++) seats[each] = each == index ? seat : Seats[each];
            return new C3LobbySnapshot(GameName, map ?? Map, rules ?? Rules, seats, Players, BotTypes, Assignments, Save,
                MissingBotTypes, SavePending, Options, Addons, MapFailed, AddonSharing, PreviewRevision);
        }

        internal static int NextColour(IReadOnlyList<C3LobbySeat> seats, int seat, bool forward)
        {
            int colour = seats[seat].Color;
            for (int step = 1; step < C3LobbyState.Colours; step++)
            {
                int candidate = ((forward ? colour + step : colour - step) % C3LobbyState.Colours +
                    C3LobbyState.Colours) % C3LobbyState.Colours;
                if (!ColourTaken(seats, seat, candidate)) return candidate;
            }

            return colour;
        }

        internal static bool ColourTaken(IReadOnlyList<C3LobbySeat> seats, int seat, int colour)
        {
            for (int other = 0; other < seats.Count; other++)
                if (other != seat && seats[other].Plays && seats[other].Color == colour) return true;
            return false;
        }

        // The seats the room table shows, in row order: players and AIs in
        // the order they sat down or were set, then empty Open seats, then one
        // Closed seat while any is closed: the last row, whose kind select
        // shows Closed and opens it. Other Closed seats are not shown.
        // Presentation only: the state keeps every seat under its index, so
        // slots stay stable on the wire.
        public IReadOnlyList<int> ShownSeats
        {
            get
            {
                var occupied = new List<int>();
                var open = new List<int>();
                int closed = -1;
                for (int index = 0; index < Seats.Count; index++)
                {
                    if (Seats[index].Occupied) occupied.Add(index);
                    else if (Seats[index].Kind == C3LobbySeatKind.Open) open.Add(index);
                    else if (closed < 0) closed = index;
                }

                occupied.Sort((left, right) => Seats[left].Order.CompareTo(Seats[right].Order));
                occupied.AddRange(open);
                if (closed >= 0) occupied.Add(closed);
                return occupied;
            }
        }
    }

    // What Start hands out: the setup or the continued save, the finalized
    // roster, and each lobby player's credential for its own Start message
    // only.
    public sealed class C3LobbyStart
    {
        public C3LobbyStart(C3MatchSetup setup, C3MatchRoster roster, IReadOnlyDictionary<int, C3JoinCredential> credentials)
        {
            Setup = setup;
            Rules = setup.Rules;
            Roster = roster;
            Credentials = credentials;
        }

        // rules: the save's checkpoint rules as the host changed them
        // (C3MatchRules.Continued).
        public C3LobbyStart(C3SavedGame save, C3MatchRules rules, C3MatchRoster roster,
            IReadOnlyDictionary<int, C3JoinCredential> credentials)
        {
            Save = save;
            Rules = rules;
            Roster = roster;
            Credentials = credentials;
        }

        // Exactly one of Setup and Save.
        public C3MatchSetup? Setup { get; }
        public C3SavedGame? Save { get; }
        public C3MatchRules Rules { get; }
        public C3MatchRoster Roster { get; }
        public IReadOnlyDictionary<int, C3JoinCredential> Credentials { get; }
    }
}
