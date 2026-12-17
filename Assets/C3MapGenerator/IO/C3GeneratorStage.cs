// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using C3Lua;
using C3Runtime;

namespace C3MapGenerator.IO
{
    // The map generator's configuration: the terrain types with their mask
    // files and the pattern groups.
    [C3LuaRecord(Columns = true)]
    internal struct C3GeneratorConfigRow
    {
        public C3GeneratorTerrainRow[] TerrainTypes;
        public C3GeneratorGroupRow[] Groups;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3GeneratorTerrainRow
    {
        public string Path;
        public C3GeneratorMaskRow[] Masks;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3GeneratorMaskRow
    {
        public string Name;
        public string File;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3GeneratorGroupRow
    {
        public string Name;
        public C3GeneratorChoiceRow[] Choices;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3GeneratorChoiceRow
    {
        public string Pattern;
        public float Frequency;
    }

    // What the generator reads besides its configuration.
    [C3LuaRecord(Columns = true)]
    internal struct C3GeneratorLibraryRow
    {
        public C3GeneratorObjectRow[] Objects;
        public string[] TileNames;
        // The summer palette's tiles in a map's numbering.
        public string[] PaletteTileNames;
        public C3GeneratorSmoothListRow[] SmoothLists;
        public string LowTileBitmap;
        public string HighTileBitmap;
        public C3GeneratorPatternFileRow[] Patterns;
        // An object whose base name holds one of these keeps the scale it
        // is placed at, whatever its prop's scale range.
        public string[] ExactScaleNames;
        public C3GeneratorDesertRow Desert;
        public C3GeneratorCoastRow Coast;
        // The seasons the terrain shows apart, rising, in the generator's
        // numbers (gen.seasons).
        public int[] Seasons;
    }

    // How a desert map shows the other seasons' tiles.
    [C3LuaRecord(Columns = true)]
    internal struct C3GeneratorDesertRow
    {
        // The first of the palette's desert presets: from it on, a palette
        // tile is a desert preset, numbered apart from the tile library.
        public string FirstPreset;
        public C3GeneratorTileSwapRow[] Tiles;
        // Bare rock turns to its own tile where its point stands between
        // the low and high heights, outside the gap between gap_low and
        // gap_high.
        public string BareRock;
        public string BareRockTile;
        public float BareRockLow;
        public float BareRockHigh;
        public float BareRockGapLow;
        public float BareRockGapHigh;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3GeneratorTileSwapRow
    {
        public string From;
        public string To;
    }

    // The generator's water and coast: ground below the water height is
    // water, a vertex below the shore height under water takes a coast tile
    // by the way its ground falls, one of eight tiles a 45-degree sector,
    // from east (-22.5 to 22.5 degrees) round, the last sector taking every
    // facing past the seventh.
    [C3LuaRecord(Columns = true)]
    internal struct C3GeneratorCoastRow
    {
        public double WaterHeight;
        public double ShoreHeight;
        public string[] Tiles;
    }

    // An environment object as the generator's scripts read its prop file.
    [C3LuaRecord(Columns = true)]
    internal struct C3GeneratorObjectRow
    {
        public string Stem;
        public string BaseName;
        public string Error;
        public bool CollisionEnabled;
        public float DefaultScaleX;
        public float DefaultScaleY;
        public float DefaultScaleZ;
        public bool RandomScale;
        public float MinimumScaleFactor;
        public float MaximumScaleFactor;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3GeneratorSmoothListRow
    {
        public C3GeneratorSmoothGroupRow[] Groups;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3GeneratorSmoothGroupRow
    {
        public C3GeneratorSmoothTileRow[] Choices;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3GeneratorSmoothTileRow
    {
        public string TileName;
        public float Probability;
    }

    // A pattern's binary file by the pattern's name.
    [C3LuaRecord(Columns = true)]
    internal struct C3GeneratorPatternFileRow
    {
        public string Name;
        public string File;
    }

    // A pattern's metadata from the pattern library.
    [C3LuaRecord(Columns = true)]
    internal struct C3GeneratorPatternRow
    {
        public string Name;
        public int Width;
        public int Height;
        public bool TilesStand;
        public bool GameObjectsStand;
        public bool HeightFieldStand;
        public bool HeightFieldReplace;
        public bool HeightFieldReplaceForWater;
        public bool HeightFieldUseRandomScale;
        public float HeightFieldMinScale;
        public float HeightFieldMaxScale;
        public float HeightFieldScale;
        public float TerrainScale;
        public float ObjectsScale;
        public bool HeightFieldSmooth;
        public int HeightFieldSmoothRadius;
        public float HeightFieldSmoothFactor;
        public int HeightFieldSmoothOffset;
        public bool MaskStand;
        public bool InverseMaskStand;
        public bool CollisionStand;
        public float OffsetX;
        public float OffsetZ;
        public bool ObjectsOffset;
        public bool ObjectsHeightOffset;
        public bool IgnoreMatrix;
        public bool ObjectAutoOffset;
        public float HeightFieldMin;
        public float HeightFieldOffset;
        public C3GeneratorPatternObjectRow[] Objects;
        public C3GeneratorPatternWaterRow[] WaterFields;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3GeneratorPatternWaterRow
    {
        public float Width;
        public float Height;
        public float X;
        public float Y;
        public float Z;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3GeneratorPatternObjectRow
    {
        public string Race;
        public string BaseName;
        public C3GeneratorVectorRow Position;
        public C3GeneratorVectorRow Direction;
        public C3GeneratorVectorRow Up;
        public C3GeneratorVectorRow Scaling;
    }

    [C3LuaRecord(Columns = true)]
    internal struct C3GeneratorVectorRow
    {
        public float X;
        public float Y;
        public float Z;
        public float W;
    }

    // The loader's map generator stage for one game and the Workshop mods a
    // match loads: Lua reads what the generator works from, as the
    // original's generator scripts read it (the base game package), a mod's file over the game's. The state lives on,
    // holding the pattern library, so a pattern's metadata is read when the
    // generator first asks for it.
    internal sealed class C3GeneratorStage
    {
        private const double LimitSeconds = 600;

        [C3ProcessShared("one generator stage per game root and its mods' folders, read from those alone")]
        private static readonly ConcurrentDictionary<string, (string Stamp, Lazy<C3GeneratorStage> Load)> Stages = new(
            Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        private readonly string gameRoot;
        // The mods' folders whose files lie over the game's, the one loaded
        // last first, then the game's.
        private readonly string[] roots;
        // Every mod, an address or a cfg path may name any of them.
        private readonly IReadOnlyList<C3Addon> items;
        // Every mod's folder, then the game's.
        private readonly string[] loaded;
        private readonly C3DataStage stage;
        private readonly IReadOnlyDictionary<string, C3DataStage.HostCall> hostCalls;
        // Files a test's game cannot read, for the call under way (C3GameInstallation.UnreadableGeneratorFile).
        private Func<string, bool>? unreadable;
        private readonly Lazy<C3GeneratorLibraryRow> library;
        // The game's own configuration, read once: the menus ask for it on
        // the main thread.
        private readonly Lazy<C3GeneratorConfigRow> installed;
        private readonly Dictionary<string, C3GeneratorPatternRow?> patterns = new(StringComparer.OrdinalIgnoreCase);

        private C3GeneratorStage(string gameRoot, C3AddonSet addons)
        {
            this.gameRoot = gameRoot;
            items = addons.Items;
            roots = addons.Overlaid.Select(item => item.Directory).Append(gameRoot).ToArray();
            loaded = items.Reverse().Select(item => item.Directory).Append(gameRoot).ToArray();
            hostCalls = new Dictionary<string, C3DataStage.HostCall>
            {
                ["path"] = (stack, name) =>
                {
                    C3Luau.Push(stack, Find(name));
                    return 1;
                },
                ["file"] = (stack, name) =>
                {
                    if (File.Exists(Find(name))) C3Luau.Push(stack, Find(name));
                    else C3Luau.PushNil(stack);
                    return 1;
                },
                ["text"] = (stack, name) =>
                {
                    C3Luau.Push(stack, Text(Find(name), unreadable));
                    return 1;
                },
                // Every root's own copy of a file, the topmost first.
                ["layers"] = (stack, name) =>
                {
                    C3Luau.Push(stack, string.Join("\n", roots.Select(root => Within(root, name)).Where(File.Exists)));
                    return 1;
                },
                // A folder's entries in every root, each name once.
                ["list"] = (stack, name) =>
                {
                    var entries = new List<string>();
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string root in Addressed(name) is { } one ? new[] { one } : roots)
                    {
                        string directory = Under(root, name);
                        if (!Directory.Exists(directory)) continue;
                        foreach (string listed in Directory.EnumerateDirectories(directory).Select(entry => Path.GetFileName(entry) + "/")
                                     .Concat(Directory.EnumerateFiles(directory).Select(Path.GetFileName)))
                            if (seen.Add(listed)) entries.Add(listed);
                    }

                    C3Luau.Push(stack, string.Join("\n", entries));
                    return 1;
                }
            };
            // A read that failed (a file another process held) is tried again, not kept.
            library = new Lazy<C3GeneratorLibraryRow>(() => C3GeneratorRecords.ReadC3GeneratorLibraryRowColumns(
                new C3LuaColumns(Run("generator_library", null, nameof(C3GeneratorLibraryRow))!), 1)[0],
                System.Threading.LazyThreadSafetyMode.PublicationOnly);
            installed = new Lazy<C3GeneratorConfigRow>(() => Read(null, null), System.Threading.LazyThreadSafetyMode.PublicationOnly);
            // The stage reads the original's generator data alone: it lays no package.
            stage = new C3DataStage("generator", null, 0, LimitSeconds, C3GeneratorRecords.Schema);
        }

        // addons: what a match loads; its Workshop mods' files win over the
        // game's, a later one's over an earlier one's. Its packages hold no
        // generator data of the original.
        public static C3GeneratorStage For(string gameRoot, C3AddonSet? addons = null)
        {
            string root = Path.GetFullPath(gameRoot.Trim());
            C3AddonSet read = new((addons ?? C3AddonSet.Empty).Items);
            string key = root + "\n" + read.Key;
            string stamp = read.ContentStamp();
            // Only the published lazy may create a native stage. A failed
            // constructor can be retried without removing a later entry.
            if (!Stages.TryGetValue(key, out var pending) || pending.Stamp != stamp)
            {
                var next = (stamp, new Lazy<C3GeneratorStage>(() => new C3GeneratorStage(root, read),
                    System.Threading.LazyThreadSafetyMode.ExecutionAndPublication));
                pending = Stages.AddOrUpdate(key, next, (_, current) => current.Stamp == stamp ? current : next);
            }
            try
            {
                return pending.Load.Value;
            }
            catch
            {
                ((ICollection<KeyValuePair<string, (string, Lazy<C3GeneratorStage>)>>)Stages).Remove(new(key, pending));
                throw;
            }
        }

        public C3GeneratorLibraryRow Library => library.Value;

        // text: the configuration a match brings, else the game's own.
        // unreadable: files a test's game cannot read (C3GameInstallation.UnreadableGeneratorFile).
        public C3GeneratorConfigRow Config(string? text, Func<string, bool>? unreadable = null) =>
            text == null && unreadable == null ? installed.Value : Read(text, unreadable);

        private C3GeneratorConfigRow Read(string? text, Func<string, bool>? unreadable) =>
            C3GeneratorRecords.ReadC3GeneratorConfigRowColumns(
                new C3LuaColumns(Run("generator_config", text, nameof(C3GeneratorConfigRow), unreadable)!), 1)[0];

        // A pattern's metadata by its name, or null where the library has none.
        public C3GeneratorPatternRow? Pattern(string name)
        {
            lock (stage)
            {
                if (patterns.TryGetValue(name, out C3GeneratorPatternRow? known)) return known;
                byte[]? packed = Run("generator_pattern", name, nameof(C3GeneratorPatternRow));
                C3GeneratorPatternRow? row = packed == null
                    ? null
                    : C3GeneratorRecords.ReadC3GeneratorPatternRowColumns(new C3LuaColumns(packed), 1)[0];
                patterns.Add(name, row);
                return row;
            }
        }

        // Calls an entry with its argument, when it takes one, and the name of
        // the record to pack; null where the entry returns nil.
        private byte[]? Run(string entry, string? argument, string record, Func<string, bool>? unreadable = null)
        {
            lock (stage)
            {
                this.unreadable = unreadable;
                try
                {
                    return stage.Call(entry, stack =>
                    {
                        int arguments = 1;
                        if (entry != "generator_library")
                        {
                            if (argument == null) C3Luau.PushNil(stack);
                            else C3Luau.Push(stack, argument);
                            arguments = 2;
                        }

                        C3Luau.Push(stack, record);
                        return arguments;
                    }, stack => C3Luau.Type(stack, -1) == C3Luau.Nil ? null : C3Luau.Bytes(stack, -1), hostCalls);
                }
                catch (C3LuaException exception)
                {
                    throw new InvalidDataException(exception.Message, exception);
                }
                finally
                {
                    this.unreadable = null;
                }
            }
        }

        // The file a path of the game names: the mod's that holds it, else the
        // game's, whether or not it exists. A file the stage already found
        // names itself.
        private string Find(string path)
        {
            if (Path.IsPathRooted(C3FileResolver.Normalise(path))) return C3FileResolver.Inside(loaded, path) ?? throw Escapes(path);

            return Addressed(path) ?? ItemPath(path) ?? C3FileResolver.Find(roots, path) ?? Within(gameRoot, path);
        }

        // A Workshop mod's generator cfg names its own files from the game's
        // folder, ../../workshop/content/<app>/<item>/..., as Steam lays the
        // two out: such a path is the file in the loaded mod of that item,
        // wherever it is installed. One naming a mod the match does not
        // load is refused, as is any other path that leaves the roots.
        private static readonly System.Text.RegularExpressions.Regex ItemPattern = new(
            @"^\.\.[\\/]\.\.[\\/]workshop[\\/]content[\\/]333420[\\/](\d+)(?:[\\/](.*))?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        private string? ItemPath(string path)
        {
            System.Text.RegularExpressions.Match match = ItemPattern.Match(path);
            if (!match.Success) return null;
            string item = match.Groups[1].Value;
            C3Addon found = items.LastOrDefault(each => each.Legacy!.Item.ToString(CultureInfo.InvariantCulture) == item)
                ?? throw new InvalidDataException($"The generator cfg names Steam Workshop item {item}, which the match does not load: {path}");
            return Within(found.Directory, match.Groups[2].Value);
        }

        // An address's file: @game/<path> the game's own,
        // @<item id>/<path> that loaded Workshop mod's, whatever else is laid
        // over the game; null for a path without the prefix.
        private string? Addressed(string path)
        {
            if (!C3GameRoot.Split(path, out string id, out string relative)) return null;
            if (id == C3GameRoot.AddressId) return Within(gameRoot, relative);
            C3Addon found = items.LastOrDefault(each => each.Id == id)
                ?? throw new InvalidDataException($"The address '{path}' names '{id}', which the match does not load.");
            return Within(found.Directory, relative);
        }

        // A path under a root, or the file it addresses, or under the
        // Workshop mod it names (ItemPath); one that leaves it is refused.
        private string Under(string root, string relative) => Addressed(relative) ?? ItemPath(relative) ?? Within(root, relative);

        // A path under a root; one that leaves it is refused.
        private static string Within(string root, string relative) => C3FileResolver.Resolve(root, relative) ?? throw Escapes(relative);

        private static InvalidDataException Escapes(string path) => new($"The generator's path escapes the game root: {path}");

        // A file's bytes without a byte order mark: the scripts read text.
        private static byte[] Text(string file, Func<string, bool>? unreadable)
        {
            if (unreadable?.Invoke(file) == true) throw new IOException($"{file} cannot be read.");
            byte[] bytes = File.ReadAllBytes(file);
            return bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? bytes[3..] : bytes;
        }
    }
}
