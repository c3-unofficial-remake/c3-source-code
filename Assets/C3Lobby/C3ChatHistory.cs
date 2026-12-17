// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;

namespace C3Lobby
{
    internal sealed class C3ChatHistory<T>
    {
        internal const int Limit = 100;
        private readonly List<T> messages = new();
        private readonly Func<T, long> timestamp;

        public C3ChatHistory(Func<T, long> timestamp) => this.timestamp = timestamp;

        public IReadOnlyList<T> Messages
        {
            get
            {
                long cutoff = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeMilliseconds();
                messages.RemoveAll(message => timestamp(message) <= cutoff);
                return messages;
            }
        }

        public void Add(T message)
        {
            _ = Messages;
            messages.Add(message);
            if (messages.Count > Limit) messages.RemoveAt(0);
        }

        public void Replace(IEnumerable<T> history)
        {
            messages.Clear();
            messages.AddRange(history);
            _ = Messages;
            if (messages.Count > Limit) messages.RemoveRange(0, messages.Count - Limit);
        }
    }
}
