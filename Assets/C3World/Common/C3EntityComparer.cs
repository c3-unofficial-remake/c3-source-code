// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using Unity.Entities;

namespace C3World
{
    internal readonly struct C3EntityComparer : IComparer<Entity>
    {
        public int Compare(Entity left, Entity right)
        {
            int index = left.Index.CompareTo(right.Index);
            return index != 0 ? index : left.Version.CompareTo(right.Version);
        }
    }
}
