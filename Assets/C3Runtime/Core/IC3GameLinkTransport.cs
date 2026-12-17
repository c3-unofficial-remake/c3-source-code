// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;

namespace C3Runtime
{
    // One way for a later start to reach the running player
    // (C3GameLinkChannel). An instance either listens or connects.
    public interface IC3GameLinkTransport : IDisposable
    {
        // False where another player listens already.
        bool TryListen();

        // Waits for the next sender and serves its connection.
        void Accept(Action<Stream> serve);

        // Null where no player listens.
        Stream? Connect();
    }

    public static class C3GameLinkTransports
    {
        // This user's transport: a named pipe on Windows, a Unix socket in
        // Linux's runtime folder or, without one, the per-user config folder.
        // macOS hands a running app its links itself and needs none.
        public static IC3GameLinkTransport? ForUser(bool windows, Func<string, string?> variable, string? userConfigDirectory)
        {
            if (windows) return new C3NamedPipeLinkTransport("c3-link-" + Environment.UserName);
            string? runtime = variable("XDG_RUNTIME_DIR");
            string? directory = string.IsNullOrEmpty(runtime) ? userConfigDirectory : runtime;
            return directory == null ? null : new C3UnixSocketLinkTransport(Path.Combine(directory, "c3-link"));
        }
    }
}
