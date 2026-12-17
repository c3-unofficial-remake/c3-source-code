// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;

namespace C3World
{
    // A kind of bot a server offers for AI countries. The id names its
    // package and type ("<package>/<type>"); clients show the localized key
    // when they have it, else the name the server sent. Rosters, saves and
    // replays carry all three, so a file opens without that bot installed.
    // The addon's name goes with an offered type and a match's roster over
    // the wire, for the seat selects and player lists to name the bot.
    public sealed class C3BotType : IEquatable<C3BotType>
    {
        public const int MaximumIdBytes = 64;
        public const int MaximumNameBytes = 64;
        public const int MaximumKeyBytes = 64;

        public C3BotType(string id, string name, string? key = null, string? addon = null, bool isDefault = false, int? missionDifficulty = null)
        {
            if (!IsValidId(id)) throw new ArgumentException($"The bot type id '{id}' is not <package>/<type>.", nameof(id));
            if (string.IsNullOrWhiteSpace(name) || System.Text.Encoding.UTF8.GetByteCount(name) > MaximumNameBytes)
                throw new ArgumentException("A bot type needs a short name.", nameof(name));
            if (key != null && (key.Length == 0 || System.Text.Encoding.UTF8.GetByteCount(key) > MaximumKeyBytes))
                throw new ArgumentException("The bot type's localization key is invalid.", nameof(key));
            if (addon != null && (string.IsNullOrWhiteSpace(addon) || System.Text.Encoding.UTF8.GetByteCount(addon) > MaximumNameBytes))
                throw new ArgumentException("A bot addon needs a short name.", nameof(addon));
            Id = id;
            Name = name;
            Key = key;
            Addon = addon;
            IsDefault = isDefault;
            MissionDifficulty = missionDifficulty;
        }

        public string Id { get; }
        public string Name { get; }
        public string? Key { get; }
        // The name of the addon playing it, as its manifest gives it; null
        // for a built-in type, Idle too, and a type no offered one names
        // (C3MatchRoster.WithBotAddons). Shown only, so not part of equality.
        public string? Addon { get; }
        // Whether its addon's manifest marks it the type a new AI seat
        // takes (C3BotTypes.Default). This machine's own: never sent.
        public bool IsDefault { get; }
        // The campaign mission difficulty (0..4) it plays a mission's AI
        // countries at, if any. This machine's own: never sent.
        public int? MissionDifficulty { get; }

        // Lowercase ASCII words: ids are compared and stored verbatim.
        public static bool IsValidId(string? id)
        {
            if (id == null || id.Length > MaximumIdBytes) return false;
            int slash = id.IndexOf('/');
            if (slash <= 0 || slash == id.Length - 1 || id.IndexOf('/', slash + 1) >= 0) return false;
            foreach (char character in id)
            {
                if (character is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_' or '.' or '/'))
                    return false;
            }

            return true;
        }

        public bool Equals(C3BotType? other) =>
            other is not null && Id == other.Id && Name == other.Name && Key == other.Key;
        public override bool Equals(object? obj) => obj is C3BotType other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Id, Name, Key);
        public override string ToString() => Id;
    }

    public static class C3BotTypes
    {
        // Built in and always offered: an AI country no bot plays. It owns
        // its start and stands idle.
        public static C3BotType Idle { get; } = new("builtin/idle", "Idle", "ui.bot.idle");

        public static C3BotType? Find(IReadOnlyList<C3BotType> types, string id)
        {
            foreach (C3BotType type in types)
                if (type.Id == id) return type;
            return null;
        }

        // The type a new AI seat takes: the first marked default, else the first.
        public static C3BotType Default(IReadOnlyList<C3BotType> types)
        {
            foreach (C3BotType type in types)
                if (type.IsDefault) return type;
            return types[0];
        }
    }

    // A country's bot type on the wire; an empty id is a country players
    // control.
    internal static class C3BotTypeCodec
    {
        public static void Marshal(C3BotType? bot, ref C3WireWriter writer)
        {
            writer.WriteString(bot?.Id ?? string.Empty);
            if (bot == null) return;
            writer.WriteString(bot.Name);
            writer.WriteString(bot.Key ?? string.Empty);
            writer.WriteString(bot.Addon ?? string.Empty);
        }

        public static C3BotType? Unmarshal(ref C3WireReader reader)
        {
            string id = reader.ReadString(C3BotType.MaximumIdBytes);
            if (id.Length == 0) return null;
            string name = reader.ReadString(C3BotType.MaximumNameBytes);
            string key = reader.ReadString(C3BotType.MaximumKeyBytes);
            string addon = reader.ReadString(C3BotType.MaximumNameBytes);
            try
            {
                return new C3BotType(id, name, key.Length == 0 ? null : key, addon.Length == 0 ? null : addon);
            }
            catch (ArgumentException exception)
            {
                throw new C3WireFormatException($"The bot type is invalid: {exception.Message}");
            }
        }
    }
}
