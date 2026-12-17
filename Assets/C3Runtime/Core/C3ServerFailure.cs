// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using UnityEngine;

namespace C3Runtime
{
    // A server that cannot start reports why in one control message; the
    // parent of a local match shows it instead of the whole output
    // (C3ServerStartReport). Here, not in the headless host, since settings
    // and config validation fail before it runs.
    public static class C3ServerFailure
    {
        public static void Report(string reason)
        {
            string line = reason.Split('\n')[0].Trim();
            Debug.Log("C3 server failed: " + line);
            new C3ServerControl.Failure(line).Send();
        }
    }
}
