// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine;

namespace C3Presentation
{
    [DisallowMultipleComponent]
    // Refresh the last event before command input handles jump-to-event.
    [DefaultExecutionOrder(-10)]
    internal sealed class C3MatchNoticesRuntime : MonoBehaviour
    {
        internal C3MatchNotices? Notices;

        private void Update() => Notices?.Update();
    }
}
