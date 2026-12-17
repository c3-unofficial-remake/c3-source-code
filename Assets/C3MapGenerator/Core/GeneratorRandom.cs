// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;

namespace C3MapGenerator
{
    public sealed class GeneratorRandom
    {
        private long state;

        public void SetRandomKey(int key)
        {
            state = key;
        }

        public void SetRandomExtKey64(int high, int low)
        {
            state = unchecked(((long)(uint)high << 32) | (uint)low);
        }

        // The original masks the magnitude, not the value, and keeps the sign:
        // a key whose first step overflows negative yields negative draws,
        // down to -1, until the state falls small enough to turn positive.
        public float Random()
        {
            long transitioned = unchecked(state * 64525L + 1013904223L);
            ulong magnitude = unchecked((ulong)(transitioned < 0 ? -transitioned : transitioned)) & 0xffffffffUL;
            state = transitioned < 0 ? -(long)magnitude : (long)magnitude;
            return (float)(state * (1.0 / 4294967296.0));
        }
    }
}
