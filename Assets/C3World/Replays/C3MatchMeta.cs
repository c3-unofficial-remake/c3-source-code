// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
namespace C3World
{
    [Serializable]
    internal sealed class C3MatchMeta
    {
        // The payloads the file holds, by name: presence only, since each
        // payload carries its own version.
        public string[] sections = Array.Empty<string>();
        // "map" on a playable map, set by the editor's save once it
        // validated (C3MapFiles); empty otherwise.
        public string kind = string.Empty;
        public string build = string.Empty;
        public string reportMatchId = string.Empty;
        // How many human players the roster seated: a save of more than one
        // does not continue outside a room that seats them all.
        public int humans;
        // Round-trip ("o") UTC time the match started.
        public string date = string.Empty;
        public string savedAt = string.Empty;
        public bool finished;
        public bool cheats;
        // A match played it: its saves keep their own sky and their
        // environment rules. A map, imported or of
        // ours, has none.
        public bool played;
        // The name Save Game gave the match, empty until then; the file
        // keeps its own name, which its server holds open.
        public string name = string.Empty;
        // A map's, as its author wrote them; empty otherwise.
        public string description = string.Empty;
        public string author = string.Empty;
        public C3MatchMap map = new();
        public C3MatchFilePlayer[] players = Array.Empty<C3MatchFilePlayer>();
        // Public setup argument/value pairs for a generated map, empty otherwise.
        public string[] setup = Array.Empty<string>();
        // A generated map's settings as its server named them
        // (C3MapLabels), empty otherwise.
        public string mapLabels = string.Empty;
        // The common addons the file needs: a map's
        // editing session's, a match's own.
        public C3MatchAddon[] addons = Array.Empty<C3MatchAddon>();
        // In-game seconds at the archive's end: a save's moment, a replay's
        // duration.
        public double gameSeconds;
        public int ticksPerSecond;
        // The preview images' entries, empty when the archive has none.
        public string screenshot = string.Empty;
        public string minimap = string.Empty;
        // The replay feed's version, from its layout table; -1 without a
        // feed or before a list read it.
        public int replayVersion = -1;
        // The tick the replay feed starts at: past 0 when the match was
        // continued from a file without its earlier replay; -1 without a
        // feed or before a list read it.
        public long replayStart = -1;
        // The container's schema version; -1 before a list read it.
        public long schemaVersion = -1;

        public static C3MatchMeta FromJson(byte[] json)
        {
            C3MatchMeta? meta;
            try
            {
                meta = JsonUtility.FromJson<C3MatchMeta>(Encoding.UTF8.GetString(json));
            }
            catch (ArgumentException exception)
            {
                throw new InvalidDataException("The archive's metadata is not valid JSON.", exception);
            }

            return meta ?? throw new InvalidDataException("The archive's metadata is empty.");
        }

        public byte[] ToJson() => Encoding.UTF8.GetBytes(JsonUtility.ToJson(this));

        public bool Has(string section) => Array.IndexOf(sections, section) >= 0;

        // The slots whose nation was drawn at Start while the match is
        // undecided: what shows the file outside a match says Random for
        // them, to every player. A setup this build
        // cannot read hides nothing.
        public HashSet<uint> HiddenNations()
        {
            if (setup.Length == 0 || players.Length != 0 &&
                Array.TrueForAll(players, player => player.result != C3PlayerResult.Playing)) return new HashSet<uint>();
            try
            {
                return C3MatchSetup.FromArguments(setup).RandomNationSlots();
            }
            catch (FormatException)
            {
                return new HashSet<uint>();
            }
        }

        // A month of match; anything longer is a hostile file.
        public const double MaximumGameSeconds = 30 * 24 * 3600;

        // Why a list cannot show this metadata as it is, or null.
        public string? Problem() =>
            !(gameSeconds is >= 0 and <= MaximumGameSeconds) ? $"The file declares {gameSeconds} game seconds." :
            ticksPerSecond is < 0 or > ushort.MaxValue ? $"The file declares {ticksPerSecond} ticks per second." :
            players.Length > C3ControlSet.MaximumSlot ? $"The file declares {players.Length} players." :
            null;

        public void AddSection(string name)
        {
            if (Has(name)) return;
            string[] added = new string[sections.Length + 1];
            sections.CopyTo(added, 0);
            added[^1] = name;
            sections = added;
        }

        public C3MatchMeta Clone() => FromJson(ToJson());
    }

    // A common addon as the file was written with it: a row of the addons table.
    [Serializable]
    internal sealed class C3MatchAddon
    {
        public string id = string.Empty;
        public string version = string.Empty;
    }

    [Serializable]
    internal sealed class C3MatchMap
    {
        public string name = string.Empty;
        public int width;
        public int height;
    }

    [Serializable]
    internal sealed class C3MatchFilePlayer
    {
        public int slot;
        public string name = string.Empty;
        public string country = string.Empty;
        public int color;
        public int team;
        // Playing until the player's match ends.
        public C3PlayerResult result;
        public int score;
        // Whether the file holds statistics for the player.
        public bool statistics;
        // A bot country's: name is the English text of its name key
        // (C3RosterCountry.NameKey), bot its bot type's name, botKey that
        // type's localization key and botAddon its addon's name
        // (C3BotType.Addon); all empty for a human's country.
        public string nameKey = string.Empty;
        public string bot = string.Empty;
        public string botKey = string.Empty;
        public string botAddon = string.Empty;
    }
}
