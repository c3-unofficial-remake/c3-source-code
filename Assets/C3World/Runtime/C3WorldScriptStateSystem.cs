// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Unity.Entities;

namespace C3World
{
    // The plain data each script runtime keeps in a world snapshot, by the
    // name it registered.
    [WorldSystemFilter(WorldSystemFilterFlags.ServerSimulation)]
    public sealed partial class C3WorldScriptStateSystem : SystemBase, IC3SnapshotSection
    {
        // A part's characters, which UTF-8 keeps within a snapshot string
        // (C3Columns.MaximumStringBytes) at three bytes each, or four a pair.
        private const int PartCharacters = C3Columns.MaximumStringBytes / 3;

        private readonly SortedDictionary<string, JToken> restored = new(StringComparer.Ordinal);
        private readonly SortedDictionary<string, (Func<JToken> Save, Action<JToken> Load)> runtimes = new(StringComparer.Ordinal);

        public string SnapshotSection => "script-state";

        public void Bind(string name, Func<JToken> save, Action<JToken> load)
        {
            runtimes[name] = (save, load);
            if (restored.TryGetValue(name, out JToken value)) load(value.DeepClone());
        }

        // A runtime's data goes in parts, in order: a battle's progression
        // outgrows one string.
        public void WriteSnapshot(C3SnapshotWriter writer)
        {
            var rows = new List<SavedState>();
            var values = new SortedDictionary<string, JToken>(restored, StringComparer.Ordinal);
            foreach (var runtime in runtimes) values[runtime.Key] = runtime.Value.Save();
            foreach (var value in values)
            {
                string text = value.Value.ToString(Formatting.None);
                int part = 0;
                for (int at = 0; at < text.Length || part == 0; part++)
                {
                    int length = Math.Min(PartCharacters, text.Length - at);
                    // A pair of surrogates stays in one part.
                    if (length > 0 && at + length < text.Length && char.IsHighSurrogate(text[at + length - 1])) length--;
                    rows.Add(new SavedState { Name = writer.Text(value.Key), Part = part, Data = writer.Text(text.Substring(at, length)) });
                    at += length;
                }
            }
            writer.Rows("runtimes", rows.ToArray());
        }

        public void ReadSnapshot(C3SnapshotReader reader)
        {
            restored.Clear();
            var texts = new SortedDictionary<string, StringBuilder>(StringComparer.Ordinal);
            var parts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (SavedState row in reader.Rows<SavedState>("runtimes"))
            {
                string name = reader.Text(row.Name);
                int expected = parts.TryGetValue(name, out int seen) ? seen : 0;
                if (row.Part != expected) throw new InvalidDataException($"Script state {name} holds part {row.Part} where {expected} goes.");
                parts[name] = expected + 1;
                if (!texts.TryGetValue(name, out StringBuilder? text)) texts[name] = text = new StringBuilder();
                text.Append(reader.Text(row.Data));
            }
            foreach ((string name, StringBuilder text) in texts)
            {
                using var source = new StringReader(text.ToString());
                using var json = new JsonTextReader(source) { MaxDepth = 32, DateParseHandling = DateParseHandling.None };
                JToken value = JToken.Load(json);
                restored.Add(name, value);
                if (runtimes.TryGetValue(name, out var runtime)) runtime.Load(value.DeepClone());
            }
        }

        // It acts on saves and loads alone.
        protected override void OnCreate() => Enabled = false;

        protected override void OnUpdate() { }

        [C3SnapshotRow("script-state")]
        private struct SavedState { public C3SnapshotText Name; public int Part; public C3SnapshotText Data; }
    }
}
