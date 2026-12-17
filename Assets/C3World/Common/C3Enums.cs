// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using C3Runtime;
using Unity.Collections.LowLevel.Unsafe;

namespace C3World
{
    // Enum.IsDefined without its boxing and reflection on every call, for
    // decoders that check each received value.
    public static class C3Enums
    {
        public static bool IsDefined<T>(T value) where T : unmanaged, Enum => Values<T>.Defined.Contains(Bits(value));

        // The value's bits, whatever the enum's size.
        private static long Bits<T>(T value) where T : unmanaged, Enum => UnsafeUtility.SizeOf<T>() switch
        {
            1 => UnsafeUtility.As<T, byte>(ref value),
            2 => UnsafeUtility.As<T, ushort>(ref value),
            4 => UnsafeUtility.As<T, uint>(ref value),
            _ => UnsafeUtility.As<T, long>(ref value)
        };

        private static class Values<T> where T : unmanaged, Enum
        {
            [C3ProcessShared("the enum's defined values, a fact of the build")]
            public static readonly HashSet<long> Defined = new(Enum.GetValues(typeof(T)).Cast<T>().Select(Bits));
        }
    }
}
