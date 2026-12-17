// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace C3Runtime
{
    /// <summary>Ordered asset roots. The first file found wins, with fallback to the game.</summary>
    public sealed class C3AssetOverrides
    {
        private IReadOnlyList<string> roots = Array.Empty<string>();
        public IReadOnlyList<string> Roots => roots;
        public event Action? Changed;

        public void SetRoots(IEnumerable<string> orderedRoots)
        {
            string[] next = orderedRoots.Select(Path.GetFullPath).ToArray();
            foreach (string root in next)
            {
                if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
            }
            StringComparer comparer = Path.DirectorySeparatorChar == '\\'
                ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            if (roots.SequenceEqual(next, comparer)) return;
            roots = Array.AsReadOnly(next);
            // Notify every consumer even if one reload fails. Settings restores the
            // previous roots on failure and publishes another notification.
            var errors = new List<Exception>();
            if (Changed != null)
            {
                foreach (Action handler in Changed.GetInvocationList())
                {
                    try { handler(); }
                    catch (Exception error) { errors.Add(error); }
                }
            }
            if (errors.Count != 0) throw new AggregateException("Asset reload failed.", errors);
        }
    }
}
