// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using C3Lua;
using C3MapGenerator.IO;
using C3Runtime;
using Unity.Mathematics;

namespace C3MapGenerator
{
    // The generator API's host side: the functions of @engine/gen a
    // generator's script calls (engine/gen.luau). A grid
    // is a Luau buffer the script owns; a function here works on its bytes
    // in place while the buffer is an argument, so nothing is copied and
    // every size is checked against the buffer first. Objects, units and
    // the random sequences are kept here for the run in progress.
    internal sealed class C3GeneratorApi
    {
        // A function's name in Lua is its member's in snake case.
        internal enum Function
        {
            Rng, Seed, Seed64, Random, Config, Tiles, Pattern, Image, Markers, Copy, Resample, Lookup, MapBytes, Smooth, Grow, Reduce,
            Threshold, FindBytes, FindSlopes, Components, Flood, Spread, Occupy, Sectors, Unify, Seasons, Noise, Ellipse, Circle, LockTerrain, FillHoles, ShoreBand,
            FreeSquares, Fits, Stand, Scatter, StampTiles, Stamp, Settle, Ground, Object, Unit, DropObjects, TilePoints, TileCells,
            SmoothTiles, SeasonTiles, Choose, Fail, TerrainTypes, Files
        }

        // Whatever a script asks for, a run holds no more random sequences.
        private const int MaximumSequences = 64;

        private readonly C3AddonSet addons;
        private readonly string gameRoot;
        // The original's data the runs read, until Free; a run's own where given.
        private C3GeneratorFileReader? read;
        private C3GeneratorFileReader? files;
        private readonly Dictionary<GeneratorPattern, (int Row, int Column)[]> occupied = new();
        // The patterns as calls pose them, by name, quarter turns and mirror.
        private readonly Dictionary<(string, int, bool), GeneratorPattern?> posed = new();
        private readonly List<GeneratorRandom> sequences = new();
        private readonly List<GeneratedEnvironmentObject> objects = new();
        // The objects that stand on the ground: Settle gives them its height.
        private readonly List<int> grounded = new();
        private readonly List<GeneratedStartingUnit> units = new();
        // The patterns stamped on the map, in order.
        private readonly List<GeneratorPlacement> placements = new();
        private readonly Dictionary<(float X, float Z, float Width, float Height), GeneratedWaterField> waterFields = new();
        private readonly HashSet<(float, float)> collidable = new();
        private readonly Dictionary<(int, int), float> exterior = new();
        private readonly Dictionary<(int, int), float> scratchExterior = new();

        // addons: the addons a script may read images from besides the game.
        internal C3GeneratorApi(C3AddonSet addons, string gameRoot)
        {
            this.addons = addons;
            this.gameRoot = gameRoot;
        }

        // The world codec stores no larger map (C3MatchWorldCodec).
        internal const int MaximumCells = 2048;

        private C3GeneratorFileReader Files => files ?? throw new InvalidOperationException("No generator run has begun.");

        // The Workshop mods among the addons have generator files that win over the game's.
        private C3GeneratorFileReader Read => read ??= new C3GeneratorFileReader(gameRoot, addons: addons);

        internal void PrepareForm() => _ = Read.Config;

        internal IReadOnlyList<GeneratedEnvironmentObject> Objects => objects;
        internal IReadOnlyList<GeneratedStartingUnit> Units => units;
        internal IReadOnlyList<GeneratorPlacement> Placements => placements;
        internal IReadOnlyCollection<GeneratedWaterField> WaterFields => waterFields.Values;
        // Why the run's generator refused its settings (gen.fail), if it did.
        internal GeneratorRefusal? Refusal { get; private set; }

        // Starts a run: what the last one left is dropped. given are the
        // run's own files where a test's game differs from the installed one.
        internal void Begin(C3GeneratorFileReader? given)
        {
            C3GeneratorFileReader files = given ?? Read;
            if (!ReferenceEquals(this.files, files))
            {
                occupied.Clear();
                posed.Clear();
            }
            this.files = files;
            Drop();
        }

        // Frees the generation data once a match's map is made: the last
        // run's results and the original's data read for it.
        internal void Free()
        {
            occupied.Clear();
            posed.Clear();
            read = null;
            files = null;
            Drop();
            occupied.TrimExcess();
            posed.TrimExcess();
            sequences.TrimExcess();
            objects.TrimExcess();
            grounded.TrimExcess();
            units.TrimExcess();
            placements.TrimExcess();
            waterFields.TrimExcess();
            collidable.TrimExcess();
            exterior.TrimExcess();
            scratchExterior.TrimExcess();
        }

        private void Drop()
        {
            Refusal = null;
            sequences.Clear();
            objects.Clear();
            grounded.Clear();
            units.Clear();
            placements.Clear();
            waterFields.Clear();
            collidable.Clear();
            exterior.Clear();
            scratchExterior.Clear();
        }

        internal static string Name(Function function)
        {
            string name = function.ToString();
            var snake = new StringBuilder();
            for (int index = 0; index < name.Length; index++)
            {
                if (char.IsUpper(name[index]) && index > 0) snake.Append('_');
                snake.Append(char.ToLowerInvariant(name[index]));
            }
            return snake.ToString();
        }

        public int Call(IntPtr stack, int function)
        {
            try
            {
                return Run(stack, (Function)function);
            }
            catch (Exception error) when (error is IndexOutOfRangeException or ArgumentOutOfRangeException or ArgumentException
                                              or OverflowException or IOException or InvalidDataException or KeyNotFoundException)
            {
                throw new C3LuaException($"gen.{Name((Function)function)}: {error.Message}");
            }
        }

        private int Run(IntPtr stack, Function function)
        {
            switch (function)
            {
                case Function.Rng:
                    if (sequences.Count >= MaximumSequences) throw new C3LuaException("a run holds no more random sequences");
                    sequences.Add(new GeneratorRandom());
                    C3Luau.PushNumber(stack, sequences.Count);
                    return 1;
                case Function.Seed:
                    Sequence(stack, 1).SetRandomKey(Integer(stack, 2));
                    return 0;
                case Function.Seed64:
                    Sequence(stack, 1).SetRandomExtKey64(Integer(stack, 2), Integer(stack, 3));
                    return 0;
                case Function.Random:
                    C3Luau.PushNumber(stack, Sequence(stack, 1).Random());
                    return 1;
                case Function.Config:
                    return PushConfig(stack);
                case Function.TerrainTypes:
                    // Before any run too: a server entry reads them to say what the shapes take.
                    PushTerrainTypes(stack, files?.Config ?? C3GeneratorStage.For(gameRoot, addons).Config(null));
                    return 1;
                case Function.Tiles:
                {
                    string[] names = Files.TileNames;
                    C3Luau.CreateTable(stack, names.Length, 0);
                    for (int index = 0; index < names.Length; index++)
                    {
                        C3Luau.Push(stack, names[index]);
                        C3Luau.SetIndex(stack, -2, index + 1);
                    }
                    return 1;
                }
                case Function.Fail:
                {
                    // The run ends here; what it is told the player is kept for its caller.
                    var arguments = new Dictionary<string, string>(StringComparer.Ordinal);
                    if (C3Luau.Type(stack, 2) == C3Luau.Table)
                    {
                        C3Luau.PushNil(stack);
                        while (C3Luau.Next(stack, 2) != 0)
                        {
                            if (C3Luau.Type(stack, -2) != C3Luau.String) throw new C3LuaException("an argument's name must be a string");
                            arguments[C3Luau.Text(stack, -2)!] = C3Luau.Type(stack, -1) == C3Luau.Number
                                ? C3Luau.ToNumber(stack, -1).ToString(System.Globalization.CultureInfo.InvariantCulture)
                                : C3Luau.Text(stack, -1) ?? throw new C3LuaException("an argument must be a string or a number");
                            C3Luau.SetTop(stack, -2);
                        }
                    }
                    Refusal = new GeneratorRefusal(Text(stack, 1), arguments);
                    throw new C3LuaException(Refusal.Message);
                }
                case Function.Pattern:
                    return PushPattern(stack, Pattern(stack, 1, 2));
                case Function.Image:
                    return PushImage(stack, Text(stack, 1));
                case Function.Files:
                    return PushFiles(stack, Text(stack, 1));
                case Function.Markers:
                {
                    int width = Size(stack, 2), height = Size(stack, 3);
                    int most = C3Luau.Type(stack, 4) == C3Luau.Number ? Integer(stack, 4) : 8;
                    List<(int X, int Y)> markers = C3GeneratorKernels.StartMarkers(Bytes(stack, 1, width * height * 4), width, height, true, most);
                    C3Luau.CreateTable(stack, markers.Count, 0);
                    for (int index = 0; index < markers.Count; index++)
                    {
                        C3Luau.PushPoint(stack, new float2(markers[index].X, markers[index].Y));
                        C3Luau.SetIndex(stack, -2, index + 1);
                    }
                    return 1;
                }
                case Function.Copy:
                {
                    int targetStride = Integer(stack, 2), targetOffset = Integer(stack, 3), sourceStride = Integer(stack, 5),
                        sourceOffset = Integer(stack, 6), columns = Size(stack, 7), rows = Size(stack, 8), bytes = Size(stack, 9);
                    if (targetStride < columns || sourceStride < columns || targetOffset < 0 || sourceOffset < 0)
                        throw new C3LuaException("a copied region does not fit its grid");
                    Span<byte> target = Bytes(stack, 1, (targetOffset + (rows - 1) * targetStride + columns) * bytes);
                    Span<byte> source = Bytes(stack, 4, (sourceOffset + (rows - 1) * sourceStride + columns) * bytes);
                    for (int row = 0; row < rows; row++)
                        source.Slice((sourceOffset + row * sourceStride) * bytes, columns * bytes)
                            .CopyTo(target.Slice((targetOffset + row * targetStride) * bytes));
                    return 0;
                }
                case Function.Resample:
                {
                    int width = Size(stack, 2), height = Size(stack, 3), sourceWidth = Size(stack, 5), sourceHeight = Size(stack, 6),
                        bytes = Size(stack, 7);
                    C3GeneratorKernels.Resample(Bytes(stack, 1, width * height * bytes), width, height,
                        Bytes(stack, 4, sourceWidth * sourceHeight * bytes), sourceWidth, sourceHeight, bytes);
                    return 0;
                }
                case Function.Lookup:
                {
                    int width = Size(stack, 2), height = Size(stack, 3), sourceWidth = Size(stack, 5), sourceHeight = Size(stack, 6),
                        stride = Size(stack, 7), channel = Integer(stack, 8), mode = Integer(stack, 10);
                    if (channel < 0 || channel >= stride || mode is < 0 or > 2) throw new C3LuaException("no such channel or mode");
                    C3GeneratorKernels.Lookup(Floats(stack, 1, width * height), width, height,
                        Bytes(stack, 4, sourceWidth * sourceHeight * stride), sourceWidth, sourceHeight, stride, channel,
                        Floats(stack, 9, 256), mode);
                    return 0;
                }
                case Function.MapBytes:
                {
                    int count = Integer(stack, 3), stride = Optional(stack, 5, 1), channel = Optional(stack, 6, 0);
                    if (count < 0 || stride is < 1 or > 16 || channel < 0 || channel >= stride) throw new C3LuaException("no such channel");
                    Span<byte> target = Bytes(stack, 1, count), source = Bytes(stack, 2, (long)count * stride), table = Bytes(stack, 4, 256);
                    for (int index = 0; index < count; index++) target[index] = table[source[index * stride + channel]];
                    return 0;
                }
                case Function.Smooth:
                {
                    int width = Size(stack, 2), height = Size(stack, 3), passes = Integer(stack, 7);
                    bool masked = C3Luau.Type(stack, 8) == C3Luau.Buffer;
                    int maskWidth = masked ? Size(stack, 9) : 0;
                    if (masked && maskWidth < width - 1) throw new C3LuaException("the mask is narrower than the smoothed samples");
                    C3GeneratorKernels.Smooth(Floats(stack, 1, width * height), width, height, Number(stack, 4), Number(stack, 5),
                        Number(stack, 6), passes, masked ? Bytes(stack, 8, (height - 2) * maskWidth + width - 1) : Span<byte>.Empty,
                        maskWidth);
                    return 0;
                }
                case Function.Grow:
                {
                    int width = Size(stack, 3), height = Size(stack, 4);
                    C3GeneratorKernels.Grow(Bytes(stack, 1, width * height), Bytes(stack, 2, width * height), width, height,
                        Math.Max(Integer(stack, 5), 0));
                    return 0;
                }
                case Function.Reduce:
                {
                    int width = Size(stack, 3), height = Size(stack, 4), block = Size(stack, 5), reach = Math.Max(Integer(stack, 6), 0),
                        stride = Optional(stack, 7, 1), channel = Optional(stack, 8, 0);
                    if (stride < 1 || channel < 0 || channel >= stride) throw new C3LuaException("no such channel");
                    C3GeneratorKernels.Reduce(Bytes(stack, 1, ((width + block - 1) / block) * ((height + block - 1) / block)),
                        Bytes(stack, 2, width * height * stride), width, height, block, reach, stride, channel);
                    return 0;
                }
                case Function.Threshold:
                {
                    int width = Size(stack, 2), height = Size(stack, 3), stride = Size(stack, 5);
                    if (stride < width) throw new C3LuaException("the source is narrower than the target");
                    Span<byte> target = Bytes(stack, 1, width * height);
                    Span<float> source = Floats(stack, 4, (height - 1) * stride + width);
                    float low = Number(stack, 6), high = Number(stack, 7);
                    byte value = (byte)Integer(stack, 8);
                    for (int y = 0; y < height; y++)
                        for (int x = 0; x < width; x++)
                        {
                            float sample = source[y * stride + x];
                            if (sample >= low && sample < high) target[y * width + x] = value;
                        }
                    return 0;
                }
                case Function.FindBytes:
                {
                    int count = Integer(stack, 2);
                    Span<byte> source = Bytes(stack, 1, count);
                    byte value = (byte)Integer(stack, 3);
                    var found = new List<uint>();
                    for (int index = 0; index < count; index++)
                        if (source[index] == value) found.Add((uint)index);
                    return PushIndices(stack, found);
                }
                case Function.FindSlopes:
                {
                    int width = Size(stack, 2), height = Size(stack, 3);
                    return PushIndices(stack, C3GeneratorKernels.FindSlopes(Floats(stack, 1, width * height), width, height, Number(stack, 4)));
                }
                case Function.Components:
                {
                    int width = Size(stack, 2), height = Size(stack, 3);
                    return PushIndices(stack, C3GeneratorKernels.Components(Bytes(stack, 1, width * height), width, height));
                }
                case Function.Flood:
                {
                    int width = Size(stack, 2), height = Size(stack, 3), x = Integer(stack, 4), y = Integer(stack, 5);
                    if (x < 0 || x >= width || y < 0 || y >= height) throw new C3LuaException("the flood starts off the grid");
                    C3Luau.PushNumber(stack, C3GeneratorKernels.Flood(Bytes(stack, 1, width * height), width, height, x, y,
                        (byte)Integer(stack, 6), C3Luau.ToBoolean(stack, 7) != 0));
                    return 1;
                }
                case Function.Spread:
                {
                    int width = Size(stack, 2), height = Size(stack, 3);
                    C3Luau.PushNumber(stack, C3GeneratorKernels.Spread(Bytes(stack, 1, width * height), width, height,
                        C3Luau.Type(stack, 4) == C3Luau.Buffer ? Bytes(stack, 4, width * height) : Span<byte>.Empty));
                    return 1;
                }
                case Function.Seasons:
                    return PushSeasons(stack);
                case Function.Sectors:
                {
                    int width = Size(stack, 2), height = Size(stack, 3), count = Integer(stack, 5);
                    if (count is < 1 or > 255) throw new C3LuaException("argument 5 must be a count of sectors up to 255");
                    C3GeneratorKernels.Sectors(Bytes(stack, 1, width * height), width, height, Floats(stack, 4, count),
                        Bytes(stack, 6, count), C3Luau.Type(stack, 7) == C3Luau.Buffer ? Floats(stack, 7, width * height) : Span<float>.Empty);
                    return 0;
                }
                case Function.Unify:
                {
                    int width = Size(stack, 3), height = Size(stack, 4), seeds = Optional(stack, 7, 0);
                    if (seeds < 0) throw new C3LuaException("argument 7 must be a count of seeds");
                    ReadOnlySpan<int> seeded = seeds == 0 ? ReadOnlySpan<int>.Empty
                        : MemoryMarshal.Cast<byte, int>(Bytes(stack, 6, seeds * 4L)).Slice(0, seeds);
                    C3Luau.PushNumber(stack, C3GeneratorKernels.Unify(Bytes(stack, 1, width * height), Bytes(stack, 2, width * height),
                        width, height, Integer(stack, 5), seeded));
                    return 1;
                }
                case Function.Occupy:
                {
                    int count = Integer(stack, 3), value = Integer(stack, 4), mark = Integer(stack, 6);
                    bool equal = C3Luau.ToBoolean(stack, 5) != 0;
                    if (count < 0) throw new C3LuaException("argument 3 must be a count");
                    Span<byte> target = Bytes(stack, 1, count), grid = Bytes(stack, 2, count);
                    for (int index = 0; index < count; index++)
                        if (target[index] == 0 && (grid[index] == value) == equal) target[index] = (byte)mark;
                    return 0;
                }
                case Function.Noise:
                {
                    int width = Size(stack, 2), height = Size(stack, 3), octaves = Math.Clamp(Integer(stack, 6), 1, 16);
                    float scale = Number(stack, 5);
                    if (!(scale > 0)) throw new C3LuaException("noise needs a positive scale");
                    C3GeneratorKernels.Noise(Floats(stack, 1, width * height), width, height, unchecked((uint)(long)C3Luau.ToNumber(stack, 4)),
                        scale, octaves, Number(stack, 7));
                    return 0;
                }
                case Function.Ellipse:
                case Function.Circle:
                {
                    bool circle = function == Function.Circle;
                    int width = Size(stack, 2), height = Size(stack, 3);
                    float2 at = At(stack, 4);
                    float radiusX = Radius(stack, 5), radiusZ = circle ? radiusX : Radius(stack, 6);
                    C3GeneratorKernels.Ellipse(Bytes(stack, 1, width * height), width, height, at.x, at.y, radiusX, radiusZ,
                        (byte)Optional(stack, circle ? 6 : 7, 1), circle);
                    return 0;
                }
                case Function.LockTerrain:
                {
                    int width = Size(stack, 4), height = Size(stack, 5);
                    C3GeneratorKernels.LockTerrain(Bytes(stack, 1, width * height * 4), Floats(stack, 2, (width + 1) * (height + 1)),
                        Bytes(stack, 3, width * height), width, height, (byte)Integer(stack, 6), Number(stack, 7),
                        (byte)Integer(stack, 8), Number(stack, 9), Number(stack, 10));
                    return 0;
                }
                case Function.FillHoles:
                {
                    int width = Size(stack, 2), height = Size(stack, 3);
                    C3GeneratorKernels.FillHoles(Bytes(stack, 1, width * height), width, height, (byte)Integer(stack, 4),
                        C3Luau.ToBoolean(stack, 5) != 0);
                    return 0;
                }
                case Function.ShoreBand:
                {
                    int width = Size(stack, 2), height = Size(stack, 3);
                    C3GeneratorKernels.ShoreBand(Bytes(stack, 1, width * height), width, height);
                    return 0;
                }
                case Function.FreeSquares:
                {
                    int width = Size(stack, 2), height = Size(stack, 3), size = Size(stack, 4);
                    int tries = Math.Clamp(Integer(stack, 5), 0, 1 << 20), passes = Math.Clamp(Integer(stack, 6), 1, 64);
                    if (size > width || size > height) throw new C3LuaException("the square is larger than the map");
                    C3Luau.PushNumber(stack, C3GeneratorKernels.FreeSquares(Bytes(stack, 1, width * height), width, height, size, tries,
                        passes, Sequence(stack, 7)));
                    return 1;
                }
                case Function.Fits:
                case Function.Stand:
                {
                    int width = Size(stack, 2), height = Size(stack, 3);
                    float2 at = At(stack, 5);
                    C3Luau.PushBoolean(stack, Stand(Bytes(stack, 1, width * height), width, height, Pattern(stack, 4, 6), at.x, at.y,
                        function == Function.Stand) ? 1 : 0);
                    return 1;
                }
                case Function.Scatter:
                {
                    int width = Size(stack, 2), height = Size(stack, 3), tries = Math.Clamp(Integer(stack, 5), 0, 1 << 20);
                    Span<byte> mask = Bytes(stack, 1, width * height);
                    GeneratorPattern? pattern = Pattern(stack, 4, 7);
                    GeneratorRandom random = Sequence(stack, 6);
                    for (int attempt = 0; attempt < tries; attempt++)
                    {
                        int x = (int)Math.Floor(-(width / 2) + random.Random() * width);
                        int z = (int)Math.Floor(-(height / 2) + random.Random() * height);
                        if (!Stand(mask, width, height, pattern, x, z, true)) continue;
                        C3Luau.PushPoint(stack, new float2(x, z));
                        return 1;
                    }
                    return 0;
                }
                case Function.StampTiles:
                {
                    int width = Size(stack, 2), height = Size(stack, 3);
                    Span<byte> tiles = Bytes(stack, 1, width * height * 4);
                    float2 at = At(stack, 5);
                    if (Pattern(stack, 4, 6) is { TilesStand: true } pattern)
                        C3GeneratorKernels.StampTiles(pattern, at.x, at.y, tiles, width, height);
                    return 0;
                }
                case Function.Stamp:
                {
                    int width = Size(stack, 3), height = Size(stack, 4);
                    float2 at = At(stack, 6);
                    bool groundOnly = C3Luau.Type(stack, 9) == C3Luau.Boolean && C3Luau.ToBoolean(stack, 9) != 0;
                    Stamp(Floats(stack, 1, (width + 1) * (height + 1)), Bytes(stack, 2, width * height * 4), width, height,
                        Text(stack, 5), Pattern(stack, 5, 7), at.x, at.y, groundOnly);
                    return 0;
                }
                case Function.Settle:
                {
                    int width = Size(stack, 2), height = Size(stack, 3);
                    Span<float> heights = Floats(stack, 1, (width + 1) * (height + 1));
                    foreach (int index in grounded)
                    {
                        GeneratedEnvironmentObject old = objects[index];
                        objects[index] = new GeneratedEnvironmentObject(old.Race, old.Basename, old.X,
                            C3GeneratorKernels.Ground(heights, old.X, old.Z, width, height), old.Z, old.OrientationX, old.OrientationZ,
                            old.ScaleX, old.ScaleY, old.ScaleZ);
                    }
                    return 0;
                }
                case Function.Ground:
                {
                    int width = Size(stack, 2), height = Size(stack, 3);
                    float2 at = At(stack, 4);
                    C3Luau.PushVector(stack, new float3(at.x,
                        C3GeneratorKernels.Ground(Floats(stack, 1, (width + 1) * (height + 1)), at.x, at.y, width, height), at.y));
                    return 1;
                }
                case Function.Object:
                {
                    float3 at = Position(stack, 3), facing = Position(stack, 4), scale = Position(stack, 5);
                    // On the ground unless the script says its position's height stands.
                    bool onGround = C3Luau.Type(stack, 6) != C3Luau.Boolean || C3Luau.ToBoolean(stack, 6) != 0;
                    if (onGround) grounded.Add(objects.Count);
                    objects.Add(new GeneratedEnvironmentObject(Text(stack, 1), Text(stack, 2), at.x, onGround ? 0f : at.y, at.z, facing.x,
                        facing.z, scale.x, scale.y, scale.z));
                    return 0;
                }
                case Function.Unit:
                {
                    float3 at = Position(stack, 3);
                    units.Add(new GeneratedStartingUnit(Integer(stack, 1), Text(stack, 2), at.x, at.y, at.z));
                    return 0;
                }
                case Function.DropObjects:
                {
                    string text = Text(stack, 1);
                    // Only on the cells of a grid that hold a value, where given.
                    bool within = C3Luau.Type(stack, 2) == C3Luau.Buffer;
                    int gridWidth = within ? Size(stack, 3) : 0, gridHeight = within ? Size(stack, 4) : 0;
                    ReadOnlySpan<byte> grid = within ? Bytes(stack, 2, gridWidth * gridHeight) : Span<byte>.Empty;
                    int only = within ? Integer(stack, 5) : 0;
                    var kept = new List<GeneratedEnvironmentObject>(objects.Count);
                    var keptGrounded = new List<int>(grounded.Count);
                    int next = 0;
                    for (int index = 0; index < objects.Count; index++)
                    {
                        bool ground = next < grounded.Count && grounded[next] == index;
                        if (ground) next++;
                        GeneratedEnvironmentObject item = objects[index];
                        if (item.Basename.Contains(text, StringComparison.Ordinal) && (!within || grid[
                                Math.Clamp((int)Math.Floor(item.Z + gridHeight / 2), 0, gridHeight - 1) * gridWidth +
                                Math.Clamp((int)Math.Floor(item.X + gridWidth / 2), 0, gridWidth - 1)] == only)) continue;
                        if (ground) keptGrounded.Add(kept.Count);
                        kept.Add(objects[index]);
                    }
                    C3Luau.PushNumber(stack, objects.Count - kept.Count);
                    objects.Clear();
                    objects.AddRange(kept);
                    grounded.Clear();
                    grounded.AddRange(keptGrounded);
                    return 1;
                }
                case Function.TilePoints:
                {
                    int width = Size(stack, 3), height = Size(stack, 4);
                    C3GeneratorKernels.TilePoints(Bytes(stack, 1, (width + 1) * (height + 1)), Bytes(stack, 2, width * height * 4), width,
                        height);
                    return 0;
                }
                case Function.TileCells:
                {
                    int width = Size(stack, 3), height = Size(stack, 4);
                    C3GeneratorKernels.TileCells(Bytes(stack, 1, width * height * 4), Bytes(stack, 2, (width + 1) * (height + 1)), width,
                        height);
                    return 0;
                }
                case Function.SmoothTiles:
                {
                    int width = Size(stack, 2), height = Size(stack, 3);
                    Files.SmoothTiles(Bytes(stack, 1, (width + 1) * (height + 1)), width, height, Sequence(stack, 4));
                    return 0;
                }
                case Function.SeasonTiles:
                {
                    int width = Size(stack, 3), height = Size(stack, 4);
                    Files.SeasonTiles(Bytes(stack, 1, width * height * 4), Floats(stack, 2, (width + 1) * (height + 1)), width, height,
                        Integer(stack, 5), C3Luau.Type(stack, 6) == C3Luau.Buffer ? Bytes(stack, 6, width * height) : Span<byte>.Empty);
                    return 0;
                }
                case Function.Choose:
                {
                    int stride = Size(stack, 2), offset = Integer(stack, 3), heightStride = Size(stack, 5), columns = Size(stack, 6),
                        rows = Size(stack, 7), sourceWidth = Size(stack, 11), sourceHeight = Size(stack, 12);
                    if (offset < 0 || stride < columns || heightStride < columns) throw new C3LuaException("the region does not fit its grid");
                    C3GeneratorKernels.Choose(Bytes(stack, 1, offset + (rows - 1) * stride + columns), stride, offset,
                        Floats(stack, 4, (rows - 1) * heightStride + columns), heightStride, columns, rows, Number(stack, 8),
                        Bytes(stack, 9, sourceWidth * sourceHeight), Bytes(stack, 10, sourceWidth * sourceHeight), sourceWidth,
                        sourceHeight);
                    return 0;
                }
                default:
                    throw new C3LuaException("the generator API has no such function");
            }
        }

        // The original's stand of a pattern on the pattern mask: a pattern
        // the library lacks stands anywhere, as the original's empty pattern
        // does.
        private bool Stand(Span<byte> mask, int width, int height, GeneratorPattern? pattern, float x, float z, bool mark)
        {
            if (pattern == null) return true;
            if (!occupied.TryGetValue(pattern, out (int Row, int Column)[]? cells))
                occupied.Add(pattern, cells = C3GeneratorKernels.Occupied(pattern));
            if (!C3GeneratorKernels.Fits(mask, width, height, pattern, cells, x, z)) return false;
            if (mark) C3GeneratorKernels.Mark(mask, width, height, pattern, cells, x, z);
            return true;
        }

        // A placement's ground, locks and objects: the original's stand of a
        // pattern on the map. An object stands on the ground unless its
        // pattern gives it a height; Settle gives the ground's once every
        // pattern stands, where the original follows each change by sectors.
        // groundOnly stamps the ground and locks of a scratch copy and leaves
        // the map's placements, objects and off-map ground alone.
        private void Stamp(Span<float> heights, Span<byte> navigation, int width, int height, string name,
            GeneratorPattern? pattern, float x, float z, bool groundOnly)
        {
            if (!groundOnly) placements.Add(new GeneratorPlacement(name, x, z));
            if (pattern == null) return;
            if (!groundOnly) C3GeneratorKernels.StampWater(pattern, x, z, heights, width, height, waterFields);
            C3GeneratorKernels.StampHeights(pattern, x, z, heights, width, height);
            if (pattern.HeightFieldSmooth)
                C3GeneratorKernels.SmoothEdges(pattern, x, z, heights, width, height, groundOnly ? scratchExterior : exterior);
            if (pattern.CollisionStand) C3GeneratorKernels.StampNavigation(pattern, x, z, navigation, width, height);
            if (!groundOnly) C3GeneratorKernels.StampObjects(pattern, x, z, Files, collidable, objects, grounded);
        }

        private int PushConfig(IntPtr stack)
        {
            C3GeneratorConfigRow config = Files.Config;
            C3Luau.CreateTable(stack, 0, 5);
            PushTerrainTypes(stack, config);
            C3Luau.SetField(stack, -2, C3Luau.Key("terrain_types"));
            C3Luau.CreateTable(stack, config.Groups.Length, 0);
            for (int index = 0; index < config.Groups.Length; index++)
            {
                C3GeneratorGroupRow group = config.Groups[index];
                C3Luau.CreateTable(stack, 0, 2);
                C3Luau.Push(stack, group.Name);
                C3Luau.SetField(stack, -2, C3Luau.Key("name"));
                C3Luau.CreateTable(stack, group.Choices.Length, 0);
                for (int choice = 0; choice < group.Choices.Length; choice++)
                {
                    C3Luau.CreateTable(stack, 0, 2);
                    C3Luau.Push(stack, group.Choices[choice].Pattern);
                    C3Luau.SetField(stack, -2, C3Luau.Key("pattern"));
                    C3Luau.PushNumber(stack, C3Numeric.F32(group.Choices[choice].Frequency));
                    C3Luau.SetField(stack, -2, C3Luau.Key("frequency"));
                    C3Luau.SetIndex(stack, -2, choice + 1);
                }
                C3Luau.SetField(stack, -2, C3Luau.Key("choices"));
                C3Luau.SetIndex(stack, -2, index + 1);
            }
            C3Luau.SetField(stack, -2, C3Luau.Key("groups"));
            C3Luau.Push(stack, Files.Library.LowTileBitmap);
            C3Luau.SetField(stack, -2, C3Luau.Key("low_tiles"));
            C3Luau.Push(stack, Files.Library.HighTileBitmap);
            C3Luau.SetField(stack, -2, C3Luau.Key("high_tiles"));
            C3GeneratorCoastRow coast = Files.Library.Coast;
            C3Luau.CreateTable(stack, 0, 3);
            C3Luau.PushNumber(stack, coast.WaterHeight);
            C3Luau.SetField(stack, -2, C3Luau.Key("water_height"));
            C3Luau.PushNumber(stack, coast.ShoreHeight);
            C3Luau.SetField(stack, -2, C3Luau.Key("shore_height"));
            C3Luau.CreateTable(stack, coast.Tiles.Length, 0);
            for (int index = 0; index < coast.Tiles.Length; index++)
            {
                C3Luau.Push(stack, coast.Tiles[index]);
                C3Luau.SetIndex(stack, -2, index + 1);
            }
            C3Luau.SetField(stack, -2, C3Luau.Key("tiles"));
            C3Luau.SetField(stack, -2, C3Luau.Key("coast"));
            return 1;
        }

        // The seasons the terrain shows apart, rising: summer, winter and
        // desert always, autumn and spring where a package brings their
        // palettes.
        // The terrain types with their masks, a list on the stack.
        private static void PushTerrainTypes(IntPtr stack, C3GeneratorConfigRow config)
        {
            C3Luau.CreateTable(stack, config.TerrainTypes.Length, 0);
            for (int index = 0; index < config.TerrainTypes.Length; index++)
            {
                C3GeneratorTerrainRow terrain = config.TerrainTypes[index];
                C3Luau.CreateTable(stack, 0, 2);
                C3Luau.Push(stack, terrain.Path);
                C3Luau.SetField(stack, -2, C3Luau.Key("path"));
                C3Luau.CreateTable(stack, terrain.Masks.Length, 0);
                for (int mask = 0; mask < terrain.Masks.Length; mask++)
                {
                    C3Luau.CreateTable(stack, 0, 2);
                    C3Luau.Push(stack, terrain.Masks[mask].Name);
                    C3Luau.SetField(stack, -2, C3Luau.Key("name"));
                    C3Luau.Push(stack, terrain.Masks[mask].File);
                    C3Luau.SetField(stack, -2, C3Luau.Key("file"));
                    C3Luau.SetIndex(stack, -2, mask + 1);
                }
                C3Luau.SetField(stack, -2, C3Luau.Key("masks"));
                C3Luau.SetIndex(stack, -2, index + 1);
            }
        }

        private int PushSeasons(IntPtr stack)
        {
            // Before any run too: the generator stage reads the terrain presets.
            int[] seasons = (files?.Library ?? C3GeneratorStage.For(gameRoot, addons).Library).Seasons;
            C3Luau.CreateTable(stack, seasons.Length, 0);
            for (int index = 0; index < seasons.Length; index++)
            {
                C3Luau.PushNumber(stack, seasons[index]);
                C3Luau.SetIndex(stack, -2, index + 1);
            }
            return 1;
        }

        // The pattern a call names, posed as the two arguments from `turn`
        // say: mirrored west to east, then turned clockwise seen from above
        // by a multiple of 90 degrees. The pattern is remapped once and
        // every stamp reads it as it reads any other. Null where the
        // library has no such pattern.
        private GeneratorPattern? Pattern(IntPtr stack, int name, int turn)
        {
            int degrees = Optional(stack, turn, 0);
            if (degrees % 90 != 0) throw new C3LuaException($"argument {turn} must be a multiple of 90 degrees");
            var key = (Text(stack, name), (degrees / 90 % 4 + 4) % 4, C3Luau.ToBoolean(stack, turn + 1) != 0);
            if (posed.TryGetValue(key, out GeneratorPattern? pattern)) return pattern;
            if (Files.TryLoadPattern(key.Item1, out GeneratorPattern? loaded))
                pattern = (key.Item3 ? loaded.Mirrored() : loaded).Turned(key.Item2);
            posed.Add(key, pattern);
            return pattern;
        }

        private static int PushPattern(IntPtr stack, GeneratorPattern? pattern)
        {
            if (pattern == null) return 0;
            C3Luau.CreateTable(stack, 0, 7);
            C3Luau.Push(stack, pattern.Name);
            C3Luau.SetField(stack, -2, C3Luau.Key("name"));
            C3Luau.PushNumber(stack, pattern.Width);
            C3Luau.SetField(stack, -2, C3Luau.Key("width"));
            C3Luau.PushNumber(stack, pattern.Height);
            C3Luau.SetField(stack, -2, C3Luau.Key("height"));
            C3Luau.PushPoint(stack, new float2(pattern.OffsetX, pattern.OffsetZ));
            C3Luau.SetField(stack, -2, C3Luau.Key("offset"));
            C3Luau.PushBoolean(stack, pattern.TilesStand ? 1 : 0);
            C3Luau.SetField(stack, -2, C3Luau.Key("tiles"));
            C3Luau.PushBoolean(stack, pattern.HeightFieldStand ? 1 : 0);
            C3Luau.SetField(stack, -2, C3Luau.Key("heights"));
            C3Luau.PushNumber(stack, pattern.Objects.Count);
            C3Luau.SetField(stack, -2, C3Luau.Key("objects"));
            return 1;
        }

        // An image file as RGBA bytes, rows from its top. "@<addon id>/<path>"
        // names a file of an addon's package, as its modules are required; a
        // relative path a file of the game, the Workshop mod loaded last that
        // holds it over the game's, as the generator stage reads the game.
        private int PushImage(IntPtr stack, string file)
        {
            string path = PackageFile(file) ?? throw new C3LuaException("an image is read from the game or the generator's packages");
            C3Rgba32[] pixels;
            int width, height;
            if (path.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase))
            {
                C3DecodedBitmap bitmap = C3BitmapReader.ReadBmp(path);
                (pixels, width, height) = (bitmap.Pixels, bitmap.Width, bitmap.Height);
            }
            else
            {
                C3TgaImage image = C3ImageReader.LoadTga(path);
                (pixels, width, height) = (image.Pixels, image.Width, image.Height);
            }

            C3Luau.PushBuffer(stack, MemoryMarshal.AsBytes(pixels.AsSpan(0, width * height)));
            C3Luau.PushNumber(stack, width);
            C3Luau.PushNumber(stack, height);
            return 3;
        }

        // The file a path names, inside the root it names; null where it
        // leaves that root.
        private string? PackageFile(string file)
        {
            if (!file.StartsWith("@", StringComparison.Ordinal))
            {
                if (Path.IsPathRooted(C3FileResolver.Normalise(file)))
                    return C3FileResolver.Inside(addons.Select(addon => addon.Directory).Append(gameRoot), file);
                return C3FileResolver.Find(addons.Overlaid.Select(addon => addon.Directory), file) ??
                    C3FileResolver.Resolve(gameRoot, file);
            }

            if (!C3GameRoot.Split(file, out string alias, out string path)) throw new C3LuaException($"{file} names no file of a package");
            if (alias == C3GameRoot.AddressId) return C3FileResolver.Resolve(gameRoot, path);
            // A package goes by its id, a Workshop mod by its addon id.
            if (addons.FirstOrDefault(addon => string.Equals(addon.Id, alias, StringComparison.OrdinalIgnoreCase)) is { } named)
                return C3FileResolver.Resolve(named.Directory, path);
            throw new C3LuaException($"no package {alias} is loaded");
        }

        // A folder's files by their addresses, in name order, as gen.image
        // reads them; none where the folder is not there.
        private int PushFiles(IntPtr stack, string folder)
        {
            string directory = PackageFile(folder.TrimEnd('/')) ??
                throw new C3LuaException("files are listed in the game or the generator's packages");
            string[] names = Directory.Exists(directory)
                ? Directory.EnumerateFiles(directory).Select(Path.GetFileName).OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray()
                : Array.Empty<string>();
            C3Luau.CreateTable(stack, names.Length, 0);
            for (int index = 0; index < names.Length; index++)
            {
                C3Luau.Push(stack, folder.TrimEnd('/') + "/" + names[index]);
                C3Luau.SetIndex(stack, -2, index + 1);
            }
            return 1;
        }

        private static int PushIndices(IntPtr stack, List<uint> indices)
        {
            C3Luau.PushBuffer(stack, MemoryMarshal.AsBytes(indices.ToArray().AsSpan()));
            C3Luau.PushNumber(stack, indices.Count);
            return 2;
        }

        private GeneratorRandom Sequence(IntPtr stack, int index)
        {
            int id = Integer(stack, index);
            return id >= 1 && id <= sequences.Count ? sequences[id - 1] : throw new C3LuaException($"argument {index} is no random sequence");
        }

        // A point of the map: a vector's x and z.
        private static float2 At(IntPtr stack, int index) =>
            C3Luau.Point(stack, index) ?? throw new C3LuaException($"argument {index} must be a vector");

        // A position with its height, a facing or a scale: a vector's three components.
        private static float3 Position(IntPtr stack, int index) =>
            C3Luau.ToVector(stack, index) ?? throw new C3LuaException($"argument {index} must be a vector");

        private static float Number(IntPtr stack, int index) => C3Luau.Type(stack, index) == C3Luau.Number
            ? (float)C3Luau.ToNumber(stack, index)
            : throw new C3LuaException($"argument {index} must be a number");

        private static int Integer(IntPtr stack, int index)
        {
            if (C3Luau.Type(stack, index) != C3Luau.Number) throw new C3LuaException($"argument {index} must be a number");
            double value = Math.Floor(C3Luau.ToNumber(stack, index));
            return value >= int.MinValue && value <= int.MaxValue ? (int)value : unchecked((int)(long)value);
        }

        private static int Optional(IntPtr stack, int index, int fallback) =>
            C3Luau.Type(stack, index) == C3Luau.Nil ? fallback : Integer(stack, index);

        // A width, height or count: positive and small enough that no
        // product of two overflows a buffer's size.
        private static int Size(IntPtr stack, int index)
        {
            int value = Integer(stack, index);
            return value is >= 1 and <= 16384 ? value : throw new C3LuaException($"argument {index} must be a size from 1 to 16384");
        }

        private static float Radius(IntPtr stack, int index)
        {
            float value = Number(stack, index);
            return value is >= 0 and <= 4096 ? value : throw new C3LuaException($"argument {index} must be a radius up to 4096");
        }

        private static string Text(IntPtr stack, int index) =>
            C3Luau.Text(stack, index) ?? throw new C3LuaException($"argument {index} must be a string");

        private static Span<byte> Bytes(IntPtr stack, int index, long minimum)
        {
            Span<byte> bytes = C3Luau.Type(stack, index) == C3Luau.Buffer ? C3Luau.BufferBytes(stack, index)
                : throw new C3LuaException($"argument {index} must be a buffer");
            return bytes.Length >= minimum ? bytes
                : throw new C3LuaException($"argument {index} is a buffer of {bytes.Length} bytes where {minimum} are needed");
        }

        private static Span<float> Floats(IntPtr stack, int index, long minimum) =>
            MemoryMarshal.Cast<byte, float>(Bytes(stack, index, minimum * 4));
    }
}
