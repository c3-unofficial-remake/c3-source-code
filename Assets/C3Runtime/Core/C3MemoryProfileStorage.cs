// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;

namespace C3Runtime
{
    // Profiles for the session alone: a server's, a test's, a settings file's.
    internal sealed class C3MemoryProfileStorage : IC3ProfileStorage
    {
        private readonly Dictionary<(string, C3ProfileField), string> values = new();
        private readonly Dictionary<(string, string), string> guestKeys = new();
        private readonly Dictionary<(string, string), C3AccountSession> sessions = new();
        private readonly Dictionary<string, C3RememberedMatchRecord> matches = new();

        public string? Read(string profile, C3ProfileField field) =>
            values.TryGetValue((profile, field), out string value) ? value : null;

        public void Write(string profile, C3ProfileField field, string value) => values[(profile, field)] = value;

        public string? ReadGuestKey(string profile, string origin) =>
            guestKeys.TryGetValue((profile, origin), out string key) ? key : null;

        public void WriteGuestKey(string profile, string origin, string key) => guestKeys[(profile, origin)] = key;

        public C3AccountSession? ReadSession(string profile, string origin) =>
            sessions.TryGetValue((profile, origin), out C3AccountSession session) ? session : null;

        public void WriteSession(string profile, string origin, C3AccountSession? session)
        {
            if (session == null) sessions.Remove((profile, origin));
            else sessions[(profile, origin)] = session;
        }

        public C3RememberedMatchRecord? ReadRememberedMatch(string profile) =>
            matches.TryGetValue(profile, out C3RememberedMatchRecord match) ? match : null;

        public void WriteRememberedMatch(string profile, C3RememberedMatchRecord? match)
        {
            if (match == null) matches.Remove(profile);
            else matches[profile] = match;
        }
    }
}
