// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Threading;
using C3World;
using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace C3Runtime
{
    // One game: a menu and its matches, an editor session, a headless
    // server or a test. Its host builds it from the process and disposes it;
    // one its host leaves running ends with the process, as the
    // match in it must.
    public sealed class C3Session : IDisposable
    {
        private readonly CancellationTokenSource lifetime;
        private bool disposed;

        private C3Session(C3Process process, CancellationTokenSource lifetime, C3LoadProgress load,
            C3SessionEditor editor, C3UI.C3SessionUi ui, C3UI.Localization.C3UiText text)
        {
            Process = process;
            this.lifetime = lifetime;
            Lifetime = lifetime.Token;
            Load = load;
            Editor = editor;
            Ui = ui;
            Text = text;
        }

        // Builds a session on the process and hooks it to the process's
        // audio and Unity's quit and reload, which Dispose undoes.
        public static C3Session Create(C3Process process)
        {
            var lifetime = CancellationTokenSource.CreateLinkedTokenSource(process.Lifetime);
            C3UI.C3SessionUi? ui = null;
            C3UI.Localization.C3UiText? text = null;
            try
            {
                ui = C3UI.C3SessionUi.Create();
                text = C3UI.Localization.C3UiText.Create(process);
            }
            catch
            {
                ui?.Dispose();
                lifetime.Dispose();
                throw;
            }

            var session = new C3Session(process, lifetime, new C3LoadProgress(), new C3SessionEditor(), ui, text);
            // The match hands its session to the presentations it builds, so
            // it is built over the session rather than before it.
            session.Match = new C3MatchRuntime(session);
            session.Campaigns = new C3Presentation.C3CampaignProgressTracker(process, session.Match);
            session.Achievements = new C3Presentation.C3AchievementTracker(process, session.Match,
                () => session.Text.Texts.Achievements);
            session.Overlays = new C3Presentation.C3DebugOverlays(session.Match);
            session.Rooms = new C3Presentation.C3SessionRooms(session.Match, process.Online?.Play(process, text, session.Match));
            session.Hosting = new C3Presentation.C3MatchHosting();
            session.Rejoins = new C3Presentation.C3Rejoins(process, text, session.Match, session.Rooms);
            session.Saves = new C3Presentation.C3MatchSaves(process, session.Match, session.Rejoins);
            session.Flow = new C3Presentation.C3MatchFlow(process, text, session.Match, session.Rooms, session.Rejoins,
                session.Hosting, session.Saves);
            session.Missions = C3Presentation.C3MissionContinuation.Start(session);
            session.MapEditor = new C3Presentation.C3MapEditor(process, text, session.Match, session.Lifetime);
            session.Links = new C3Presentation.C3GameLinks(process);
            if (process.Presents)
            {
                ui.Sounds.Clicked += process.Audio.PlayInterfaceClick;
                ui.Sounds.ChatMessage += process.Audio.PlayChatMessage;
                ui.Sounds.Ping += process.Audio.PlayPing;
            }

            Application.quitting += session.Dispose;
#if UNITY_EDITOR
            AssemblyReloadEvents.beforeAssemblyReload += session.Dispose;
#endif
            return session;
        }

        public C3Process Process { get; }

        internal C3Presentation.C3MissionContinuation Missions { get; private set; } = null!;

        // The match this session plays.
        public C3MatchRuntime Match { get; private set; } = null!;
        internal C3Presentation.C3CampaignProgressTracker Campaigns { get; private set; } = null!;
        // Counts its player's matches toward the profile's achievements.
        internal C3Presentation.C3AchievementTracker Achievements { get; private set; } = null!;

        // Its loads' progress and their profiler capture.
        public C3LoadProgress Load { get; }

        // The map editor's state.
        public C3SessionEditor Editor { get; }

        // Its interface: layers, focus, the pointer, the menu's hold on input.
        public C3UI.C3SessionUi Ui { get; }

        // Its interface text: the install's in the locale, its match's
        // content text, the elements showing it and its stand-in names.
        public C3UI.Localization.C3UiText Text { get; }

        // Its presentation's debug overlays, over its match's worlds (F3, C3Director).
        public C3Presentation.C3DebugOverlays Overlays { get; private set; } = null!;

        // Its rooms' networks and its match's room.
        public C3Presentation.C3SessionRooms Rooms { get; private set; } = null!;

        // The match its player hosts on a child server.
        public C3Presentation.C3MatchHosting Hosting { get; private set; } = null!;

        // Its way back into its remembered match.
        public C3Presentation.C3Rejoins Rejoins { get; private set; } = null!;

        // Its saves of its matches.
        public C3Presentation.C3MatchSaves Saves { get; private set; } = null!;

        // Its way into and out of its matches.
        public C3Presentation.C3MatchFlow Flow { get; private set; } = null!;

        // The map its editor has open.
        public C3Presentation.C3MapEditor MapEditor { get; private set; } = null!;

        // The game links handed to it; its menus start and stop them.
        public C3Presentation.C3GameLinks Links { get; private set; } = null!;

        // Cancelled when the session or its process ends.
        public CancellationToken Lifetime { get; }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Application.quitting -= Dispose;
#if UNITY_EDITOR
            AssemblyReloadEvents.beforeAssemblyReload -= Dispose;
#endif
            if (Process.Presents)
            {
                Ui.Sounds.Clicked -= Process.Audio.PlayInterfaceClick;
                Ui.Sounds.ChatMessage -= Process.Audio.PlayChatMessage;
                Ui.Sounds.Ping -= Process.Audio.PlayPing;
            }

            try
            {
                lifetime.Cancel();
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }

            // The reverse of Create's build order.
            Links.Dispose();
            MapEditor.Release();
            Missions.Dispose();
            Rejoins.Dispose();
            Hosting.Dispose();
            Rooms.Dispose();
            Overlays.Dispose();
            Achievements.Dispose();
            Campaigns.Dispose();
            try
            {
                // The session ends with its process or domain: a recording
                // would die with its worker, so this waits for every match
                // file still being written, a match left a moment ago too.
                Match.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                Debug.LogException(exception);
            }

            Text.Dispose();
            Ui.Dispose();
            lifetime.Dispose();
        }
    }

    // The map editor's session-wide tool state.
    public sealed class C3SessionEditor
    {
        // What the terrain brush paints by chance draws from.
        internal System.Random Chance { get; } = new();

        // The component types whose fields the Inspector shows, across
        // selections (C3ObjectInspectorPage).
        internal System.Collections.Generic.HashSet<string> ExpandedComponents { get; } = new();
    }
}
