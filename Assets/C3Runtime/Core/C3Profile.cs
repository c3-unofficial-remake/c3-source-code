// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;

namespace C3Runtime
{
    // A coordinator account session: its secret and its expiry in Unix
    // milliseconds. Never logged or shown.
    public sealed class C3AccountSession
    {
        public C3AccountSession(string session, long expires)
        {
            Session = session;
            Expires = expires;
        }

        public string Session { get; }
        public long Expires { get; }
    }

    // A profile's remembered match as it is stored; C3RememberedMatch reads
    // it. Credential is the seat's join credential, a secret; Setup is the
    // match setup's arguments, null for a saved match; SeenAt is when the
    // match was last seen running, in Unix milliseconds.
    public sealed class C3RememberedMatchRecord
    {
        public C3RememberedMatchRecord(string address, int port, string room, string coordinator, string credential,
            IReadOnlyList<string>? setup, long seenAt)
        {
            Address = address;
            Port = port;
            Room = room;
            Coordinator = coordinator;
            Credential = credential;
            Setup = setup;
            SeenAt = seenAt;
        }

        public string Address { get; }
        public int Port { get; }
        public string Room { get; }
        public string Coordinator { get; }
        public string Credential { get; }
        public IReadOnlyList<string>? Setup { get; }
        public long SeenAt { get; }
    }

    // A profile's values that are one text each.
    internal enum C3ProfileField { Nickname }

    // Where profiles persist.
    internal interface IC3ProfileStorage
    {
        string? Read(string profile, C3ProfileField field);
        void Write(string profile, C3ProfileField field, string value);
        string? ReadGuestKey(string profile, string origin);
        // Adds the coordinator's row, or replaces its key.
        void WriteGuestKey(string profile, string origin, string key);
        C3AccountSession? ReadSession(string profile, string origin);
        // null clears the session; the coordinator's row and guest key stay.
        void WriteSession(string profile, string origin, C3AccountSession? session);
        C3RememberedMatchRecord? ReadRememberedMatch(string profile);
        // null forgets it.
        void WriteRememberedMatch(string profile, C3RememberedMatchRecord? match);
    }

    // The player's profile: the nickname other players see,
    // a guest key and account session per coordinator, and the remembered
    // match. One built-in profile for now, the default
    // one.
    public sealed class C3Profile
    {
        internal const string DefaultId = "default";
        private readonly IC3ProfileStorage storage;

        internal C3Profile(IC3ProfileStorage storage) => this.storage = storage;

        public string Id => DefaultId;

        // Empty when the player never set one: the settings' default stands.
        public string Nickname
        {
            get => storage.Read(Id, C3ProfileField.Nickname) ?? string.Empty;
            set => storage.Write(Id, C3ProfileField.Nickname, value);
        }

        // The profile's guest key on the server's coordinator: its identity
        // there as a guest, which keeps its nickname across reconnects. Each
        // coordinator has its own, made the first time the profile goes
        // online there; it outlives every sign-in session.
        public string GuestKey(Uri server)
        {
            string origin = Origin(server);
            if (storage.ReadGuestKey(Id, origin) is { Length: > 0 } key) return key;
            key = Guid.NewGuid().ToString("N");
            storage.WriteGuestKey(Id, origin, key);
            return key;
        }

        // The remembered match, with its join credential (C3RememberedMatch);
        // null when there is none, and setting null forgets it.
        public C3RememberedMatchRecord? RememberedMatch
        {
            get => storage.ReadRememberedMatch(Id);
            set => storage.WriteRememberedMatch(Id, value);
        }

        // The server's account session, unless it expired.
        public C3AccountSession? AccountSession(Uri server) =>
            storage.ReadSession(Id, Origin(server)) is { } session &&
            session.Expires > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                ? session
                : null;

        // The session goes on the coordinator's row, made with its guest key
        // when the profile has none there yet.
        public void SaveAccountSession(Uri server, C3AccountSession session)
        {
            GuestKey(server);
            storage.WriteSession(Id, Origin(server), session);
        }

        // Signs out: the session goes, the guest key stays.
        public void ForgetAccountSession(Uri server) => storage.WriteSession(Id, Origin(server), null);

        // Without user info or path: one session per scheme, host and port.
        private static string Origin(Uri server) =>
            $"{server.Scheme}://{server.IdnHost}:{server.Port}".ToLowerInvariant();
    }
}
