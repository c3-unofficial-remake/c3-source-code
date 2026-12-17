// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace C3Runtime
{
    // Edits a c3.json in place. Engine-free: the launcher links it to save
    // the game folder a player picks.
    public static class C3ConfigFile
    {
        // The file's text with one top-level key set, its other keys, comments
        // and layout kept: the value is replaced in place, a new key opens the
        // object.
        public static string WithValue(string? text, string key, JToken value)
        {
            string json = value.ToString(Formatting.None);
            if (string.IsNullOrWhiteSpace(text)) return $"{{\n  {JsonConvert.ToString(key)}: {json}\n}}\n";
            var lineStarts = new List<int> { 0 };
            for (int index = 0; index < text.Length; index++)
                if (text[index] == '\n') lineStarts.Add(index + 1);
            using var reader = new JsonTextReader(new StringReader(text));
            int Offset() => lineStarts[reader.LineNumber - 1] + reader.LinePosition;
            int body = -1;
            bool keys = false;
            while (reader.Read())
            {
                if (reader.Depth == 0 && reader.TokenType == JsonToken.StartObject) body = Offset();
                if (reader.Depth != 1 || reader.TokenType != JsonToken.PropertyName) continue;
                keys = true;
                if ((string)reader.Value! != key) continue;
                // The reader stands after the colon; the value starts past
                // any space and comments.
                int start = Offset();
                do reader.Read(); while (reader.TokenType == JsonToken.Comment);
                reader.Skip();
                int end = Offset();
                while (true)
                {
                    while (char.IsWhiteSpace(text[start])) start++;
                    if (string.CompareOrdinal(text, start, "//", 0, 2) == 0) start = text.IndexOf('\n', start);
                    else if (string.CompareOrdinal(text, start, "/*", 0, 2) == 0) start = text.IndexOf("*/", start, StringComparison.Ordinal) + 2;
                    else break;
                }

                return text[..start] + json + text[end..];
            }

            return text[..body] + $"\n  {JsonConvert.ToString(key)}: {json}" + (keys ? "," : "\n") + text[body..];
        }
    }
}
