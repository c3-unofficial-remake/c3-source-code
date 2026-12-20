// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Runtime;

namespace C3Scripting
{
    // A scenario's settings for its run (C3Settings.RunLayer) and a
    // recorder's shot over them: either outlives the other's change, and
    // each change tells the settings' listeners once.
    internal sealed class C3ScenarioSettings : IDisposable
    {
        private readonly C3Settings settings;
        private Dictionary<string, string> chosen = new(StringComparer.OrdinalIgnoreCase);
        private Func<C3SettingsValues, C3SettingsValues>? shotOver;
        private C3Settings.RunLayer? layer;

        public C3ScenarioSettings(C3Settings settings) => this.settings = settings;

        // The run's settings, by name, as they stand.
        public IReadOnlyDictionary<string, string> Chosen => chosen;

        // These settings for the run in place of the ones before. Throws
        // naming one that does not fit, the ones before kept.
        public void Replace(IReadOnlyDictionary<string, string> replacing) =>
            Lay(new Dictionary<string, string>(replacing, StringComparer.OrdinalIgnoreCase), shotOver);

        // These settings over the run's own, the others kept.
        public void Merge(IReadOnlyDictionary<string, string> more)
        {
            var merged = new Dictionary<string, string>(chosen, StringComparer.OrdinalIgnoreCase);
            foreach ((string name, string value) in more) merged[name] = value;
            Lay(merged, shotOver);
        }

        // A shot's settings, made from the run's: over them until null ends it.
        public void Shot(Func<C3SettingsValues, C3SettingsValues>? over) => Lay(chosen, over);

        private void Lay(Dictionary<string, string> next, Func<C3SettingsValues, C3SettingsValues>? over)
        {
            if (layer == null && next.Count == 0 && over == null) return;
            layer ??= settings.OpenRunLayer();
            layer.Set(next, over);
            chosen = next;
            shotOver = over;
        }

        public void Dispose()
        {
            layer?.Dispose();
            layer = null;
            shotOver = null;
            chosen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }
}
