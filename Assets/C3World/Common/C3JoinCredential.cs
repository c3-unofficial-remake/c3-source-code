// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Security.Cryptography;

namespace C3World
{
    // The secret that lets a connection play one human slot. It is never logged: ToString hides it.
    public readonly struct C3JoinCredential : IEquatable<C3JoinCredential>
    {
        public const int ByteCount = 16;

        private readonly ulong high;
        private readonly ulong low;

        private C3JoinCredential(ulong high, ulong low)
        {
            this.high = high;
            this.low = low;
        }

        public bool IsValid => high != 0 || low != 0;

        public static C3JoinCredential Generate()
        {
            byte[] bytes = new byte[ByteCount];
            using (RandomNumberGenerator random = RandomNumberGenerator.Create())
            {
                do
                {
                    random.GetBytes(bytes);
                }
                while (Array.TrueForAll(bytes, value => value == 0));
            }

            return FromBytes(bytes);
        }

        public static C3JoinCredential FromBytes(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length != ByteCount)
            {
                throw new ArgumentException("A join credential has 16 bytes.", nameof(bytes));
            }

            ulong high = 0;
            ulong low = 0;
            for (int index = 0; index < 8; index++)
            {
                high = high << 8 | bytes[index];
                low = low << 8 | bytes[index + 8];
            }

            return new C3JoinCredential(high, low);
        }

        public byte[] ToBytes()
        {
            byte[] bytes = new byte[ByteCount];
            for (int index = 0; index < 8; index++)
            {
                bytes[7 - index] = (byte)(high >> (index * 8));
                bytes[15 - index] = (byte)(low >> (index * 8));
            }

            return bytes;
        }

        // An opaque Base64 token for process arguments and remembered matches.
        public string ToArgument() => Convert.ToBase64String(ToBytes());

        public static C3JoinCredential Parse(string text)
        {
            const string error = "A join credential must encode 16 nonzero bytes.";
            if (text == null || text.Length != 24) throw new FormatException(error);
            byte[] bytes;
            try { bytes = Convert.FromBase64String(text); }
            catch (FormatException) { throw new FormatException(error); }
            if (bytes.Length != ByteCount) throw new FormatException(error);
            C3JoinCredential credential = FromBytes(bytes);
            if (!credential.IsValid) throw new FormatException(error);
            return credential;
        }

        public bool Equals(C3JoinCredential other) => high == other.high && low == other.low;
        public override bool Equals(object? obj) => obj is C3JoinCredential other && Equals(other);
        public override int GetHashCode() => (high ^ low).GetHashCode();
        public override string ToString() => IsValid ? "C3JoinCredential(set)" : "C3JoinCredential(none)";
        public static bool operator ==(C3JoinCredential left, C3JoinCredential right) => left.Equals(right);
        public static bool operator !=(C3JoinCredential left, C3JoinCredential right) => !left.Equals(right);
    }
}
