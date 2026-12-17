// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3Runtime;
using System.Collections.Generic;
using System.Linq;
using C3Gameplay;
using C3Objects;
using C3UI.Controls.Hud;
using C3UI.Localization;
using C3World;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using Unity.Transforms;
using UnityEngine;
using C3Replication;

namespace C3Presentation
{
    // A ping's marker on the minimap and in the world: who sent it, its
    // world X/Z point, its sender's colour, the real second it came, for an
    // action the HUD icon of its item (empty for none), and for a drawing
    // its line, in world X/Z and on the minimap; a drawing marks only the
    // minimap.
    internal readonly struct C3PingMarker
    {
        public C3PingMarker(int player, float2 point, Color colour, double created, string icon, float2[] stroke,
            Vector2[] minimapStroke, ulong subject = 0, uint strokeId = 0)
        {
            StrokeId = strokeId;
            Player = player;
            Point = point;
            Colour = colour;
            Created = created;
            Icon = icon;
            Stroke = stroke;
            MinimapStroke = minimapStroke;
            Subject = subject;
        }

        // The object the marker holds to while this client holds it; 0 for
        // the ground or an action.
        public ulong Subject { get; }

        public C3PingMarker At(float2 point) => new(Player, point, Colour, Created, Icon, Stroke, MinimapStroke, Subject,
            StrokeId);

        // A drawing's stroke among its sender's.
        public uint StrokeId { get; }

        public int Player { get; }
        public float2 Point { get; }
        public Color Colour { get; }
        public double Created { get; }
        public string Icon { get; }
        public float2[] Stroke { get; }
        public Vector2[] MinimapStroke { get; }
    }

    // Collects match notices and owns alarm/last-event state. Localized HUD
    // output belongs to the sink.
    internal sealed class C3MatchNotices : IDisposable
    {
        // How long a ping's marker shows, in real seconds; the camera jump
        // key goes to the last ping while it does.
        internal const float PingSeconds = 10f;
        private readonly List<C3PingMarker> pings = new();
        private readonly List<C3UI.Screens.UnitControl.C3MinimapPing> shownPings = new();
        internal IReadOnlyList<C3PingMarker> Pings => pings;
        // Changes as a marker comes or goes.
        internal int PingsVersion { get; private set; }
        internal Func<double> RealClock { get; set; } = () => Time.realtimeSinceStartupAsDouble;
        // The last ping's point for the camera jump key, held on the
        // markers' real clock while its marker shows.
        private Vector3? pingJump;
        private double pingJumpExpiresAt;
        // The server refused a command: ghosts waiting for its objects go.
        public event Action? Refused;
        // The original's alarm interval, game seconds.
        private double AlarmIntervalSeconds => AlarmInterval(process, client.World.EntityManager);

        // The match's own interval: the menu's data may not be loaded, and
        // its unset interval would hold every later alarm back for good.
        internal static double AlarmInterval(C3Process process, EntityManager client) =>
            C3InterfaceData.Of(process, client).AlarmIntervalSeconds;

        // A participant's colour in the match's own palette.
        private Color ColorOf(int color) => C3PlayerColors.In(C3InterfaceData.Of(process, client.World.EntityManager).PlayerColors, color);
        private readonly C3ClientSession client;
        private readonly IC3MatchNoticeSink sink;
        private readonly Camera? viewCamera;
        private readonly EntityQuery notifications;
        private readonly EntityQuery economyReplies;
        private readonly EntityQuery commandRejections;
        private readonly EntityQuery squadResults;
        private readonly EntityQuery clocks;
        private readonly EntityQuery visualEvents;
        private readonly EntityQuery localPlayers;
        private readonly EntityQuery matchTimes;
        // The pause state the paper last showed: the server's, or this client
        // world's own, which an offline match pauses without match control.
        private bool paused;
        // A replay's own controls show its pause: a replay match's, or the
        // editor's while its client plays it in place (C3InPlaceReplay).
        private bool Replaying => client.World.GetExistingSystemManaged<C3ReplayPlaybackSystem>() != null;
        private ulong lastEventSequence;
        private uint eventRestarts;
        private double alarmReadyAt;
        private ulong lastJumpEvent;
        private Vector3? lastJumpAlarm;
        private double lastJumpExpiresAt;
        private C3ClientReplicationReceiveSystem? replication;
        private bool[] connected = Array.Empty<bool>();
        private uint[] surrendersIn = Array.Empty<uint>();
        // When each dropped player surrenders, on dropClock; NaN for the others.
        private double[] droppedUntil = Array.Empty<double>();
        private double dropNow;

        // How long until a dropped roster player surrenders, as its notice
        // line counts it; null while it is connected.
        internal uint? SurrendersIn(int player) => player < droppedUntil.Length && !double.IsNaN(droppedUntil[player])
            ? (uint)Math.Max(0, Math.Ceiling(droppedUntil[player] - dropNow))
            : null;
        // The absence clock as this client runs it (C3AbsenceClock), and the
        // real second it last advanced.
        private double dropClock;
        private double dropClockAt = double.NaN;
        private string[] droppedNames = Array.Empty<string>();
        private readonly List<(string Name, uint Seconds)> droppedLines = new();
        private readonly List<(string Name, uint Seconds)> shownDropped = new();
        private bool rosterKnown;
        private C3ControlSet idleBots;
        private bool waiting;
        private bool hadNoticeHold;
        private bool resumeNoticePending;
        private bool chatHintShown;
        private bool resultsAwaitingBootstrap;
        private uint? shownEndsIn;
        private readonly HashSet<uint> defeated = new();
        // The roster player that held the host role at the last roster.
        private int? host;
        private IReadOnlyDictionary<uint, string>? missionSideNames;

        internal void SetMissionSideNames(IReadOnlyDictionary<uint, string>? sideNames) =>
            missionSideNames = sideNames;

        private readonly C3Process process;
        private readonly C3Settings settings;
        private readonly C3UiText text;

        // The session interface whose loading screen holds back the chat hint; none outside one.
        internal C3UI.C3SessionUi? Ui { get; set; }

        public C3MatchNotices(C3UiText text, C3Process process, C3ClientSession client, IC3MatchNoticeSink sink,
            Camera? viewCamera = null)
        {
            this.text = text;
            this.process = process;
            settings = process.Settings;
            this.viewCamera = viewCamera;
            this.client = client;
            this.sink = sink;
            EntityManager entities = client.World.EntityManager;
            notifications = entities.CreateEntityQuery(ComponentType.ReadWrite<C3Notification>());
            economyReplies = entities.CreateEntityQuery(ComponentType.ReadWrite<C3EconomyCommandResult>());
            commandRejections = entities.CreateEntityQuery(ComponentType.ReadWrite<C3CommandRejection>());
            squadResults = entities.CreateEntityQuery(ComponentType.ReadWrite<C3SquadCommandResult>());
            clocks = entities.CreateEntityQuery(ComponentType.ReadOnly<C3ReplicaClock>());
            visualEvents = entities.CreateEntityQuery(ComponentType.ReadOnly<C3ClientEventTrackState>(),
                ComponentType.ReadOnly<C3VisualEvent>());
            localPlayers = entities.CreateEntityQuery(ComponentType.ReadOnly<C3LocalPlayer>());
            matchTimes = entities.CreateEntityQuery(ComponentType.ReadOnly<C3MatchTime>());
            // The backlog a joining client was sent before its interface
            // came up (C3MatchControlClient.RestoringChat).
            foreach (C3Chat line in client.Control.Chat) ShowChat(line.Player, line.Text, line.AlliesOnly, notify: false);
            client.Control.ChatReceived += OnChat;
            client.Control.ChatCleared += sink.ChatCleared;
            client.Control.ChatRateLimited += sink.ChatRateLimited;
            client.Control.PingReceived += OnPing;
            client.Control.PingRateLimited += sink.PingRateLimited;
            client.SpectatorChatReceived += OnSpectatorChat;
            client.Control.CommandReplied += sink.CommandReplied;
            client.Control.PausedChanged += OnPausedChanged;
            client.Control.SpeedChanged += OnSpeedChanged;
            client.Control.SpeedRejected += OnSpeedRejected;
            client.Control.PauseRejected += OnPauseRejected;
            client.Control.PauseHoldsChanged += OnPauseStateChanged;
            client.Control.ServerBuildDiffers += sink.ServerBuildDiffers;
            client.Control.RecordingTrouble += sink.RecordingTrouble;
            process.Achievements.Unlocked += sink.AchievementUnlocked;
            client.Players.RosterChanged += OnRosterChanged;
            client.Players.ResultsChanged += OnResultsChanged;
            RememberResults();
            OnRosterChanged();
            ShowWaitingPlayers();
            hadNoticeHold = HasNoticeHold;
            resumeNoticePending = !waiting && hadNoticeHold;
            if (client.Control.ServerBuild is { } build) sink.ServerBuildDiffers(build);
            ShowMatchEnd();
        }

        public void Update()
        {
            ShowMatchEnd();
            ShowDropped();
            if (!chatHintShown && (!Replaying || client.SpectatorChatSender != null) &&
                (client.Players.IsJoined || client.SpectatorChatSender != null) && client.Bootstrap != null &&
                !client.Control.WaitingForPlayers && Ui?.IsLoadingScreenActive != true)
            {
                chatHintShown = true;
                // The HUD console (/fps, /ping, /help) also uses chat in single-player.
                sink.ChatHint();
            }
            if (resultsAwaitingBootstrap && client.Bootstrap != null) OnResultsChanged();
            if (IsPaused != paused) ShowWaitingPlayers();
            if (client.Players.IsJoined && client.Roster.IdleBots != idleBots) ShowIdleBots();
            ShowNotifications();
            ShowAlarms();
            ShowPings();
            ShowEconomyReplies();
            ShowCommandRejections();
            ShowSquadResults();
        }

        internal void ResetTimeline()
        {
            lastEventSequence = 0;
            if (!visualEvents.IsEmptyIgnoreFilter)
                eventRestarts = visualEvents.GetSingleton<C3ClientEventTrackState>().Restarts;
            alarmReadyAt = 0;
            lastJumpEvent = 0;
            lastJumpAlarm = null;
            lastJumpExpiresAt = 0;
            pings.Clear();
            pingJump = null;
            PingsVersion++;
            ShowPings();
            defeated.Clear();
            connected = Array.Empty<bool>();
            surrendersIn = Array.Empty<uint>();
            droppedUntil = Array.Empty<double>();
            droppedNames = Array.Empty<string>();
            shownDropped.Clear();
            sink.PlayersDropped(shownDropped);
            rosterKnown = false;
            idleBots = default;
            shownEndsIn = null;
            sink.MatchEndsIn(null);
        }

        public void Dispose()
        {
            client.Control.ChatReceived -= OnChat;
            client.Control.ChatCleared -= sink.ChatCleared;
            client.Control.ChatRateLimited -= sink.ChatRateLimited;
            client.Control.PingReceived -= OnPing;
            client.Control.PingRateLimited -= sink.PingRateLimited;
            client.SpectatorChatReceived -= OnSpectatorChat;
            client.Control.CommandReplied -= sink.CommandReplied;
            client.Control.PausedChanged -= OnPausedChanged;
            client.Control.SpeedChanged -= OnSpeedChanged;
            client.Control.SpeedRejected -= OnSpeedRejected;
            client.Control.PauseRejected -= OnPauseRejected;
            sink.MatchEndsIn(null);
            sink.PlayersDropped(Array.Empty<(string, uint)>());
            client.Control.PauseHoldsChanged -= OnPauseStateChanged;
            client.Control.ServerBuildDiffers -= sink.ServerBuildDiffers;
            client.Control.RecordingTrouble -= sink.RecordingTrouble;
            process.Achievements.Unlocked -= sink.AchievementUnlocked;
            client.Players.RosterChanged -= OnRosterChanged;
            client.Players.ResultsChanged -= OnResultsChanged;
            if (client.State == WorldSessionState.Disposed) return;
            notifications.Dispose();
            economyReplies.Dispose();
            commandRejections.Dispose();
            squadResults.Dispose();
            clocks.Dispose();
            visualEvents.Dispose();
            localPlayers.Dispose();
            matchTimes.Dispose();
        }

        private void ShowMatchEnd()
        {
            uint? seconds = client.Control.SecondsUntilEnd;
            if (seconds == shownEndsIn) return;
            shownEndsIn = seconds;
            sink.MatchEndsIn(seconds);
        }

        private void ShowNotifications()
        {
            if (notifications.CalculateEntityCount() != 1) return;
            DynamicBuffer<C3Notification> received = client.World.EntityManager
                .GetBuffer<C3Notification>(notifications.GetSingletonEntity());
            double viewTick = clocks.TryGetSingleton(out C3ReplicaClock clock) && clock.IsSynchronized != 0
                ? clock.ViewTick
                : double.MaxValue;
            int shown = 0;
            // Held until the view shows the fact: a building is announced
            // when it is seen finished, not 125 ms earlier.
            while (shown < received.Length && received[shown].Tick <= viewTick)
            {
                C3Notification notification = received[shown++];
                sink.Notification(notification);
                if ((notification.Message is C3LogMessage.AlarmCaptured or C3LogMessage.AlarmCapture) &&
                    TryRaiseAlarm())
                {
                    lastJumpEvent = 0;
                    lastJumpAlarm = notification.Position;
                    lastJumpExpiresAt = EventSeconds(notification.Tick) + 3;
                    pingJump = null;
                    sink.Alarm(null);
                }
            }

            if (shown > 0) received.RemoveRange(0, shown);
        }

        // An attack on or by an object of this player off the screen, the
        // attacked side first; a healer raises none. The alarm logs its
        // message, marks the minimap at the object and sounds; one per
        // AlarmIntervalSeconds of the presented view's game time.
        private void ShowAlarms()
        {
            if (visualEvents.CalculateEntityCount() != 1 ||
                !localPlayers.TryGetSingleton(out C3LocalPlayer local) ||
                !TryGameTime(out double now)) return;
            EntityManager entities = client.World.EntityManager;
            Entity track = visualEvents.GetSingletonEntity();
            uint restarts = entities.GetComponentData<C3ClientEventTrackState>(track).Restarts;
            if (restarts != eventRestarts)
                ResetTimeline();

            DynamicBuffer<C3VisualEvent> events = entities.GetBuffer<C3VisualEvent>(track);
            if (events.Length == 0 || events[events.Length - 1].Value.Sequence <= lastEventSequence) return;
            replication ??= client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
            using NativeArray<C3VisualEvent> pending = events.ToNativeArray(Allocator.Temp);
            foreach (C3VisualEvent entry in pending)
            {
                C3ReplicatedEvent value = entry.Value;
                if (value.Sequence <= lastEventSequence) continue;
                lastEventSequence = value.Sequence;
                if (value.Kind is C3ReplicatedEventKind.ConstructionCompleted or C3ReplicatedEventKind.ResearchCompleted)
                {
                    if (TryOwnPosition(local, value.SourceEntityId, out _) &&
                        replication.TryGetEntity(value.SourceEntityId, out Entity subject) &&
                        (value.Kind == C3ReplicatedEventKind.ConstructionCompleted || IsMineOrTower(subject)))
                    {
                        lastJumpEvent = value.SourceEntityId;
                        lastJumpAlarm = null;
                        lastJumpExpiresAt = EventSeconds(value.Tick) + 3;
                        pingJump = null;
                    }
                    continue;
                }
                if (now < alarmReadyAt) continue;
                if (value.Kind != C3ReplicatedEventKind.AttackStarted ||
                    (C3WeaponKind)value.Data == C3WeaponKind.Heal) continue;
                C3LogMessage message;
                ulong own;
                if (TryOwnPosition(local, value.TargetEntityId, out float3 position))
                    (message, own) = (C3LogMessage.AlarmAttacked, value.TargetEntityId);
                else if (TryOwnPosition(local, value.SourceEntityId, out position))
                    (message, own) = (C3LogMessage.AlarmAttack, value.SourceEntityId);
                else
                    continue;
                if (OnScreen(position)) continue;
                alarmReadyAt = now + AlarmIntervalSeconds;
                sink.Log(message, new C3HudPlace(own, position));
                lastJumpEvent = 0;
                lastJumpAlarm = position;
                lastJumpExpiresAt = EventSeconds(value.Tick) + 3;
                pingJump = null;
                sink.Alarm(new Vector2(position.x, position.z));
            }
        }

        private double EventSeconds(ulong tick) => tick / (double)clocks.GetSingleton<C3ReplicaClock>().TicksPerSecond;

        private bool IsMineOrTower(Entity entity)
        {
            EntityManager entities = client.World.EntityManager;
            if (entities.HasComponent<C3MineAvailability>(entity)) return true;
            if (!entities.HasComponent<C3NationUnitIndex>(entity)) return false;
            var definition = entities.GetComponentData<C3NationUnitIndex>(entity);
            return definition.IsResolved && C3WorldCatalogAccess.Get(entities).NationUnits
                .DefinitionAt(definition.BlobArrayIndex - 1).Definition.Usage == C3ObjectUsage.Tower;
        }

        public bool TryLastEvent(out Entity entity, out Vector3 position)
        {
            entity = Entity.Null;
            position = default;
            if (pingJump is { } ping && RealClock() < pingJumpExpiresAt)
            {
                position = ping;
                return true;
            }
            if (!TryGameTime(out double now) || now >= lastJumpExpiresAt) return false;
            if (lastJumpAlarm.HasValue)
            {
                position = lastJumpAlarm.Value;
                return true;
            }
            if (lastJumpEvent == 0 || replication == null || !replication.TryGetEntity(lastJumpEvent, out entity)) return false;
            EntityManager entities = client.World.EntityManager;
            if (!entities.Exists(entity) || !entities.HasComponent<LocalTransform>(entity) ||
                !entities.HasComponent<C3Selected>(entity) ||
                entities.HasComponent<C3LifeState>(entity) && !entities.GetComponentData<C3LifeState>(entity).IsAlive)
                return false;
            position = entities.GetComponentData<LocalTransform>(entity).Position;
            return true;
        }

        // Where a feed line's place stands now: its object while it lives
        // and belongs to a side this view sees (a player's own sight, the
        // country a spectator watches, every side for one who watches all),
        // so following it shows nothing the fog hides; else where the fact
        // happened.
        public Vector3 PlaceNow(ulong entityId, Vector3 raised)
        {
            replication ??= client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
            EntityManager entities = client.World.EntityManager;
            if (entityId == 0 || replication == null || !localPlayers.TryGetSingleton(out C3LocalPlayer local) ||
                !replication.TryGetEntity(entityId, out Entity entity) || !entities.Exists(entity) ||
                !entities.HasComponent<WorldEntityOwner>(entity) || !entities.HasComponent<LocalTransform>(entity) ||
                entities.HasComponent<C3LifeState>(entity) && !entities.GetComponentData<C3LifeState>(entity).IsAlive)
                return raised;
            return local.Sight.IsEmpty || local.Sight.Contains(entities.GetComponentData<WorldEntityOwner>(entity).SlotId)
                ? entities.GetComponentData<LocalTransform>(entity).Position
                : raised;
        }

        private bool TryOwnPosition(in C3LocalPlayer local, ulong entityId, out float3 position)
        {
            position = default;
            EntityManager entities = client.World.EntityManager;
            if (entityId == 0 || replication == null || !replication.TryGetEntity(entityId, out Entity entity) ||
                !entities.Exists(entity) || !entities.HasComponent<WorldEntityOwner>(entity) ||
                !(client.Followed != null ? local.Sight : local.Controls)
                    .Contains(entities.GetComponentData<WorldEntityOwner>(entity).SlotId))
            {
                return false;
            }

            position = entities.GetComponentData<LocalTransform>(entity).Position;
            return true;
        }

        private bool OnScreen(float3 position)
        {
            Camera? camera = viewCamera != null ? viewCamera : Camera.main;
            if (camera == null) return false;
            Vector3 viewport = camera.WorldToViewportPoint(position);
            return viewport.z > 0f && viewport.x is >= 0f and <= 1f && viewport.y is >= 0f and <= 1f;
        }

        private bool TryGameTime(out double now)
        {
            now = 0;
            if (!clocks.TryGetSingleton(out C3ReplicaClock clock) || clock.TicksPerSecond == 0) return false;
            now = clock.ViewTick / clock.TicksPerSecond;
            return true;
        }

        // A capture alarms through the same hold.
        private bool TryRaiseAlarm()
        {
            if (!TryGameTime(out double now) || now < alarmReadyAt) return false;
            alarmReadyAt = now + AlarmIntervalSeconds;
            return true;
        }

        private void ShowEconomyReplies()
        {
            if (economyReplies.CalculateEntityCount() != 1) return;
            DynamicBuffer<C3EconomyCommandResult> results = client.World.EntityManager
                .GetBuffer<C3EconomyCommandResult>(economyReplies.GetSingletonEntity());
            foreach (C3EconomyCommandResult result in results) sink.ShowEconomyResult(result.Reason, result.Placement);
            if (results.Length > 0) Refused?.Invoke();
            results.Clear();
        }

        public void ShowEconomyResult(C3EconomyBlockReason reason, C3ConstructionPlacementResult placement) =>
            sink.ShowEconomyResult(reason, placement);

        private void ShowCommandRejections()
        {
            if (commandRejections.CalculateEntityCount() != 1) return;
            DynamicBuffer<C3CommandRejection> rejections = client.World.EntityManager
                .GetBuffer<C3CommandRejection>(commandRejections.GetSingletonEntity());
            foreach (C3CommandRejection rejection in rejections) sink.CommandRejected(rejection);
            if (rejections.Length > 0) Refused?.Invoke();

            rejections.Clear();
        }

        private void ShowSquadResults()
        {
            if (squadResults.CalculateEntityCount() != 1) return;
            DynamicBuffer<C3SquadCommandResult> results = client.World.EntityManager
                .GetBuffer<C3SquadCommandResult>(squadResults.GetSingletonEntity());
            foreach (C3SquadCommandResult result in results) sink.SquadResult(result.Result);

            results.Clear();
        }

        private void OnSpectatorChat(C3SpectatorChat message)
        {
            if (message.RateLimited)
            {
                sink.ChatRateLimited();
                return;
            }
            string time = TryGameTime(out double now) ? C3UI.Controls.Hud.C3HudChat.MatchTime(now) : string.Empty;
            string arrived = C3UI.Controls.Hud.C3HudChat.ClockTime(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).Tooltip;
            sink.Chat(text.StreamerNames.Display(message.Sender, settings.Current), null, message.Text,
                alliesOnly: false, time, arrived, notify: true);
        }

        // A ping from this player's team, or its own: a line in the HUD
        // naming its sender, a sound unless it is this player's own, and a
        // marker on the minimap and in the world that the camera jump key
        // goes to.
        private void OnPing(C3Ping ping)
        {
            // Under the Helpers rule Off a player gets no pings.
            if (process.Settings.HelpersOff) return;
            C3RosterView roster = client.Roster;
            if (ping.Player < 0 || ping.Player >= roster.Players.Count) return;
            C3RosterPlayer sender = roster.Players[ping.Player];
            Color colour = OwnerColour(sender) ?? Color.white;
            // A plan, or a HUD fact about no object, has no place to mark or
            // jump to: its line alone.
            if (ping.Ping.Plan || ping.Ping.Kind == C3PingKind.Info && ping.Ping.Subject == 0)
            {
                sink.Ping(text.StreamerNames.Display(sender.Name, settings.Current), colour, ping.Ping,
                    notify: client.Players.Player != ping.Player, PingCell(ping.Ping));
                return;
            }
            float2[] stroke = ping.Ping.Stroke;
            float2 point = ping.Ping.Point;
            if (ping.Ping.Kind == C3PingKind.Drawing)
            {
                // This player's own line is drawn here as it grows: its echo
                // changes nothing (ShowOwnDrawing).
                if (ping.Player == client.Players.Player && ownStrokes.Contains(ping.Ping.StrokeId)) return;
                Drawing(ping.Player, ping.Ping.StrokeId, ping.Ping.Offset, stroke, colour);
                return;
            }
            var minimapStroke = new Vector2[stroke.Length];
            for (int index = 0; index < stroke.Length; index++) minimapStroke[index] = MinimapPoint(stroke[index]);
            pings.Add(new C3PingMarker(ping.Player, ping.Ping.Point, colour, RealClock(), sink.PingIcon(ping.Ping),
                stroke, minimapStroke, ping.Ping.Kind is C3PingKind.Point or C3PingKind.Info ? ping.Ping.Subject : 0));
            PingsVersion++;
            lastJumpEvent = 0;
            lastJumpAlarm = null;
            lastJumpExpiresAt = 0;
            pingJump = new Vector3(ping.Ping.Point.x, 0, ping.Ping.Point.y);
            pingJumpExpiresAt = RealClock() + PingSeconds;
            ShowPings();
            sink.Ping(text.StreamerNames.Display(sender.Name, settings.Current), colour, ping.Ping,
                notify: client.Players.Player != ping.Player, PingCell(ping.Ping));
        }

        // The strokes this player drew here: their echoes come back.
        private readonly HashSet<uint> ownStrokes = new();

        // This player's line, whole as it grows, in world X/Z: one marker
        // from its first point, which its echo leaves alone.
        internal void ShowOwnDrawing(uint strokeId, float2[] stroke)
        {
            if (process.Settings.HelpersOff || stroke.Length == 0) return;
            C3RosterView roster = client.Roster;
            if (client.Players.Player is not { } self || self < 0 || self >= roster.Players.Count) return;
            ownStrokes.Add(strokeId);
            Drawing(self, strokeId, 0, stroke, OwnerColour(roster.Players[self]) ?? Color.white);
        }

        // A drawing grows into its stroke, chunk by chunk or point by point,
        // and lives from its last point: it moves to the back of the
        // markers. It shows on the minimap alone: no line, no sound.
        private void Drawing(int player, uint strokeId, uint offset, float2[] points, Color colour)
        {
            int index = pings.FindIndex(marker =>
                marker.Player == player && marker.Stroke.Length > 0 && marker.StrokeId == strokeId);
            float2[] known = index >= 0 ? pings[index].Stroke : Array.Empty<float2>();
            if (index >= 0) pings.RemoveAt(index);
            float2[] stroke = C3PingStrokes.Merge(known, offset, points);
            float2 point = Array.Find(stroke, C3PingStrokes.Known);
            var drawn = new Vector2[stroke.Length];
            for (int at = 0; at < stroke.Length; at++)
                drawn[at] = C3PingStrokes.Known(stroke[at]) ? MinimapPoint(stroke[at]) : new Vector2(float.NaN, float.NaN);
            pings.Add(new C3PingMarker(player, point, colour, RealClock(), string.Empty, stroke, drawn, strokeId: strokeId));
            PingsVersion++;
            if (index < 0)
            {
                lastJumpEvent = 0;
                lastJumpAlarm = null;
                lastJumpExpiresAt = 0;
                pingJump = new Vector3(point.x, 0, point.y);
            }
            pingJumpExpiresAt = RealClock() + PingSeconds;
            ShowPings();
        }

        // The unit control cell an action ping names, by its id, or the part
        // of the HUD a HUD fact's names, so a click on its line can outline
        // it; empty for a point.
        private static string PingCell(in C3PingSend ping)
        {
            if (ping.Kind == C3PingKind.Info) return ping.Item;
            if (ping.Kind != C3PingKind.Action) return string.Empty;
            string item = ping.Nation.Length > 0 ? ping.Nation + "/" + ping.Item : ping.Item;
            return ping.Action switch
            {
                C3PingAction.Build => "build:" + item,
                C3PingAction.Produce => "produce:" + item,
                C3PingAction.Research => "research:" + item,
                _ => ping.Item
            };
        }

        // 0..1 from the minimap's bottom left, over the map's longer side.
        private Vector2 MinimapPoint(float2 point)
        {
            if (client.Bootstrap is not { } bootstrap) return new Vector2(0.5f, 0.5f);
            float size = Mathf.Max(bootstrap.Blueprint.Terrain.Width, bootstrap.Blueprint.Terrain.Height);
            return new Vector2(Mathf.Clamp01(point.x / size + 0.5f), Mathf.Clamp01(point.y / size + 0.5f));
        }

        private void ShowPings()
        {
            double now = RealClock();
            int before = pings.Count;
            // Oldest first: the expired ones lead.
            int expired = 0;
            while (expired < pings.Count && now - pings[expired].Created >= PingSeconds) expired++;
            if (expired > 0)
            {
                pings.RemoveRange(0, expired);
                PingsVersion++;
            }
            if (pings.Count == 0 && before == 0 && shownPings.Count == 0) return;
            // A marker on an object follows it while this client holds it;
            // otherwise it stays where the object was seen.
            replication ??= client.World.GetExistingSystemManaged<C3ClientReplicationReceiveSystem>();
            EntityManager entities = client.World.EntityManager;
            for (int index = 0; index < pings.Count; index++)
            {
                if (pings[index].Subject == 0 || replication == null ||
                    !replication.TryGetEntity(pings[index].Subject, out Entity held) || !entities.Exists(held) ||
                    !entities.HasComponent<LocalTransform>(held)) continue;
                pings[index] = pings[index].At(entities.GetComponentData<LocalTransform>(held).Position.xz);
            }
            shownPings.Clear();
            foreach (C3PingMarker ping in pings)
                shownPings.Add(new C3UI.Screens.UnitControl.C3MinimapPing(MinimapPoint(ping.Point), ping.Colour,
                    (float)((now - ping.Created) / PingSeconds), ping.MinimapStroke));
            sink.ShowPings(shownPings);
        }

        private void OnChat(int player, string text, bool alliesOnly) =>
            ShowChat(player, text, alliesOnly, notify: !client.Control.RestoringChat && client.Players.Player != player);

        private void ShowChat(int player, string text, bool alliesOnly, bool notify)
        {
            if (player == C3Chat.ServerSender)
            {
                sink.ServerChat(text);
                return;
            }

            C3RosterView roster = client.Roster;
            if (player < 0 || player >= roster.Players.Count) return;
            C3RosterPlayer sender = roster.Players[player];
            // The match time since its start, so a replay shows the same; the
            // tooltip keeps the wall-clock moment the line arrived.
            string time = TryGameTime(out double now) ? C3UI.Controls.Hud.C3HudChat.MatchTime(now) : string.Empty;
            string arrived = C3UI.Controls.Hud.C3HudChat.ClockTime(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).Tooltip;
            sink.Chat(this.text.StreamerNames.Display(sender.Name, settings.Current), OwnerColour(sender), text, alliesOnly, time,
                arrived, notify);
        }

        // The colour of the country the sender plays (its first controlled
        // slot); a spectator has none.
        private Color? OwnerColour(in C3RosterPlayer player)
        {
            PlayerSlotId slot = player.Controls.Primary;
            if (slot.IsValid && client.Bootstrap is { } bootstrap)
            {
                foreach (WorldParticipant participant in bootstrap.Blueprint.Participants)
                {
                    if (participant.SlotId == slot) return ColorOf(participant.Color);
                }
            }

            return null;
        }

        private void OnPausedChanged(bool _) => OnPauseStateChanged();

        private bool HasNoticeHold => (client.Control.Holds & (C3PauseHolds.Player | C3PauseHolds.Drop)) != 0;

        private void OnPauseStateChanged()
        {
            bool noticeHold = HasNoticeHold;
            bool announcePause = noticeHold && !hadNoticeHold;
            hadNoticeHold = noticeHold;
            bool waited = waiting;
            ShowWaitingPlayers();
            if (Replaying || waiting) return;
            // The start hold can leave a pause in force without a notice.
            if (waited)
            {
                resumeNoticePending = noticeHold;
                return;
            }

            bool paused = client.Control.IsPaused;
            // A player can pause while the interface already holds the
            // match. The resume notice waits until the match runs again.
            if (paused ? !announcePause : !resumeNoticePending) return;

            resumeNoticePending = paused;
            C3RosterPlayer? player = client.Control.PausedBy is { } by && by < client.Roster.Players.Count
                ? client.Roster.Players[by] : null;
            sink.PauseChanged(paused,
                player is { } named ? text.StreamerNames.Display(named.Name, settings.Current) : null,
                player is { } owner ? OwnerColour(owner) : null,
                paused ? client.Control.ResumesAt != null : client.Control.ResumedAutomatically);
        }

        private void OnPauseRejected(uint wait) =>
            sink.PauseRejected(wait, client.Control.PauseRule == C3PauseRule.Off);

        private void RememberResults()
        {
            foreach (C3PlayerResultEntry entry in client.Players.Results)
                if (entry.Result is C3PlayerResult.Defeated or C3PlayerResult.Surrendered)
                    defeated.Add(entry.Slot.Value);
        }

        private void OnResultsChanged()
        {
            var bootstrap = client.Bootstrap;
            resultsAwaitingBootstrap = bootstrap == null;
            if (bootstrap == null) return;
            foreach (C3PlayerResultEntry entry in client.Players.Results)
            {
                if (entry.Result is not (C3PlayerResult.Defeated or C3PlayerResult.Surrendered) ||
                    !defeated.Add(entry.Slot.Value)) continue;
                foreach (WorldParticipant participant in bootstrap.Blueprint.Participants)
                {
                    if (participant.SlotId != entry.Slot) continue;
                    string? sideName = null;
                    if (missionSideNames != null && !missionSideNames.TryGetValue(participant.SlotId.Value, out sideName))
                        break;
                    string name = !string.IsNullOrEmpty(sideName)
                        ? sideName
                        : text.PlayerName(client.Roster, entry.Slot, participant.DisplayName, settings.Current);
                    sink.PlayerDefeated(name, ColorOf(participant.Color));
                    break;
                }
            }
        }

        // The original lists the human players, spectators not.
        private void ShowWaitingPlayers()
        {
            paused = IsPaused;
            waiting = client.Control.WaitingForPlayers;
            if (!waiting)
            {
                ShowPausePaper();
                return;
            }

            // The paper shows once this client hid its loading screen, so it
            // counts itself loaded before the server's roster says so: a
            // local match never shows the paper.
            var players = new List<(string Name, bool Joined)>();
            IReadOnlyList<C3RosterPlayer> roster = client.Roster.Players;
            for (int index = 0; index < roster.Count; index++)
            {
                if (roster[index].Kind == C3PlayerKind.Human)
                    players.Add((text.StreamerNames.Display(roster[index].Name, settings.Current), roster[index].Loaded || index == client.Players.Player));
            }

            sink.WaitingPlayers(players.TrueForAll(player => player.Joined) ? null : players);
        }

        // A mission dialog holds the world without a Pause paper of its own.
        private bool SilentHold =>
            client.Control.IsPaused && !client.Control.WaitingForPlayers &&
            (client.Control.Holds is C3PauseHolds.None or C3PauseHolds.MissionDialog ||
             client.Control.Holds.HasFlag(C3PauseHolds.Editing));

        private bool IsPaused => !Replaying && !SilentHold &&
            (client.Control.IsPaused ||
            matchTimes.TryGetSingleton(out C3MatchTime time) && time.IsPaused != 0 && time.IsEditing == 0);

        // The original's paper shows while the match is paused, by anyone: a
        // match of several humans names who paused it, a single player's says
        // Pause.
        private void ShowPausePaper()
        {
            if (!paused)
            {
                sink.PausePaper(false, null, null);
                return;
            }

            IReadOnlyList<C3RosterPlayer> roster = client.Roster.Players;
            bool several = roster.Count(player => player.Kind == C3PlayerKind.Human) > 1;
            sink.PausePaper(true, several && client.Control.PausedBy is { } by && by < roster.Count
                ? text.StreamerNames.Display(roster[by].Name, settings.Current) : null, client.Control.ResumesAt);
        }

        private void OnSpeedChanged(float speed) => sink.SpeedChanged(speed);
        private void OnSpeedRejected(C3SetSpeedRejectReason reason) => sink.SpeedRejected(reason);

        // The original logs a player leaving; joining is this project's notice.
        private void OnRosterChanged()
        {
            C3RosterView roster = client.Roster;
            if (!client.Players.IsJoined) return;
            int count = roster.Players.Count;
            bool known = rosterKnown && connected.Length == count;
            double now = AdvanceDropClock();
            var until = new double[count];
            var names = new string[count];
            for (int index = 0; index < count; index++)
            {
                C3RosterPlayer player = roster.Players[index];
                names[index] = text.StreamerNames.Display(player.Name, settings.Current);
                bool wasDropped = known && surrendersIn[index] > 0;
                // The server sends the time left whenever it changes how it
                // runs, so an unchanged value keeps the local deadline.
                until[index] = !IsDropped(player) ? double.NaN
                    : wasDropped && surrendersIn[index] == player.SurrendersIn ? droppedUntil[index]
                    : now + player.SurrendersIn;
                if (!known || index == client.Players.Player) continue;
                // A dropped player shows its own line until it is back or gone.
                if (wasDropped ? !IsDropped(player)
                    : player.Connected != connected[index] && (player.Connected || !IsDropped(player)))
                    sink.ConnectionChanged(names[index], player.Connected);
            }

            int? newHost = null;
            for (int index = 0; index < count && newHost == null; index++)
                if (roster.Players[index].IsHost) newHost = index;
            // Every way the role passes (Requirement:
            // the controller) shows once; the first roster names the host as
            // it started.
            if (known && newHost is int named && named != host)
                sink.HostChanged(names[named], OwnerColour(roster.Players[named]));
            host = newHost;

            connected = new bool[count];
            surrendersIn = new uint[count];
            for (int index = 0; index < count; index++)
                (connected[index], surrendersIn[index]) = (roster.Players[index].Connected, roster.Players[index].SurrendersIn);
            droppedUntil = until;
            droppedNames = names;
            rosterKnown = true;
            ShowDropped();
            ShowIdleBots();
            ShowWaitingPlayers();
        }

        // Runs at the server's rate, which the server's time left corrects
        // whenever it changes.
        private double AdvanceDropClock()
        {
            double real = Time.realtimeSinceStartupAsDouble;
            IReadOnlyList<C3RosterPlayer> players = client.Roster.Players;
            bool anyonePlaying = false;
            for (int index = 0; index < players.Count && !anyonePlaying; index++)
                anyonePlaying = players[index].Connected && players[index].Kind == C3PlayerKind.Human &&
                    !players[index].Controls.IsEmpty && !C3PlayerResults.AllLost(client.Players.Results, players[index].Controls);
            double rate = C3AbsenceClock.Rate(client.Control.WaitingForPlayers, client.Control.IsPaused,
                client.Control.Holds, anyonePlaying, client.Control.Speed);
            if (!double.IsNaN(dropClockAt)) dropClock += Math.Max(0, real - dropClockAt) * rate;
            dropClockAt = real;
            return dropClock;
        }

        // A player that keeps its seat for a rejoin and counts down to its
        // surrender, until it is back and has loaded.
        internal static bool IsDropped(in C3RosterPlayer player) => player.SurrendersIn > 0;

        // One line per other dropped player; none during the start hold,
        // whose paper lists who it waits for.
        private void ShowDropped()
        {
            droppedLines.Clear();
            double now = dropNow = AdvanceDropClock();
            if (!client.Control.WaitingForPlayers)
            {
                for (int index = 0; index < droppedUntil.Length; index++)
                {
                    if (double.IsNaN(droppedUntil[index]) || index == client.Players.Player) continue;
                    droppedLines.Add((droppedNames[index], (uint)Math.Max(0, Math.Ceiling(droppedUntil[index] - now))));
                }
            }

            if (droppedLines.SequenceEqual(shownDropped)) return;
            shownDropped.Clear();
            shownDropped.AddRange(droppedLines);
            sink.PlayersDropped(shownDropped);
        }

        // Every AI country whose bot stopped or never started, once.
        private void ShowIdleBots()
        {
            C3RosterView roster = client.Roster;
            if (client.Bootstrap is not { } bootstrap || roster.IdleBots == idleBots) return;
            foreach (C3RosterCountry country in roster.Countries)
            {
                if (country.Bot == null || !roster.IdleBots.Contains(country.Slot) || idleBots.Contains(country.Slot))
                    continue;
                foreach (WorldParticipant participant in bootstrap.Blueprint.Participants)
                {
                    if (participant.SlotId != country.Slot) continue;
                    sink.BotIdle(text.PlayerName(roster, country.Slot, participant.DisplayName, settings.Current),
                        ColorOf(participant.Color));
                }
            }

            idleBots = roster.IdleBots;
        }
    }
}
