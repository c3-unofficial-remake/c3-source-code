// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using C3Runtime;
using UnityEngine;

namespace C3Presentation
{
    // A session's game links: the one the player
    // started with, the ones the launcher hands this running player, and
    // macOS's open events, raised to whoever opens them.
    public sealed class C3GameLinks : IDisposable
    {
        private readonly C3Process process;
        private C3GameLinkListener? listener;
        private bool started;

        public C3GameLinks(C3Process process)
        {
            this.process = process;
        }

        // Each link as it arrives, as the player or the launcher gave it.
        public event Action<string>? Received;

        // listens: this session is its process's own, which takes the links
        // a second start hands on; one over another's session takes none.
        public void Start(bool listens)
        {
            if (started) return;
            started = true;
            Application.deepLinkActivated += Raise;
            if (!string.IsNullOrEmpty(Application.absoluteURL)) Raise(Application.absoluteURL);
            if (process.Config.Dev.Link is { Length: > 0 } link) Raise(link);
            // macOS hands a running app its links itself; tests and servers take none.
            if (!listens || Application.isEditor || Application.isBatchMode ||
                Application.platform is not (RuntimePlatform.WindowsPlayer or RuntimePlatform.LinuxPlayer))
                return;

            IC3GameLinkTransport? transport = C3GameLinkTransports.ForUser(
                Application.platform == RuntimePlatform.WindowsPlayer, Environment.GetEnvironmentVariable,
                C3Config.UserConfigDirectory(Application.platform, Environment.GetEnvironmentVariable));
            if (transport == null) return;
            try
            {
                listener = C3GameLinkListener.Start(transport, Debug.LogWarning);
                if (listener == null) Debug.Log("C3 links: a player started earlier takes the links.");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                                  System.Net.Sockets.SocketException)
            {
                Debug.LogWarning($"C3 links: a second start opens its links in a second copy: {exception.Message}");
            }
        }

        // Raises the links a later start handed on since the last frame.
        public void Update()
        {
            while (listener != null && listener.TryTake(out string link)) Raise(link);
        }

        public void Stop()
        {
            if (!started) return;
            started = false;
            Application.deepLinkActivated -= Raise;
            listener?.Dispose();
            listener = null;
        }

        public void Dispose() => Stop();

        private void Raise(string link) => Received?.Invoke(link);
    }
}
