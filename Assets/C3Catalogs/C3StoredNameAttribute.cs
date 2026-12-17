// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;

namespace C3Catalogs
{
    // On a member of an enum that files store, or a field of a saved or wire
    // type: the name files know it by, which a rename keeps. On an enum member, also the removed members
    // whose stored values now read as it.
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class C3StoredNameAttribute : Attribute
    {
        public C3StoredNameAttribute(string? name = null) => Name = name;

        public string? Name { get; }
        public string[] Replaces { get; set; } = Array.Empty<string>();
    }

    // On a numeric field of a saved or wire type: what it reads as from a
    // file that lacks it, zero otherwise.
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class C3StoredDefaultAttribute : Attribute
    {
        public C3StoredDefaultAttribute(double value) => Value = value;

        public double Value { get; }
    }
}
