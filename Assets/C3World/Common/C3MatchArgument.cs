// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using C3Runtime;

namespace C3World
{
    // The text grammar shared by setup and roster arguments and keyed rule text.
    public static class C3MatchArgument
    {
        public static string Write(IReadOnlyDictionary<string, string> values)
        {
            var fields = new List<string>();
            foreach (var value in values) fields.Add(value.Key + "=" + Uri.EscapeDataString(value.Value));
            return string.Join("&", fields);
        }

        public static Dictionary<string, string> Read(string text, params string[] allowedKeys) =>
            CheckKeys(C3Config.ReadQuery(text), allowedKeys);

        // Fields a JSON or query source gave; an empty list allows any key.
        public static Dictionary<string, string> CheckKeys(Dictionary<string, string> values, params string[] allowedKeys)
        {
            if (allowedKeys.Length == 0) return values;
            foreach (string key in values.Keys)
                if (Array.IndexOf(allowedKeys, key) < 0)
                    throw new FormatException($"Unknown match argument key '{key}'.");
            return values;
        }

        public static string Required(IReadOnlyDictionary<string, string> values, string key) =>
            values.TryGetValue(key, out string value) ? value : throw new FormatException($"Missing match argument key '{key}'.");

        public static string EnumName(Enum value) =>
            Regex.Replace(value.ToString(), "([a-z0-9])([A-Z])", "$1-$2").ToLowerInvariant();

        public static T ParseEnum<T>(string text) where T : struct, Enum
        {
            foreach (T value in Enum.GetValues(typeof(T)))
                if (EnumName(value) == text) return value;
            throw new FormatException($"Unknown {typeof(T).Name} value '{text}'.");
        }
    }
}
