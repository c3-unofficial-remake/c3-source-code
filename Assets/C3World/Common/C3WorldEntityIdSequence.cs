// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Unity.Entities;

namespace C3World
{
    public struct C3WorldEntityIdSequence : IComponentData
    {
        public ulong Next;

        public ulong Allocate()
        {
            if (Next == 0 || Next == ulong.MaxValue)
            {
                throw new System.InvalidOperationException(
                    "The authoritative world entity ID space is exhausted.");
            }

            return Next++;
        }
    }
}
