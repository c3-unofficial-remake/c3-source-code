// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using C3Runtime;
using C3UI.Localization;
using Unity.Entities;

namespace C3Objects
{
    // The process a client world plays in, and an interface text of the
    // world's own from it: what its selection systems start from, created
    // later on demand (a presentation, or a test without one). A
    // presentation then configures them with its HUD's.
    [DisableAutoCreation]
    public sealed partial class C3ClientRootsSystem : SystemBase
    {
        internal C3Process Process { get; private set; } = null!;
        internal C3UiText Text { get; private set; } = null!;

        internal void Initialize(C3Process process)
        {
            Process = process;
            Text = C3UiText.Create(process);
            Text.Configure(process.Install.ResolveGameRoot());
        }

        protected override void OnCreate() => Enabled = false;

        protected override void OnDestroy() => Text?.Dispose();

        protected override void OnUpdate()
        {
        }
    }
}
