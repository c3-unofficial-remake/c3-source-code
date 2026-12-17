// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Runtime;
using C3World;
using UnityEngine;

namespace C3Presentation
{
    // One child server booted while the menu shows (C3ServerProcessStartInfo.ForStandby):
    // the next local launch takes it, and the menu boots another after.
    // The process's own: it goes when the process does.
    internal sealed class C3StandbyServer : IDisposable
    {
        private C3ServerProcess? standby;

        // Boots one unless one is waiting; none without a child server executable.
        public void Ensure(C3Process process, string gameRoot)
        {
            if (standby != null && !standby.Exited.IsCompleted) return;
            Release();
            if (C3ServerProcessSettings.ResolveExecutable(process) is not { } executable) return;
            try
            {
                standby = C3ServerProcess.Start(
                    C3ServerProcessStartInfo.ForStandby(new C3ServerProcessOptions(executable), gameRoot)
                        .With(C3ServerProcessSettings.AddonArguments(process)));
            }
            // The launch starts a child of its own.
            catch (Exception exception) { Debug.LogException(exception); }
        }

        // The waiting child for this launch, or null: one that died meanwhile
        // goes, and one of another executable keeps waiting.
        public C3ServerProcess? Take(C3ServerProcessStartInfo info)
        {
            if (standby == null) return null;
            if (standby.Exited.IsCompleted)
            {
                Release();
                return null;
            }

            if (!standby.CanBegin(info)) return null;
            C3ServerProcess taken = standby;
            standby = null;
            return taken;
        }

        public void Release()
        {
            standby?.Dispose();
            standby = null;
        }

        public void Dispose() => Release();
    }
}
