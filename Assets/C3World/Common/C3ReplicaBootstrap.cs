// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Mathematics;

namespace C3World
{
    public sealed class C3ReplicaBootstrap
    {
        private const int MaximumCatalogEntries = 1_000_000;
        private const int MaximumCatalogKeyBytes = 4 * 1024;
        private const int MaximumParticipants = 1_024;
        private const int MaximumParticipantNameBytes = 4 * 1024;
        private const int MaximumTerrainCells = 16 * 1024 * 1024;
        private const int MaximumNavigationCells = 64 * 1024 * 1024;
        private const int MaximumObstacleOwners = 1_000_000;
        private const int MaximumObstacleCells = 1_000_000;

        internal C3ReplicaBootstrap(
            NamedIdCatalog catalog,
            CanonicalWorldBlueprint blueprint,
            C3ResourceTransferRule resourceTransfers,
            IReadOnlyList<C3ReplicaNavigationObstacleOwner> obstacleOwners, ulong peaceEndTick, bool cheats = false,
            bool paidWalls = false, C3VictoryRule victory = C3VictoryRule.Elimination, ulong timeLimitEndTick = 0,
            C3DownloadRule downloads = C3DownloadRule.Host, bool helpers = true, bool forbidUnreachableConstruction = false,
            bool patrol = false)
        {
            Catalog = catalog;
            Blueprint = blueprint;
            ResourceTransfers = resourceTransfers;
            PeaceEndTick = peaceEndTick;
            Cheats = cheats;
            PaidWalls = paidWalls;
            Victory = victory;
            TimeLimitEndTick = timeLimitEndTick;
            Downloads = downloads;
            Helpers = helpers;
            UnreachableConstructionForbidden = forbidUnreachableConstruction;
            Patrol = patrol;

            C3ReplicaNavigationObstacleOwner[] copy =
                new C3ReplicaNavigationObstacleOwner[obstacleOwners.Count];
            for (int index = 0; index < copy.Length; index++)
            {
                copy[index] = obstacleOwners[index] ??
                    throw new ArgumentException(
                        $"Obstacle owner {index} is null.",
                        nameof(obstacleOwners));
            }

            ObstacleOwners = Array.AsReadOnly(copy);
        }

        public NamedIdCatalog Catalog { get; }
        public CanonicalWorldBlueprint Blueprint { get; }
        // The match rule the Send resources dialog follows.
        public C3ResourceTransferRule ResourceTransfers { get; }
        public ulong PeaceEndTick { get; }
        public bool Cheats { get; }
        // The wall ghost marks the pieces past what the player can pay for.
        public bool PaidWalls { get; }
        // The HUD counts down to the time limit; zero without one.
        public C3VictoryRule Victory { get; }
        public ulong TimeLimitEndTick { get; }
        // Who may download the replay and the save (C3MatchDownloads).
        public C3DownloadRule Downloads { get; }
        // The Helpers rule: whether the players may use the interface
        // helpers (C3Settings.HelpersOff).
        public bool Helpers { get; }
        // The construction ghosts refuse what no selected builder can reach.
        public bool UnreachableConstructionForbidden { get; }
        public bool Patrol { get; }
        internal IReadOnlyList<C3ReplicaNavigationObstacleOwner> ObstacleOwners
        {
            get;
        }

        // The match catalog goes first: participants' countries and every
        // later record are numbered by it (C3CatalogWire).
        internal void Marshal(ref C3WireWriter writer, C3WorldCatalogs catalogs)
        {
            catalogs.Match.Marshal(ref writer);
            WriteCatalog(ref writer, Catalog);
            writer.WriteVarUInt32(Blueprint.Timing.SimulationTicksPerSecond);
            writer.WriteVarUInt32(Blueprint.Timing.SnapshotsPerSecond);
            WriteTerrain(ref writer, Blueprint.Terrain);
            WriteEnvironment(ref writer, Blueprint.Environment);
            writer.WriteVarUInt32(checked((uint)Blueprint.Participants.Count));
            foreach (WorldParticipant participant in Blueprint.Participants)
            {
                writer.WriteVarUInt32(participant.SlotId.Value);
                writer.WriteString(participant.DisplayName);
                C3CatalogWire.WriteCountry(ref writer, catalogs, participant.CountrySid);
                writer.WriteByte(participant.Team);
                writer.WriteByte(participant.Color);
            }

            writer.WriteByte((byte)ResourceTransfers);
            WriteObstacleOwners(ref writer, ObstacleOwners);
            writer.WriteVarUInt64(PeaceEndTick);
            writer.WriteBoolean(Cheats);
            writer.WriteBoolean(PaidWalls);
            writer.WriteByte((byte)Victory);
            writer.WriteVarUInt64(TimeLimitEndTick);
            writer.WriteByte((byte)Downloads);
            writer.WriteBoolean(Helpers);
            writer.WriteBoolean(UnreachableConstructionForbidden);
            writer.WriteBoolean(Patrol);
        }

        internal static C3ReplicaBootstrap Unmarshal(ref C3WireReader reader, C3WorldCatalogs catalogs)
        {
            try
            {
                // The receiver's world and presentation were built in its own
                // numbering, which every supported join, continue and replay
                // shares with the match: one that differs is refused, never
                // renumbered under what is already keyed by it.
                C3SidTable sids = C3MatchCatalog.Unmarshal(ref reader);
                try
                {
                    if (!ReferenceEquals(catalogs.Numbered(sids), catalogs))
                        throw new C3WireFormatException(
                            "The match numbers its catalog otherwise than this client: it runs another export.");
                }
                catch (System.IO.InvalidDataException exception)
                {
                    throw new C3WireFormatException(exception.Message, exception);
                }

                return ReadPayload(ref reader, catalogs.Match.Country);
            }
            catch (C3WireFormatException)
            {
                throw;
            }
            catch (Exception exception) when (
                exception is ArgumentException or OverflowException)
            {
                throw new C3WireFormatException(
                    "The replica bootstrap is invalid.",
                    exception);
            }
        }

        internal static void ValidateRecording(byte[] bootstrap, WorldTerrainBlueprint terrain, C3SidTable recorded)
        {
            C3WireReader reader = new(bootstrap);
            C3SidTable sids = C3MatchCatalog.Unmarshal(ref reader);
            if (!sids.Definitions.SequenceEqual(recorded.Definitions.Take(sids.Definitions.Count)) ||
                !sids.Research.SequenceEqual(recorded.Research.Take(sids.Research.Count)) ||
                !sids.Countries.SequenceEqual(recorded.Countries.Take(sids.Countries.Count), StringComparer.OrdinalIgnoreCase))
                throw new C3WireFormatException("The replay bootstrap numbers its catalog differently from the recording.");
            string Country(uint index) => index < sids.Countries.Count
                ? sids.Countries[(int)index]
                : throw new C3WireFormatException("The country identity is unknown.");
            ReadPayload(ref reader, Country, terrain);
            reader.EnsureComplete();
        }

        private static C3ReplicaBootstrap ReadPayload(ref C3WireReader reader, Func<uint, string> country,
            WorldTerrainBlueprint? recordingTerrain = null)
        {
            NamedIdCatalog catalog = ReadCatalog(ref reader);
            SimulationTimingPolicy timing = new(
                ReadUShort(ref reader),
                ReadUShort(ref reader));
            WorldTerrainBlueprint terrain;
            if (recordingTerrain == null) terrain = ReadTerrain(ref reader);
            else if (reader.ReadVarUInt32() != 0)
                throw new C3WireFormatException("The recorded bootstrap carries a terrain of its own.");
            else terrain = recordingTerrain;
            WorldEnvironmentBlueprint environment =
                ReadEnvironment(ref reader);
            int participantCount = ReadCount(
                ref reader,
                MaximumParticipants,
                "participant");
            WorldParticipant[] participants =
                new WorldParticipant[participantCount];
            for (int index = 0; index < participants.Length; index++)
            {
                participants[index] = new WorldParticipant(
                    new PlayerSlotId(reader.ReadVarUInt32()),
                    reader.ReadString(MaximumParticipantNameBytes),
                    country(reader.ReadVarUInt32()),
                    reader.ReadByte(),
                    reader.ReadByte());
            }

            var resourceTransfers = (C3ResourceTransferRule)reader.ReadByte();
            if (!Enum.IsDefined(typeof(C3ResourceTransferRule), resourceTransfers))
                throw new C3WireFormatException("The resource transfer rule is invalid.");
            C3ReplicaNavigationObstacleOwner[] obstacleOwners =
                ReadObstacleOwners(ref reader);

            return new C3ReplicaBootstrap(
                catalog,
                new CanonicalWorldBlueprint(
                    timing,
                    terrain,
                    environment,
                    participants),
                resourceTransfers,
                obstacleOwners, reader.ReadVarUInt64(), reader.ReadBoolean(),
                reader.ReadBoolean(),
                (C3VictoryRule)reader.ReadByte(),
                reader.ReadVarUInt64(),
                ReadDownloadRule(ref reader),
                reader.ReadBoolean(),
                reader.ReadBoolean(),
                reader.ReadBoolean());
        }

        // Replaces the leading match catalog, content catalog and participants
        // while keeping the rest of the bootstrap intact: an opened match file
        // whose editor session appended scenery and bridge content IDs
        // (C3ObjectPalette) and editor player slots.
        internal static byte[] WithEditorCatalog(byte[] bootstrap, C3MatchCatalog matchCatalog,
            NamedIdCatalog catalog, IReadOnlyList<WorldParticipant> participants)
        {
            C3WireReader reader = new(bootstrap);
            C3MatchCatalog.Unmarshal(ref reader);
            ReadCatalog(ref reader);
            int middleStart = bootstrap.Length - reader.RemainingBytes;
            ReadUShort(ref reader);
            ReadUShort(ref reader);
            if (reader.ReadVarUInt32() != 0)
                throw new C3WireFormatException("The recorded bootstrap carries a terrain of its own.");
            ReadEnvironment(ref reader);
            int middleEnd = bootstrap.Length - reader.RemainingBytes;
            int existingParticipants = ReadCount(ref reader, MaximumParticipants, "participant");
            for (int index = 0; index < existingParticipants; index++)
            {
                reader.ReadVarUInt32();
                reader.ReadString(MaximumParticipantNameBytes);
                reader.ReadVarUInt32();
                reader.ReadByte();
                reader.ReadByte();
            }
            int tailStart = bootstrap.Length - reader.RemainingBytes;
            C3WireWriter writer = new(bootstrap.Length + 4096, Unity.Collections.Allocator.Persistent);
            try
            {
                matchCatalog.Marshal(ref writer);
                WriteCatalog(ref writer, catalog);
                writer.WriteBytes(bootstrap.AsSpan(middleStart, middleEnd - middleStart));
                writer.WriteVarUInt32(checked((uint)participants.Count));
                foreach (WorldParticipant participant in participants)
                {
                    writer.WriteVarUInt32(participant.SlotId.Value);
                    writer.WriteString(participant.DisplayName);
                    writer.WriteVarUInt32(matchCatalog.CountryIndex(participant.CountrySid));
                    writer.WriteByte(participant.Team);
                    writer.WriteByte(participant.Color);
                }
                writer.WriteBytes(bootstrap.AsSpan(tailStart));
                return writer.ToArray();
            }
            finally
            {
                writer.Dispose();
            }
        }

        // A replay keeps its terrain once, in its world (C3MatchWorldCodec):
        // its bootstrap has a width of 0 where the terrain goes, and playback
        // puts the world's back.
        internal static byte[] WithoutTerrain(byte[] bootstrap) => Splice(bootstrap, null);

        // One that does not read (a test's) goes as it is: the client
        // refuses what it cannot read.
        internal static byte[] WithTerrain(byte[] bootstrap, Func<WorldTerrainBlueprint> terrain)
        {
            try
            {
                return Splice(bootstrap, terrain);
            }
            catch (C3WireFormatException)
            {
                return bootstrap;
            }
        }

        private static byte[] Splice(byte[] bootstrap, Func<WorldTerrainBlueprint>? terrain)
        {
            C3WireReader reader = new(bootstrap);
            C3MatchCatalog.Unmarshal(ref reader);
            ReadCatalog(ref reader);
            ReadUShort(ref reader);
            ReadUShort(ref reader);
            int start = bootstrap.Length - reader.RemainingBytes;
            if (terrain == null) ReadTerrain(ref reader);
            else if (reader.ReadVarUInt32() != 0)
                throw new C3WireFormatException("The recorded bootstrap carries a terrain of its own.");
            int end = bootstrap.Length - reader.RemainingBytes;
            // The recorder's worker splices too.
            C3WireWriter writer = new(bootstrap.Length + 64, Unity.Collections.Allocator.Persistent);
            try
            {
                writer.WriteBytes(bootstrap.AsSpan(0, start));
                if (terrain == null) writer.WriteVarUInt32(0);
                else WriteTerrain(ref writer, terrain());
                writer.WriteBytes(bootstrap.AsSpan(end));
                return writer.ToArray();
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static void WriteCatalog(
            ref C3WireWriter writer,
            NamedIdCatalog catalog)
        {
            // The server's ordered content keys are the sole source of
            // replicated content IDs. Clients rebuild IDs in this exact order
            // and reject duplicate/invalid entries in NamedIdCatalog;
            // definitions travel as match catalog indices instead.
            writer.WriteVarUInt32(checked((uint)catalog.ContentCount));
            for (uint value = 1; value <= catalog.ContentCount; value++)
            {
                writer.WriteString(catalog.Content(new ContentId(value)).Value);
            }
        }

        private static NamedIdCatalog ReadCatalog(ref C3WireReader reader)
        {
            int contentCount = ReadCount(
                ref reader,
                MaximumCatalogEntries,
                "content catalog");
            ContentKey[] content = new ContentKey[contentCount];
            for (int index = 0; index < content.Length; index++)
            {
                content[index] = new ContentKey(
                    reader.ReadString(MaximumCatalogKeyBytes));
            }

            return new NamedIdCatalog(Array.Empty<DefinitionKey>(), content);
        }

        internal static void WriteTerrain(
            ref C3WireWriter writer,
            WorldTerrainBlueprint terrain)
        {
            writer.WriteVarUInt32(checked((uint)terrain.Width));
            writer.WriteVarUInt32(checked((uint)terrain.Height));
            for (int x = 0; x <= terrain.Width; x++)
            {
                for (int y = 0; y <= terrain.Height; y++)
                {
                    writer.WriteFloat(terrain.GetHeight(x, y));
                }
            }

            for (int x = 0; x < terrain.Width; x++)
            {
                for (int y = 0; y < terrain.Height; y++)
                {
                    WorldTerrainCell cell = terrain.GetCell(x, y);
                    writer.WriteByte(cell.Material0);
                    writer.WriteByte(cell.Material1);
                    writer.WriteByte(cell.Material2);
                    writer.WriteByte(cell.Material3);
                    writer.WriteByte(cell.StoredVariant);
                }
            }

            writer.WriteVarUInt32(checked((uint)terrain.NavigationWidth));
            writer.WriteVarUInt32(checked((uint)terrain.NavigationHeight));
            writer.WriteFloat(terrain.NavigationCellSize);
            writer.WriteByte((byte)terrain.NavigationRowDirection);
            for (int row = 0; row < terrain.NavigationHeight; row++)
            {
                for (int column = 0; column < terrain.NavigationWidth; column++)
                {
                    writer.WriteInt32(terrain.GetNavigationTag(column, row));
                }
            }
            writer.WriteVarUInt32(checked((uint)terrain.WaterFields.Count));
            writer.WriteFloat(terrain.WaterSurfaceOffset);
            foreach (WorldWaterField field in terrain.WaterFields)
            {
                writer.WriteFloat(field.Bounds.x);
                writer.WriteFloat(field.Bounds.y);
                writer.WriteFloat(field.Bounds.z);
                writer.WriteFloat(field.Bounds.w);
                writer.WriteFloat(field.Height);
            }
        }

        internal static WorldTerrainBlueprint ReadTerrain(
            ref C3WireReader reader)
        {
            int width = ReadPositiveInt(ref reader, "terrain width");
            int height = ReadPositiveInt(ref reader, "terrain height");
            int cellCount = checked(width * height);
            int heightCount = checked((width + 1) * (height + 1));
            if (cellCount > MaximumTerrainCells ||
                heightCount > reader.RemainingBytes / sizeof(float))
            {
                throw new C3WireFormatException(
                    "The terrain dimensions are invalid.");
            }

            float[] heights = new float[heightCount];
            for (int index = 0; index < heights.Length; index++)
            {
                heights[index] = reader.ReadFloat();
            }

            if (cellCount > reader.RemainingBytes / 5)
            {
                throw new C3WireFormatException("The terrain cells are truncated.");
            }

            WorldTerrainCell[] cells = new WorldTerrainCell[cellCount];
            for (int index = 0; index < cells.Length; index++)
            {
                cells[index] = WorldTerrainCell.Stored(
                    reader.ReadByte(),
                    reader.ReadByte(),
                    reader.ReadByte(),
                    reader.ReadByte(),
                    reader.ReadByte());
            }

            int navigationWidth = ReadPositiveInt(
                ref reader,
                "navigation width");
            int navigationHeight = ReadPositiveInt(
                ref reader,
                "navigation height");
            int navigationCount = checked(navigationWidth * navigationHeight);
            float navigationCellSize = reader.ReadFloat();
            byte rowDirection = reader.ReadByte();
            if (navigationCount > MaximumNavigationCells ||
                navigationCount > reader.RemainingBytes / sizeof(int) ||
                !Enum.IsDefined(typeof(WorldNavigationRowDirection), rowDirection))
            {
                throw new C3WireFormatException(
                    "The navigation dimensions are invalid.");
            }

            int[] navigationTags = new int[navigationCount];
            for (int index = 0; index < navigationTags.Length; index++)
            {
                navigationTags[index] = reader.ReadInt32();
            }

            uint waterCount = reader.ReadVarUInt32();
            float waterSurfaceOffset = reader.ReadFloat();
            if (!float.IsFinite(waterSurfaceOffset))
                throw new C3WireFormatException("Invalid water surface offset.");
            if (waterCount > reader.RemainingBytes / (5 * sizeof(float)))
                throw new C3WireFormatException("Water fields are truncated.");
            var waterFields = new WorldWaterField[waterCount];
            for (int index = 0; index < waterFields.Length; index++)
            {
                float4 bounds = new(reader.ReadFloat(), reader.ReadFloat(), reader.ReadFloat(), reader.ReadFloat());
                float waterHeight = reader.ReadFloat();
                if (!math.all(math.isfinite(bounds)) || !float.IsFinite(waterHeight) ||
                    bounds.x >= bounds.z || bounds.y >= bounds.w)
                    throw new C3WireFormatException("Invalid water field.");
                waterFields[index] = new WorldWaterField(bounds, waterHeight);
            }
            return new WorldTerrainBlueprint(
                width,
                height,
                heights,
                cells,
                navigationWidth,
                navigationHeight,
                navigationCellSize,
                (WorldNavigationRowDirection)rowDirection,
                navigationTags, waterFields, waterSurfaceOffset);
        }

        private static void WriteEnvironment(
            ref C3WireWriter writer,
            WorldEnvironmentBlueprint environment)
        {
            writer.WriteVarUInt64(checked((ulong)environment.InitialDateTime.Ticks));
            writer.WriteBoolean(environment.ClockEnabled);
            writer.WriteFloat(environment.ClockRate);
            WriteOrbit(ref writer, environment.Sun);
            WriteOrbit(ref writer, environment.Moon);
            writer.WriteBoolean(environment.Hour.HasValue);
            if (environment.Hour is { } hour) writer.WriteFloat(hour);
        }

        private static WorldEnvironmentBlueprint ReadEnvironment(
            ref C3WireReader reader)
        {
            ulong ticks = reader.ReadVarUInt64();
            if (ticks > (ulong)DateTime.MaxValue.Ticks)
            {
                throw new C3WireFormatException(
                    "The world date and time is invalid.");
            }

            var date = new DateTime(checked((long)ticks), DateTimeKind.Unspecified);
            bool clockEnabled = reader.ReadBoolean();
            float clockRate = reader.ReadFloat();
            CelestialOrbitBlueprint sun = ReadOrbit(ref reader);
            CelestialOrbitBlueprint moon = ReadOrbit(ref reader);
            float? hour = reader.ReadBoolean() ? reader.ReadFloat() : null;
            return new WorldEnvironmentBlueprint(date, clockEnabled, clockRate, sun, moon, hour);
        }

        private static void WriteOrbit(
            ref C3WireWriter writer,
            CelestialOrbitBlueprint orbit)
        {
            writer.WriteByte(orbit.SunriseHour);
            writer.WriteByte(orbit.DawnHour);
            writer.WriteFloat(orbit.Radius);
            writer.WriteFloat(orbit.ZOffset);
            writer.WriteFloat(orbit.Angle);
        }

        private static CelestialOrbitBlueprint ReadOrbit(
            ref C3WireReader reader) => new(
            reader.ReadByte(),
            reader.ReadByte(),
            reader.ReadFloat(),
            reader.ReadFloat(),
            reader.ReadFloat());

        private static C3DownloadRule ReadDownloadRule(ref C3WireReader reader)
        {
            var rule = (C3DownloadRule)reader.ReadByte();
            if (!Enum.IsDefined(typeof(C3DownloadRule), rule))
                throw new C3WireFormatException("The download rule is invalid.");
            return rule;
        }

        private static int ReadCount(
            ref C3WireReader reader,
            int maximum,
            string name)
        {
            uint value = reader.ReadVarUInt32();
            if (value > maximum)
            {
                throw new C3WireFormatException($"The {name} count is invalid.");
            }

            return checked((int)value);
        }

        private static int ReadPositiveInt(
            ref C3WireReader reader,
            string name)
        {
            uint value = reader.ReadVarUInt32();
            if (value == 0 || value > int.MaxValue)
            {
                throw new C3WireFormatException($"The {name} is invalid.");
            }

            return checked((int)value);
        }

        private static ushort ReadUShort(ref C3WireReader reader)
        {
            uint value = reader.ReadVarUInt32();
            if (value > ushort.MaxValue)
            {
                throw new C3WireFormatException(
                    "The timing frequency is invalid.");
            }

            return checked((ushort)value);
        }

        private static void WriteObstacleOwners(
            ref C3WireWriter writer,
            IReadOnlyList<C3ReplicaNavigationObstacleOwner> owners)
        {
            writer.WriteVarUInt32(checked((uint)owners.Count));
            foreach (C3ReplicaNavigationObstacleOwner owner in owners)
            {
                writer.WriteVarUInt64(owner.EntityId.Value);
                writer.WriteFloat3(owner.Position);
                writer.WriteInt32(owner.Priority);
                writer.WriteFloat(owner.CellSize);
                writer.WriteVarUInt32(checked(
                    (uint)owner.ResolvedCellOffsets.Count));
                foreach (int2 offset in owner.ResolvedCellOffsets)
                {
                    writer.WriteInt32(offset.x);
                    writer.WriteInt32(offset.y);
                }
            }
        }

        private static C3ReplicaNavigationObstacleOwner[] ReadObstacleOwners(
            ref C3WireReader reader)
        {
            int ownerCount = ReadCount(
                ref reader,
                MaximumObstacleOwners,
                "navigation obstacle owner");
            C3ReplicaNavigationObstacleOwner[] owners =
                new C3ReplicaNavigationObstacleOwner[ownerCount];
            for (int ownerIndex = 0; ownerIndex < ownerCount; ownerIndex++)
            {
                ulong entityId = reader.ReadVarUInt64();
                float3 position = reader.ReadFloat3();
                int priority = reader.ReadInt32();
                float cellSize = reader.ReadFloat();
                int cellCount = ReadCount(
                    ref reader,
                    MaximumObstacleCells,
                    "navigation obstacle cell");
                int2[] offsets = new int2[cellCount];
                for (int cellIndex = 0; cellIndex < cellCount; cellIndex++)
                {
                    offsets[cellIndex] = new int2(
                        reader.ReadInt32(),
                        reader.ReadInt32());
                }

                owners[ownerIndex] = new C3ReplicaNavigationObstacleOwner(
                    new WorldEntityId(entityId),
                    position,
                    priority,
                    cellSize,
                    offsets);
            }

            return owners;
        }
    }
}
