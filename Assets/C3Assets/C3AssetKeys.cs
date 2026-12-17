// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;

namespace C3Assets
{
    // The key the asset stage gives an asset of the original: its path as
    // files spell it, normalized. C# compares and looks keys up; only
    // C3AssetSet turns one into a file.
    public readonly struct C3AssetPath : IEquatable<C3AssetPath>
    {
        public C3AssetPath(string value) => Value = string.IsNullOrWhiteSpace(value) ? null : Normalize(value);

        public string? Value { get; }
        public bool IsValid => !string.IsNullOrEmpty(Value);

        public bool Equals(C3AssetPath other) => string.Equals(Value, other.Value, StringComparison.OrdinalIgnoreCase);

        public override bool Equals(object? obj) => obj is C3AssetPath other && Equals(other);

        public override int GetHashCode() => Value == null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(Value);

        public override string ToString() => Value ?? string.Empty;

        // Quotes, backslashes and a leading ./ go.
        private static string Normalize(string path)
        {
            string normalized = path.Trim();
            if (normalized.Length >= 2 &&
                (normalized[0] == '"' && normalized[^1] == '"' || normalized[0] == '\'' && normalized[^1] == '\''))
                normalized = normalized[1..^1];
            normalized = normalized.Replace('\\', '/');
            while (normalized.StartsWith("./", StringComparison.Ordinal)) normalized = normalized[2..];
            return normalized.Length != 0 ? normalized : throw new InvalidDataException("Asset key is empty");
        }
    }

    // A key of an asset of one kind, so a texture's is not passed for a model's.
    public readonly struct C3AssetRef<T> where T : struct
    {
        public C3AssetRef(C3AssetPath path) => Path = path;

        public C3AssetPath Path { get; }
        public bool IsValid => Path.IsValid;

        public override string ToString() => Path.ToString();
    }

    // A list the original writes as one value where it has one item.
    public readonly struct C3OneOrMany<T> where T : struct
    {
        public C3OneOrMany(IReadOnlyList<T> values) => Values = values;

        public IReadOnlyList<T> Values { get; }
    }
}
