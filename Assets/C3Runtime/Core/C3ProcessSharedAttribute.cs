// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;

namespace C3Runtime
{
    // A static that may stay: every game in the process may share it. The
    // reason says why (an immutable or content-keyed cache, a process entry).
    // C3StaticStateTests reads it by name, so an assembly that cannot see
    // this one declares its own.
    [AttributeUsage(AttributeTargets.Field | AttributeTargets.Property | AttributeTargets.Event |
        AttributeTargets.Method)]
    public sealed class C3ProcessSharedAttribute : Attribute
    {
        public C3ProcessSharedAttribute(string reason) => Reason = reason;

        public string Reason { get; }
    }
}
