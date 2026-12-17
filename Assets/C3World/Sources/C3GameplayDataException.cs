// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;

namespace C3World
{
    /// <summary>A world cannot load because the gameplay data could not be produced or built.</summary>
    public sealed class C3GameplayDataException : Exception
    {
        public C3GameplayDataException(string message, Exception? inner = null)
            : base(message, inner)
        {
        }
    }

    public sealed class C3PresetLoadException : Exception
    {
        internal C3PresetLoadException(string addons, string reason, Exception? inner = null)
            : base(addons.Length == 0 ? reason : $"{addons}: {reason}", inner)
        {
            Addons = addons;
            Reason = reason;
        }

        public string Addons { get; }
        public string Reason { get; }
    }
}
