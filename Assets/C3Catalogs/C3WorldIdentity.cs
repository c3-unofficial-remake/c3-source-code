// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;

namespace C3World
{
    public readonly struct DefinitionKey : IEquatable<DefinitionKey>
    {
        private readonly string? value;

        public DefinitionKey(string? value)
        {
            this.value = C3NamedKey.Validate(value, nameof(value));
        }

        public bool IsValid => value != null;
        public string Value => value ?? string.Empty;

        public bool Equals(DefinitionKey other) =>
            string.Equals(value, other.value, StringComparison.Ordinal);

        public override bool Equals(object? obj) =>
            obj is DefinitionKey other && Equals(other);

        public override int GetHashCode() =>
            value == null ? 0 : StringComparer.Ordinal.GetHashCode(value);

        public override string ToString() => Value;

        public static bool operator ==(DefinitionKey left, DefinitionKey right) =>
            left.Equals(right);

        public static bool operator !=(DefinitionKey left, DefinitionKey right) =>
            !left.Equals(right);
    }

    public readonly struct ContentKey : IEquatable<ContentKey>
    {
        private readonly string? value;

        public ContentKey(string? value)
        {
            this.value = C3NamedKey.Validate(value, nameof(value));
        }

        public bool IsValid => value != null;
        public string Value => value ?? string.Empty;

        public bool Equals(ContentKey other) =>
            string.Equals(value, other.value, StringComparison.Ordinal);

        public override bool Equals(object? obj) =>
            obj is ContentKey other && Equals(other);

        public override int GetHashCode() =>
            value == null ? 0 : StringComparer.Ordinal.GetHashCode(value);

        public override string ToString() => Value;

        public static bool operator ==(ContentKey left, ContentKey right) =>
            left.Equals(right);

        public static bool operator !=(ContentKey left, ContentKey right) =>
            !left.Equals(right);
    }

    public readonly struct DefinitionId : IEquatable<DefinitionId>
    {
        public DefinitionId(uint value)
        {
            if (value == 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    "Definition IDs are one-based.");
            }

            Value = value;
        }

        public uint Value { get; }
        public bool IsValid => Value != 0;
        public bool Equals(DefinitionId other) => Value == other.Value;
        public override bool Equals(object? obj) =>
            obj is DefinitionId other && Equals(other);
        public override int GetHashCode() => Value.GetHashCode();
        public override string ToString() => Value.ToString();
        public static bool operator ==(DefinitionId left, DefinitionId right) =>
            left.Equals(right);
        public static bool operator !=(DefinitionId left, DefinitionId right) =>
            !left.Equals(right);
    }

    public readonly struct ContentId : IEquatable<ContentId>
    {
        public ContentId(uint value)
        {
            if (value == 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    "Content IDs are one-based.");
            }

            Value = value;
        }

        public uint Value { get; }
        public bool IsValid => Value != 0;
        public bool Equals(ContentId other) => Value == other.Value;
        public override bool Equals(object? obj) =>
            obj is ContentId other && Equals(other);
        public override int GetHashCode() => Value.GetHashCode();
        public override string ToString() => Value.ToString();
        public static bool operator ==(ContentId left, ContentId right) =>
            left.Equals(right);
        public static bool operator !=(ContentId left, ContentId right) =>
            !left.Equals(right);
    }

    public readonly struct WorldEntityId : IEquatable<WorldEntityId>
    {
        public const ulong MaximumValue = (1UL << 63) - 1;

        public WorldEntityId(ulong value)
        {
            if (value == 0 || value > MaximumValue)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    $"World entity IDs are in the range 1..{MaximumValue}.");
            }

            Value = value;
        }

        public ulong Value { get; }
        public bool IsValid => Value != 0;
        public bool Equals(WorldEntityId other) => Value == other.Value;
        public override bool Equals(object? obj) =>
            obj is WorldEntityId other && Equals(other);
        public override int GetHashCode() => Value.GetHashCode();
        public override string ToString() => Value.ToString();
        public static bool operator ==(
            WorldEntityId left,
            WorldEntityId right) => left.Equals(right);
        public static bool operator !=(
            WorldEntityId left,
            WorldEntityId right) => !left.Equals(right);
    }

    public readonly struct PlayerSlotId : IEquatable<PlayerSlotId>
    {
        public PlayerSlotId(uint value)
        {
            if (value == 0)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    "Player slot IDs are one-based.");
            }

            Value = value;
        }

        public uint Value { get; }
        public bool IsValid => Value != 0;
        public bool Equals(PlayerSlotId other) => Value == other.Value;
        public override bool Equals(object? obj) =>
            obj is PlayerSlotId other && Equals(other);
        public override int GetHashCode() => Value.GetHashCode();
        public override string ToString() => Value.ToString();
        public static bool operator ==(PlayerSlotId left, PlayerSlotId right) =>
            left.Equals(right);
        public static bool operator !=(PlayerSlotId left, PlayerSlotId right) =>
            !left.Equals(right);
    }

    public sealed class WorldEntityIdAllocator
    {
        private ulong nextValue;

        public WorldEntityIdAllocator(WorldEntityId nextEntityId)
        {
            if (!nextEntityId.IsValid)
            {
                throw new ArgumentException(
                    "The next entity ID is invalid.",
                    nameof(nextEntityId));
            }

            nextValue = nextEntityId.Value;
        }

        public WorldEntityId Next => new(nextValue);

        public WorldEntityId Allocate()
        {
            if (nextValue == WorldEntityId.MaximumValue)
            {
                throw new InvalidOperationException(
                    "The world entity ID space is exhausted.");
            }

            WorldEntityId allocated = new(nextValue);
            nextValue++;
            return allocated;
        }
    }

    public readonly struct MatchId : IEquatable<MatchId>
    {
        public MatchId(Guid value)
        {
            if (value == Guid.Empty)
            {
                throw new ArgumentException(
                    "A match ID cannot be empty.",
                    nameof(value));
            }

            Value = value;
        }

        public Guid Value { get; }
        public bool IsValid => Value != Guid.Empty;
        public bool Equals(MatchId other) => Value.Equals(other.Value);
        public override bool Equals(object obj) =>
            obj is MatchId other && Equals(other);
        public override int GetHashCode() => Value.GetHashCode();
        public override string ToString() => Value.ToString("N");
        public static bool operator ==(MatchId left, MatchId right) =>
            left.Equals(right);
        public static bool operator !=(MatchId left, MatchId right) =>
            !left.Equals(right);
    }

    public readonly struct WorldSessionId : IEquatable<WorldSessionId>
    {
        public WorldSessionId(Guid value)
        {
            if (value == Guid.Empty)
            {
                throw new ArgumentException(
                    "A world session ID cannot be empty.",
                    nameof(value));
            }

            Value = value;
        }

        public Guid Value { get; }
        public bool IsValid => Value != Guid.Empty;
        public bool Equals(WorldSessionId other) => Value.Equals(other.Value);
        public override bool Equals(object obj) =>
            obj is WorldSessionId other && Equals(other);
        public override int GetHashCode() => Value.GetHashCode();
        public override string ToString() => Value.ToString("N");
        public static bool operator ==(
            WorldSessionId left,
            WorldSessionId right) => left.Equals(right);
        public static bool operator !=(
            WorldSessionId left,
            WorldSessionId right) => !left.Equals(right);
    }

    internal static class C3NamedKey
    {
        public static string Validate(string? value, string parameterName)
        {
            if (string.IsNullOrWhiteSpace(value) ||
                !string.Equals(value, value.Trim(), StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    "A named key must be nonempty and have no surrounding whitespace.",
                    parameterName);
            }

            int namespaceSeparator = value.IndexOf(':');
            if (namespaceSeparator <= 0 || namespaceSeparator == value.Length - 1)
            {
                throw new ArgumentException(
                    "A named key must use the 'namespace:name' form.",
                    parameterName);
            }

            return value;
        }
    }
}
