// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;

namespace C3UI.Screens.Settings
{
    // The running match's or open room's speed as the in-game menu and
    // Settings show it: its presets, the current one (an index into them),
    // whether this player may change it, why not when disabled, and the
    // request that asks the server or room. The server answers later, so the
    // owner calls NotifyChanged when the speed or permission changed and the
    // control follows it.
    public sealed class C3MatchSpeedSetting
    {
        private readonly Func<bool> editable;
        private readonly Func<string?>? disabledReason;
        private readonly Func<IReadOnlyList<C3World.C3SpeedPreset>> presets;

        public C3MatchSpeedSetting(IReadOnlyList<C3World.C3SpeedPreset> presets, Func<int> currentPreset, bool editable,
            Action<int> request, string? disabledReason = null)
            : this(presets, currentPreset, () => editable, request, disabledReason == null ? null : () => disabledReason)
        {
        }

        public C3MatchSpeedSetting(IReadOnlyList<C3World.C3SpeedPreset> presets, Func<int> currentPreset, Func<bool> editable,
            Action<int> request, Func<string?>? disabledReason = null)
            : this(() => presets, currentPreset, editable, request, disabledReason)
        {
        }

        internal C3MatchSpeedSetting(Func<IReadOnlyList<C3World.C3SpeedPreset>> presets, Func<int> currentPreset,
            Func<bool> editable, Action<int> request, Func<string?>? disabledReason = null)
        {
            this.presets = presets;
            CurrentPreset = currentPreset;
            this.editable = editable;
            Request = request;
            this.disabledReason = disabledReason;
        }

        public IReadOnlyList<C3World.C3SpeedPreset> Presets => presets();
        public Func<int> CurrentPreset { get; }
        public bool Editable => editable();
        // Why the player may not change the speed ("@key"), or null when editable.
        public string? DisabledReason => Editable ? null : disabledReason?.Invoke();
        public Action<int> Request { get; }

        public event Action? Changed;

        public void NotifyChanged() => Changed?.Invoke();
    }
}
