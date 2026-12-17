// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Linq;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Controls
{
    /// <summary>
    /// The layout spacing scale in px; mirrors <c>--c3-space-*</c> in
    /// C3Controls.uss. C# cannot read those: Unity only returns unitless
    /// custom properties, and USS lengths need the unit.
    /// </summary>
    public enum C3Space
    {
        None = 0,
        Hairline = 2,
        Tight = 4,
        Inset = 8,
        Gap = 12,
        Block = 16,
        Panel = 20,
        Section = 32,
        Screen = 40
    }

    /// <summary>Layout sizes in px; mirror <c>--c3-size-*</c> in C3Controls.uss.</summary>
    public static class C3Size
    {
        public const float Line = 20;
        public const float Row = 24;
        public const float Header = 32;
    }

    /// <summary>
    /// Padding on the spacing scale. In UXML it is written like CSS: one to
    /// four names, top, right, bottom, left (<c>padding="Block Gap"</c>).
    /// Not readonly: UXML attribute values go through Unity serialization,
    /// which skips readonly fields.
    /// </summary>
    [Serializable]
    public struct C3Insets : IEquatable<C3Insets>
    {
        [SerializeField] private C3Space top, right, bottom, left;

        public readonly C3Space Top => top;
        public readonly C3Space Right => right;
        public readonly C3Space Bottom => bottom;
        public readonly C3Space Left => left;

        public C3Insets(C3Space all) : this(all, all, all, all) { }

        public C3Insets(C3Space vertical, C3Space horizontal) : this(vertical, horizontal, vertical, horizontal) { }

        public C3Insets(C3Space top, C3Space horizontal, C3Space bottom) : this(top, horizontal, bottom, horizontal) { }

        public C3Insets(C3Space top, C3Space right, C3Space bottom, C3Space left)
        {
            this.top = top;
            this.right = right;
            this.bottom = bottom;
            this.left = left;
        }

        public readonly void ApplyTo(IStyle style)
        {
            style.paddingTop = (float)Top;
            style.paddingRight = (float)Right;
            style.paddingBottom = (float)Bottom;
            style.paddingLeft = (float)Left;
        }

        public static C3Insets Parse(string value)
        {
            string[] parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var spaces = new C3Space[parts.Length];
            for (int i = 0; i < parts.Length; i++)
                spaces[i] = ParseSpace(parts[i]);
            return spaces.Length switch
            {
                0 => default,
                1 => new C3Insets(spaces[0]),
                2 => new C3Insets(spaces[0], spaces[1]),
                3 => new C3Insets(spaces[0], spaces[1], spaces[2]),
                4 => new C3Insets(spaces[0], spaces[1], spaces[2], spaces[3]),
                _ => throw new FormatException($"Padding takes one to four spacing names: '{value}'")
            };
        }

        /// <summary>
        /// One spacing name. Enum.Parse would also take numbers and comma
        /// lists (an off-scale value or a bit-OR of names), so only a
        /// defined name passes.
        /// </summary>
        public static C3Space ParseSpace(string value)
        {
            string name = value.Trim();
            if (name.Length > 0 && name.All(char.IsLetter) && Enum.TryParse(name, out C3Space space)
                && Enum.IsDefined(typeof(C3Space), space))
                return space;
            throw new FormatException(
                $"'{value}' is not a spacing name. Use one of: {string.Join(", ", Enum.GetNames(typeof(C3Space)))}.");
        }

        public override readonly string ToString() => $"{Top} {Right} {Bottom} {Left}";

        public readonly bool Equals(C3Insets other) =>
            Top == other.Top && Right == other.Right && Bottom == other.Bottom && Left == other.Left;

        public override readonly bool Equals(object? obj) => obj is C3Insets other && Equals(other);

        public override readonly int GetHashCode() => HashCode.Combine(Top, Right, Bottom, Left);
    }
}
