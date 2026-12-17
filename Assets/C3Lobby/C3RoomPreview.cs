// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using C3MapGenerator;
using C3World;

namespace C3Lobby
{
    // A generated room's preview input: what a client
    // renders the room's parameters-only map from, which only the room
    // server generates. The room's preview revision it was made for, then
    // the map deflated, whole on the save lane (C3Transfer).
    internal static class C3RoomPreview
    {
        private const int RevisionBytes = sizeof(uint);

        public const int MaximumBytes = 16 * 1024 * 1024;
        // A huge map inflates to some 7 MiB, with about 31k objects.
        private const int MaximumInflated = 64 * 1024 * 1024;
        // Above the units and starts; water fields and objects grow with the
        // map, at most one of each per cell on top.
        private const int MaximumCount = 1 << 17;

        public static string Key(MapParameters parameters) => C3MapSettings.ToText(parameters);

        // What a room whose playing seats take these start points previews.
        public static MapParameters Parameters(C3LobbyMap map, int starts) => map.Parameters(Math.Max(starts, 1));

        public static MapParameters Parameters(C3LobbySnapshot room) => Parameters(room.Map, C3SpawnAssignment.Starts(
            room.Seats.Where(seat => seat.Plays).Select(seat => seat.Team).ToArray(), room.Map.StartPositions));

        public static byte[] Encode(GeneratedMap map, uint revision = 0)
        {
            using var output = new MemoryStream();
            Span<byte> head = stackalloc byte[RevisionBytes];
            BinaryPrimitives.WriteUInt32LittleEndian(head, revision);
            output.Write(head);
            using (var writer = new Writer(new DeflateStream(output, CompressionLevel.Optimal, true)))
            {
                writer.Write(Key(map.Parameters));
                writer.Write(map.MaskName);
                writer.Write7BitEncodedInt(map.Width);
                writer.Write7BitEncodedInt(map.Height);
                writer.Write7BitEncodedInt(map.Season);
                // Each cell's season (C3World.C3CellSeason), where they vary.
                writer.Write(map.Seasons != null);
                if (map.Seasons != null)
                    foreach (byte season in map.Seasons) writer.Write(season);
                foreach (float value in map.Heights) writer.Write(value);
                foreach (TileRecord tile in map.Tiles)
                    writer.Write(new[] { (byte)tile.TopLeft, (byte)tile.BottomLeft, (byte)tile.TopRight, (byte)tile.BottomRight });
                foreach (byte tag in map.Collision) writer.Write(tag);
                writer.Write7BitEncodedInt(map.WaterFields.Count);
                foreach (GeneratedWaterField field in map.WaterFields)
                    writer.Floats(field.Width, field.Height, field.X, field.Y, field.Z);
                writer.Write7BitEncodedInt(map.EnvironmentObjects.Count);
                foreach (GeneratedEnvironmentObject item in map.EnvironmentObjects)
                {
                    writer.Write(item.Race);
                    writer.Write(item.Basename);
                    writer.Floats(item.X, item.Y, item.Z, item.OrientationX, item.OrientationZ, item.ScaleX, item.ScaleY,
                        item.ScaleZ);
                }

                writer.Write7BitEncodedInt(map.StartingUnits.Count);
                foreach (GeneratedStartingUnit unit in map.StartingUnits)
                {
                    writer.Write7BitEncodedInt(unit.PlayerIndex);
                    writer.Write(unit.Basename);
                    writer.Write(unit.CountrySid);
                    writer.Write(unit.Building);
                    writer.Floats(unit.X, unit.Y, unit.Z);
                }

                writer.Write7BitEncodedInt(map.PlayerSpawns.Count);
                foreach (GeneratorVector2 spawn in map.PlayerSpawns) writer.Floats(spawn.X, spawn.Z);
            }

            return output.ToArray();
        }

        // The room's preview revision the input was made for; null when the
        // input is too short to say.
        public static uint? Revision(byte[] bytes) =>
            bytes.Length < RevisionBytes ? null : BinaryPrimitives.ReadUInt32LittleEndian(bytes);

        // Throws InvalidDataException for anything a room server would not
        // send. The map's size is bounded before anything is read by it.
        public static GeneratedMap Decode(byte[] bytes)
        {
            try
            {
                using var reader = new Reader(Inflate(bytes));
                MapParameters parameters = C3MapSettings.FromText(reader.ReadString());
                string mask = reader.ReadString();
                int width = reader.Cells(), height = reader.Cells(), season = reader.Read7BitEncodedInt();
                if (season is < 0 or > 4) throw new FormatException("No such season.");
                reader.MaximumItems = MaximumCount + width * height;
                byte[,]? seasons = null;
                if (reader.ReadBoolean())
                {
                    seasons = new byte[width, height];
                    for (int x = 0; x < width; x++)
                    for (int y = 0; y < height; y++)
                        seasons[x, y] = reader.ReadByte() is var cell and <= 5 ? cell : throw new FormatException("No such season.");
                }
                var heights = new float[width + 1, height + 1];
                for (int x = 0; x <= width; x++)
                for (int y = 0; y <= height; y++)
                    heights[x, y] = reader.ReadSingle();
                var tiles = new TileRecord[width, height];
                for (int x = 0; x < width; x++)
                for (int y = 0; y < height; y++)
                    tiles[x, y] = new TileRecord(reader.ReadByte(), reader.ReadByte(), reader.ReadByte(), reader.ReadByte());
                var collision = new byte[width * 2, height * 2];
                for (int column = 0; column < width * 2; column++)
                for (int row = 0; row < height * 2; row++)
                    collision[column, row] = reader.ReadByte();
                GeneratedWaterField[] water = reader.Items(() => new GeneratedWaterField(reader.ReadSingle(),
                    reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle()));
                GeneratedEnvironmentObject[] objects = reader.Items(() => new GeneratedEnvironmentObject(reader.ReadString(),
                    reader.ReadString(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(),
                    reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle()));
                GeneratedStartingUnit[] units = reader.Items(() =>
                {
                    int player = reader.Read7BitEncodedInt();
                    string basename = reader.ReadString(), country = reader.ReadString();
                    bool building = reader.ReadBoolean();
                    return new GeneratedStartingUnit(player, basename, reader.ReadSingle(), reader.ReadSingle(),
                        reader.ReadSingle(), country, building);
                });
                GeneratorVector2[] spawns = reader.Items(() => new GeneratorVector2(reader.ReadSingle(), reader.ReadSingle()));
                return new GeneratedMap
                {
                    Parameters = parameters, Width = width, Height = height, Season = season, Seasons = seasons,
                    MaskName = mask, Heights = heights,
                    Tiles = tiles, Collision = collision,
                    WaterFields = water, EnvironmentObjects = objects, StartingUnits = units, PlayerSpawns = spawns
                };
            }
            catch (Exception exception) when (exception is EndOfStreamException or FormatException or IOException
                                                  or ArgumentException)
            {
                throw new InvalidDataException($"The room's preview is malformed: {exception.Message}", exception);
            }
        }

        private static MemoryStream Inflate(byte[] bytes)
        {
            if (bytes.Length < RevisionBytes) throw new InvalidDataException("The room's preview names no revision.");
            var inflated = new MemoryStream();
            using var deflate = new DeflateStream(new MemoryStream(bytes, RevisionBytes, bytes.Length - RevisionBytes),
                CompressionMode.Decompress);
            var buffer = new byte[64 * 1024];
            for (int read; (read = deflate.Read(buffer, 0, buffer.Length)) > 0; inflated.Write(buffer, 0, read))
                if (inflated.Length + read > MaximumInflated) throw new InvalidDataException("The room's preview inflates too far.");
            inflated.Position = 0;
            return inflated;
        }

        private sealed class Writer : BinaryWriter
        {
            public Writer(Stream output) : base(output) { }
            public new void Write7BitEncodedInt(int value) => base.Write7BitEncodedInt(value);

            public void Floats(params float[] values)
            {
                foreach (float value in values) Write(value);
            }
        }

        private sealed class Reader : BinaryReader
        {
            public Reader(Stream input) : base(input) { }
            public new int Read7BitEncodedInt() => base.Read7BitEncodedInt();

            public int Cells()
            {
                int cells = Read7BitEncodedInt();
                return cells is >= 1 and <= C3GeneratorApi.MaximumCells ? cells
                    : throw new InvalidDataException("A preview's size is out of range.");
            }

            public int MaximumItems;

            public T[] Items<T>(Func<T> read)
            {
                int count = Read7BitEncodedInt();
                if (count < 0 || count > MaximumItems) throw new InvalidDataException("A preview count is out of range.");
                var items = new T[count];
                for (int index = 0; index < items.Length; index++) items[index] = read();
                return items;
            }
        }
    }

    // The room screen's wait for its map, latest wins (C3RoomPreview): the
    // map for its parameters or the room's failure to make it, or cancelled
    // once the room moved on. A failure is told once: a later wait waits for
    // the next map, as does one asked for again.
    internal sealed class C3RoomPreviewWait
    {
        private (string Key, Task<GeneratedMap> Map)? latest;
        private (string Key, TaskCompletionSource<GeneratedMap> Done)? waiting;

        public Task<GeneratedMap> Wait(MapParameters parameters, bool again = false)
        {
            string key = C3RoomPreview.Key(parameters);
            if (!again && latest is { } shown && shown.Key == key)
            {
                if (shown.Map.IsFaulted) latest = null;
                return shown.Map;
            }

            waiting?.Done.TrySetCanceled();
            waiting = (key, new TaskCompletionSource<GeneratedMap>(TaskCreationOptions.RunContinuationsAsynchronously));
            return waiting.Value.Done.Task;
        }

        // False: nobody waited for it.
        public bool Arrived(string key, GeneratedMap map) => Take(key, Task.FromResult(map));

        public void Failed(string key, Exception failure) => _ = Take(key, Task.FromException<GeneratedMap>(failure));

        // The room previews key now.
        public void RoomAt(string key)
        {
            if (waiting is { } wait && wait.Key != key) End(() => wait.Done.TrySetCanceled());
        }

        public void Invalidate(string? keepWaitingFor = null)
        {
            if (latest is { Map: { IsFaulted: true } failed }) _ = failed.Exception;
            latest = null;
            if (waiting is { } wait && wait.Key != keepWaitingFor) End(() => wait.Done.TrySetCanceled());
        }

        private bool Take(string key, Task<GeneratedMap> map)
        {
            latest = (key, map);
            if (waiting is not { } wait || wait.Key != key) return false;
            if (map.IsFaulted) latest = null;
            End(() => _ = map.IsFaulted ? wait.Done.TrySetException(map.Exception!.GetBaseException())
                : wait.Done.TrySetResult(map.Result));
            return true;
        }

        private void End(Action end)
        {
            end();
            waiting = null;
        }
    }
}
