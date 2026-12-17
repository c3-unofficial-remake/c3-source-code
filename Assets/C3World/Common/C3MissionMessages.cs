// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Mathematics;

namespace C3World
{
    public readonly struct C3MissionCheckpointLoad
    {
        public C3MissionCheckpointLoad(ulong tick) => Tick = tick;
        public ulong Tick { get; }
    }

    public readonly struct C3MissionObjectiveView
    {
        public C3MissionObjectiveView(int index, string langTable, string langKey, bool done, float gameTime)
        {
            Index = index;
            LangTable = langTable ?? string.Empty;
            LangKey = langKey ?? string.Empty;
            Done = done;
            GameTime = gameTime;
        }

        public int Index { get; }
        public string LangTable { get; }
        public string LangKey { get; }
        public bool Done { get; }
        public float GameTime { get; }
    }

    public readonly struct C3MissionMarkerView
    {
        public C3MissionMarkerView(
            int markerId,
            int markerKind,
            string markerProp,
            float2 position,
            WorldEntityId entityId)
        {
            MarkerId = markerId;
            MarkerKind = markerKind;
            MarkerProp = markerProp ?? string.Empty;
            Position = position;
            EntityId = entityId;
        }

        public int MarkerId { get; }
        public int MarkerKind { get; }
        public string MarkerProp { get; }
        public float2 Position { get; }
        // Non-zero when attached to a live entity; zero for a static zone marker.
        public WorldEntityId EntityId { get; }
    }

    public readonly struct C3MissionRevealView
    {
        public C3MissionRevealView(float2 center, float radius)
        {
            Center = center;
            Radius = radius;
        }

        public float2 Center { get; }
        public float Radius { get; }
    }

    // Server to client: visible objectives, active world/minimap markers, revealed
    // areas and unplayable mission entities.
    public sealed class C3MissionStateMessage
    {
        public C3MissionStateMessage(
            string defaultLangTable,
            IReadOnlyList<C3MissionObjectiveView> objectives,
            IReadOnlyList<C3MissionMarkerView> markers,
            IReadOnlyList<C3MissionRevealView>? reveals = null,
            IReadOnlyList<WorldEntityId>? unplayableEntities = null,
            string missionId = "", int difficulty = -1)
        {
            DefaultLangTable = defaultLangTable ?? string.Empty;
            MissionId = missionId;
            Difficulty = difficulty;
            Objectives = objectives ?? Array.Empty<C3MissionObjectiveView>();
            Markers = markers ?? Array.Empty<C3MissionMarkerView>();
            Reveals = reveals ?? Array.Empty<C3MissionRevealView>();
            UnplayableEntities = unplayableEntities ?? Array.Empty<WorldEntityId>();
        }

        public string DefaultLangTable { get; }
        public string MissionId { get; }
        public int Difficulty { get; }
        public IReadOnlyList<C3MissionObjectiveView> Objectives { get; }
        public IReadOnlyList<C3MissionMarkerView> Markers { get; }
        public IReadOnlyList<C3MissionRevealView> Reveals { get; }
        public IReadOnlyList<WorldEntityId> UnplayableEntities { get; }
    }

    public readonly struct C3MissionDialogAnswer
    {
        public C3MissionDialogAnswer(int resultIndex, string langTable, string langKey, bool enabled = true)
        {
            ResultIndex = resultIndex;
            Enabled = enabled;
            LangTable = langTable ?? string.Empty;
            LangKey = langKey ?? string.Empty;
        }

        public bool Enabled { get; }
        public int ResultIndex { get; }
        public string LangTable { get; }
        public string LangKey { get; }
    }

    // Server to client: open or close a mission query dialog.
    public sealed class C3MissionDialogMessage
    {
        public static C3MissionDialogMessage Closed() =>
            new(false, -1, string.Empty, string.Empty, string.Empty, false, Array.Empty<C3MissionDialogAnswer>());

        public C3MissionDialogMessage(
            bool open,
            int queryIndex,
            string langTable,
            string langKey,
            string portraitMaterial,
            bool paused,
            IReadOnlyList<C3MissionDialogAnswer> answers,
            ulong serverTick = 0)
        {
            Open = open;
            QueryIndex = queryIndex;
            LangTable = langTable ?? string.Empty;
            LangKey = langKey ?? string.Empty;
            PortraitMaterial = portraitMaterial ?? string.Empty;
            Paused = paused;
            Answers = answers ?? Array.Empty<C3MissionDialogAnswer>();
            ServerTick = serverTick;
        }

        public bool Open { get; }
        public int QueryIndex { get; }
        public string LangTable { get; }
        public string LangKey { get; }
        public string PortraitMaterial { get; }
        public bool Paused { get; }
        public IReadOnlyList<C3MissionDialogAnswer> Answers { get; }
        public ulong ServerTick { get; }
    }

    // Client to server: player selected an answer in the open mission dialog.
    public readonly struct C3MissionDialogReply
    {
        public C3MissionDialogReply(int queryIndex, int resultIndex)
        {
            QueryIndex = queryIndex;
            ResultIndex = resultIndex;
        }

        public int QueryIndex { get; }
        public int ResultIndex { get; }
    }

    // Server to client: move camera to a world XZ position over a duration.
    public readonly struct C3MissionCameraMoveMessage
    {
        public C3MissionCameraMoveMessage(float2 targetPosition, float durationSeconds)
        {
            TargetPosition = targetPosition;
            DurationSeconds = durationSeconds;
        }

        public float2 TargetPosition { get; }
        public float DurationSeconds { get; }
    }

    // Server to client: replace or append to the local player's unit selection.
    public sealed class C3MissionSelectionMessage
    {
        public C3MissionSelectionMessage(bool clearFirst, IReadOnlyList<WorldEntityId> entities)
        {
            ClearFirst = clearFirst;
            Entities = entities ?? Array.Empty<WorldEntityId>();
        }

        public bool ClearFirst { get; }
        public IReadOnlyList<WorldEntityId> Entities { get; }
    }

    internal static class C3MissionMessageCodec
    {
        // Wider than any map: a client's fog stamps the disk cell by cell.
        private const float MaxRevealRadius = 4096f;

        private const int MaxObjectives = 256;
        private const int MaxMarkers = 2048;
        private const int MaxAnswers = 16;
        private const int MaxSelection = 16384;
        private const int MaxStringBytes = 512;

        public static byte[] CheckpointLoadPacket(ulong tick) => C3NetworkProtocol.Packet(
            C3NetworkPacketKind.MissionCheckpointLoad, (ref C3WireWriter writer) => writer.WriteVarUInt64(tick));

        public static C3MissionCheckpointLoad UnmarshalCheckpointLoad(ref C3WireReader reader)
        {
            var request = new C3MissionCheckpointLoad(reader.ReadVarUInt64());
            reader.EnsureComplete();
            return request;
        }

        public static byte[] StatePacket(C3MissionStateMessage message) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MissionState, message, MarshalState, 256);

        public static void MarshalState(in C3MissionStateMessage message, ref C3WireWriter writer)
        {
            writer.WriteClippedString(message.DefaultLangTable, MaxStringBytes);
            writer.WriteClippedString(message.MissionId, MaxStringBytes);
            writer.WriteVarInt32(message.Difficulty);
            writer.WriteVarUInt32(checked((uint)message.Objectives.Count));
            for (int index = 0; index < message.Objectives.Count; index++)
            {
                C3MissionObjectiveView item = message.Objectives[index];
                writer.WriteVarInt32(item.Index);
                writer.WriteClippedString(item.LangTable, MaxStringBytes);
                writer.WriteClippedString(item.LangKey, MaxStringBytes);
                writer.WriteBoolean(item.Done);
                writer.WriteFloat(item.GameTime);
            }
            writer.WriteVarUInt32(checked((uint)message.Markers.Count));
            for (int index = 0; index < message.Markers.Count; index++)
            {
                C3MissionMarkerView item = message.Markers[index];
                writer.WriteVarInt32(item.MarkerId);
                writer.WriteVarInt32(item.MarkerKind);
                writer.WriteClippedString(item.MarkerProp, MaxStringBytes);
                writer.WriteFloat2(item.Position);
                writer.WriteVarUInt64(item.EntityId.Value);
            }
            writer.WriteVarUInt32(checked((uint)message.Reveals.Count));
            for (int index = 0; index < message.Reveals.Count; index++)
            {
                writer.WriteFloat2(message.Reveals[index].Center);
                writer.WriteFloat(message.Reveals[index].Radius);
            }
            writer.WriteVarUInt32(checked((uint)message.UnplayableEntities.Count));
            for (int index = 0; index < message.UnplayableEntities.Count; index++)
            {
                writer.WriteVarUInt64(message.UnplayableEntities[index].Value);
            }
        }

        public static C3MissionStateMessage UnmarshalState(ref C3WireReader reader)
        {
            string defaultLangTable = reader.ReadString(MaxStringBytes);
            string missionId = reader.ReadString(MaxStringBytes);
            int difficulty = reader.ReadVarInt32();
            if (difficulty is < -1 or > 4) throw new C3WireFormatException("Invalid mission difficulty.");
            uint objectiveCount = reader.ReadVarUInt32();
            if (objectiveCount > MaxObjectives)
                throw new C3WireFormatException("Too many mission objectives.");
            var objectives = new C3MissionObjectiveView[objectiveCount];
            for (int index = 0; index < objectives.Length; index++)
            {
                int objIndex = reader.ReadVarInt32();
                string langTable = reader.ReadString(MaxStringBytes);
                string langKey = reader.ReadString(MaxStringBytes);
                bool done = reader.ReadBoolean();
                float gameTime = reader.ReadFloat();
                objectives[index] = new C3MissionObjectiveView(objIndex, langTable, langKey, done, gameTime);
            }
            uint markerCount = reader.ReadVarUInt32();
            if (markerCount > MaxMarkers)
                throw new C3WireFormatException("Too many mission markers.");
            var markers = new C3MissionMarkerView[markerCount];
            for (int index = 0; index < markers.Length; index++)
            {
                int markerId = reader.ReadVarInt32();
                int markerKind = reader.ReadVarInt32();
                string markerProp = reader.ReadString(MaxStringBytes);
                float2 position = reader.ReadFloat2();
                ulong entityId = reader.ReadVarUInt64();
                markers[index] = new C3MissionMarkerView(markerId, markerKind, markerProp, position,
                    entityId == 0 ? default : new WorldEntityId(entityId));
            }
            uint revealCount = reader.ReadVarUInt32();
            if (revealCount > MaxMarkers)
                throw new C3WireFormatException("Too many mission reveals.");
            var reveals = new C3MissionRevealView[revealCount];
            for (int index = 0; index < reveals.Length; index++)
            {
                float2 center = reader.ReadFloat2();
                float radius = reader.ReadFloat();
                if (!math.all(math.isfinite(center)) || !(radius >= 0f && radius <= MaxRevealRadius))
                    throw new C3WireFormatException("Invalid mission reveal.");
                reveals[index] = new C3MissionRevealView(center, radius);
            }
            uint unplayableCount = reader.ReadVarUInt32();
            if (unplayableCount > MaxSelection)
                throw new C3WireFormatException("Too many unplayable mission entities.");
            var unplayable = new WorldEntityId[unplayableCount];
            for (int index = 0; index < unplayable.Length; index++)
            {
                unplayable[index] = new WorldEntityId(reader.ReadVarUInt64());
            }
            reader.EnsureComplete();
            return new C3MissionStateMessage(defaultLangTable, objectives, markers, reveals, unplayable, missionId, difficulty);
        }

        public static byte[] DialogPacket(C3MissionDialogMessage message) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MissionDialog, message, MarshalDialog, 256);

        public static void MarshalDialog(in C3MissionDialogMessage message, ref C3WireWriter writer)
        {
            writer.WriteBoolean(message.Open);
            writer.WriteVarInt32(message.QueryIndex);
            writer.WriteClippedString(message.LangTable, MaxStringBytes);
            writer.WriteClippedString(message.LangKey, MaxStringBytes);
            writer.WriteClippedString(message.PortraitMaterial, MaxStringBytes);
            writer.WriteBoolean(message.Paused);
            writer.WriteVarUInt64(message.ServerTick);
            writer.WriteVarUInt32(checked((uint)message.Answers.Count));
            for (int index = 0; index < message.Answers.Count; index++)
            {
                C3MissionDialogAnswer answer = message.Answers[index];
                writer.WriteVarInt32(answer.ResultIndex);
                writer.WriteBoolean(answer.Enabled);
                writer.WriteClippedString(answer.LangTable, MaxStringBytes);
                writer.WriteClippedString(answer.LangKey, MaxStringBytes);
            }
        }

        public static C3MissionDialogMessage UnmarshalDialog(ref C3WireReader reader)
        {
            bool open = reader.ReadBoolean();
            int queryIndex = reader.ReadVarInt32();
            string langTable = reader.ReadString(MaxStringBytes);
            string langKey = reader.ReadString(MaxStringBytes);
            string portrait = reader.ReadString(MaxStringBytes);
            bool paused = reader.ReadBoolean();
            ulong serverTick = reader.ReadVarUInt64();
            uint count = reader.ReadVarUInt32();
            if (count > MaxAnswers)
                throw new C3WireFormatException("Too many mission dialog answers.");
            var answers = new C3MissionDialogAnswer[count];
            for (int index = 0; index < answers.Length; index++)
            {
                int resultIndex = reader.ReadVarInt32();
                bool enabled = reader.ReadBoolean();
                string answerTable = reader.ReadString(MaxStringBytes);
                string answerKey = reader.ReadString(MaxStringBytes);
                answers[index] = new C3MissionDialogAnswer(resultIndex, answerTable, answerKey, enabled);
            }
            reader.EnsureComplete();
            return new C3MissionDialogMessage(open, queryIndex, langTable, langKey, portrait, paused, answers, serverTick);
        }

        public static byte[] DialogReplyPacket(in C3MissionDialogReply reply) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MissionDialogReply, reply, MarshalDialogReply, 16);

        public static void MarshalDialogReply(in C3MissionDialogReply reply, ref C3WireWriter writer)
        {
            writer.WriteVarInt32(reply.QueryIndex);
            writer.WriteVarInt32(reply.ResultIndex);
        }

        public static C3MissionDialogReply UnmarshalDialogReply(ref C3WireReader reader)
        {
            int queryIndex = reader.ReadVarInt32();
            int resultIndex = reader.ReadVarInt32();
            reader.EnsureComplete();
            return new C3MissionDialogReply(queryIndex, resultIndex);
        }

        public static byte[] CameraMovePacket(in C3MissionCameraMoveMessage message) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MissionCameraMove, message, MarshalCameraMove, 24);

        public static void MarshalCameraMove(in C3MissionCameraMoveMessage message, ref C3WireWriter writer)
        {
            writer.WriteFloat2(message.TargetPosition);
            writer.WriteFloat(message.DurationSeconds);
        }

        public static C3MissionCameraMoveMessage UnmarshalCameraMove(ref C3WireReader reader)
        {
            float2 position = reader.ReadFloat2();
            float duration = reader.ReadFloat();
            reader.EnsureComplete();
            return new C3MissionCameraMoveMessage(position, duration);
        }

        public static byte[] SelectionPacket(C3MissionSelectionMessage message) =>
            C3NetworkProtocol.Packet(C3NetworkPacketKind.MissionSelection, message, MarshalSelection, 128);

        public static void MarshalSelection(in C3MissionSelectionMessage message, ref C3WireWriter writer)
        {
            writer.WriteBoolean(message.ClearFirst);
            writer.WriteVarUInt32(checked((uint)message.Entities.Count));
            for (int index = 0; index < message.Entities.Count; index++)
            {
                writer.WriteVarUInt64(message.Entities[index].Value);
            }
        }

        public static C3MissionSelectionMessage UnmarshalSelection(ref C3WireReader reader)
        {
            bool clearFirst = reader.ReadBoolean();
            uint count = reader.ReadVarUInt32();
            if (count > MaxSelection)
                throw new C3WireFormatException("Too many mission selection entities.");
            var entities = new WorldEntityId[count];
            for (int index = 0; index < entities.Length; index++)
            {
                entities[index] = new WorldEntityId(reader.ReadVarUInt64());
            }
            reader.EnsureComplete();
            return new C3MissionSelectionMessage(clearFirst, entities);
        }
    }
}
