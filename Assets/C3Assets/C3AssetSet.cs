// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using C3Lua;
using C3Objects;
using C3Runtime;
using C3Assets;

namespace C3Assets
{
    // The file an asset key names under the roots a stage ran with.
    [C3LuaRecord(Columns = true)]
    internal struct C3AssetFileRow
    {
        public string Key;
        public string File;
    }

    // An asset the engine asks for by what it is for: a file, or the name
    // of a row of the stage's catalogs (an object, effect or cloud material)
    // where the role is one of those.
    [C3LuaRecord(Columns = true)]
    internal struct C3NamedAssetRow
    {
        public string Name;
        public C3AssetPath Asset;
        public string Value;
    }

    // Why a catalog of the stage did not build.
    [C3LuaRecord(Columns = true)]
    internal struct C3AssetErrorRow
    {
        public string Catalog;
        public string Message;
    }

    // Everything the asset stage hands over.
    [C3LuaRecord(Columns = true, Sdk = "data")]
    internal struct C3AssetData
    {
        public C3ObjectNameRow[] ObjectNames;
        public C3ObjectRow[] Objects;
        public C3ActorRow[] Actors;
        public C3AnimationCycleLibraryRow[] CycleLibraries;
        public C3AnimationFixRow[] AnimationFixes;
        public C3ShaderRow[] Shaders;
        public C3ObjectSmokeRow[] Smoke;
        public C3WallCustomRow[] Walls;
        public C3ObjectMaterialRow[] Materials;
        public C3ObjectMaterialRow[] BrushMaterials;
        public C3Effects.C3EffectGroupRow[] Effects;
        public C3Effects.C3EffectSourceRow[] EffectSources;
        public C3Effects.C3EffectMaterialRow[] EffectMaterials;
        public C3Audio.C3SoundRow[] Sounds;
        public C3Audio.C3NamedSoundRow[] SoundRoles;
        public C3Rendering.C3CloudConfigurationRow Clouds;
        public C3Decals.C3DecalRow[] Decals;
        public C3ObjectMaterialRow[] DecalMaterials;
        public C3LensFlares.C3LensFlareRow[] LensFlares;
        public C3Water.C3WaterLibraryRow Water;
        public C3Rendering.C3DefaultEnvironmentRow Environment;
        public C3Rendering.C3DefaultLightRow DefaultLight;
        public C3Rendering.C3Vector3Row SkydomeScale;
        public C3Rendering.C3EnvironmentColorsRow Colors;
        public C3Rendering.C3PostEffectsRow PostEffects;
        public C3Rendering.C3RenderProfileRow RenderProfile;
        public C3ObjectMaterialRow TerrainReference;
        public C3Rendering.C3DefaultCameraRow Camera;
        public C3Terrain.C3TerrainRow Terrain;
        public C3UI.Assets.C3HudRow Hud;
        public C3UI.Assets.C3MinimapRow Minimap;
        public float MenuProgressInterval;
        public C3UI.Assets.C3BuildingHotkeyRow[] BuildingHotkeys;
        public C3TextsRow Texts;
        public C3UI.Screens.Menu.C3MissionsRow Missions;
        // The folder the original keeps its maps in, whether or not it exists.
        public string MapsFolder;
        public C3NamedAssetRow[] Named;
        public C3AssetErrorRow[] Errors;
        // What a catalog left out but still built without: logged once,
        // when the data is first built.
        public C3AssetErrorRow[] Warnings;
        public C3AssetFileRow[] Files;
    }

    // The original's asset catalogs as Lua built them for one set of roots:
    // the game, the asset overrides before it and the content layers after
    // it (the base game package). C# never names
    // a file of the original: rows carry asset keys, and File answers the
    // file a key names under these roots.
    internal sealed class C3AssetSet
    {
        // What the stage's layers may take: script time in all, and memory,
        // some six times what the base game's layer holds.
        private const double LimitSeconds = 600;
        private const long MemoryBytes = 2L << 30;

        [C3Runtime.C3ProcessShared("content-keyed by game root, override roots and addon set")]
        private static readonly ConcurrentDictionary<string, (string Stamp, Lazy<C3AssetSet> Load)> Sets = new(PathComparer());

        private readonly string[] overrideRoots, overlaid, contentOnly;
        private readonly Dictionary<string, string> packageRoots = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> files = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, C3ObjectRow> objects = new(StringComparer.OrdinalIgnoreCase);

        private C3AssetSet(string gameRoot, string[] overrideRoots, C3AddonSet addons, C3LoadProgress? progress)
        {
            GameRoot = gameRoot;
            if (!Directory.Exists(GameRoot)) throw new DirectoryNotFoundException(GameRoot);
            this.overrideRoots = overrideRoots;
            Addons = addons;
            // An original Workshop item among the addons overlays the game
            // whole, the later item's file winning, unless its adapter reads
            // it by address alone. A folder with our manifest is a package
            // however it lays out its art: it never overlays the game.
            overlaid = addons.Overlaid.Select(addon => addon.Directory).ToArray();
            contentOnly = overrideRoots.Where(root => !C3LegacyAddons.LoadsWhole(root)).ToArray();
            foreach ((string id, string folder) in C3LuaState.Packages(addons))
                packageRoots[id] = folder;
            using (C3LoadProfiler.Measure(progress, "game assets/asset stage")) Data = Run();
            foreach (C3AssetErrorRow warning in Data.Warnings ?? Array.Empty<C3AssetErrorRow>())
                UnityEngine.Debug.LogWarning($"Asset catalog {warning.Catalog}: {warning.Message}");
            foreach (C3AssetFileRow file in Data.Files) files[file.Key] = file.File;
            foreach (C3ObjectRow row in Data.Objects ?? Array.Empty<C3ObjectRow>()) objects[row.Key] = row;
            Hotkeys = Data.BuildingHotkeys is { Length: > 0 } hotkeys
                ? C3Hotkeys.WithBuildings(hotkeys.Select(row => new C3BuildingHotkey(row.Building,
                    Enum.TryParse(row.Key, true, out UnityEngine.InputSystem.Key key) ? key : UnityEngine.InputSystem.Key.None,
                    row.Group)).ToArray())
                : C3Hotkeys.Definitions;
        }

        public string GameRoot { get; }
        // The addons laid over the core packages.
        public C3AddonSet Addons { get; }
        public C3AssetData Data { get; }
        public IReadOnlyList<C3HotkeyDefinition> Hotkeys { get; }

        // A set built here reports its stage to progress.
        public static C3AssetSet ForGameRoot(string gameRoot, C3LoadProgress? progress = null) =>
            For(gameRoot, Array.Empty<string>(), C3AddonSet.Empty, progress);

        public static C3AssetSet ForOverrides(string gameRoot, params string[] overrideRoots) =>
            For(gameRoot, overrideRoots, C3AddonSet.Empty, null);

        public static C3AssetSet ForContent(string gameRoot, C3AddonSet addons, C3LoadProgress? progress = null) =>
            For(gameRoot, Array.Empty<string>(), addons, progress);

        internal static bool ContentReady(string gameRoot, C3AddonSet addons)
        {
            string root = Path.GetFullPath(gameRoot.Trim());
            return Sets.TryGetValue(Key(root, Array.Empty<string>(), addons), out var loading) && loading.Load.IsValueCreated;
        }

        public static C3AssetSet ForActiveContent(C3Process process, string gameRoot, C3AddonSet addons,
            C3LoadProgress? progress = null)
        {
            process.Settings.InitializeAssets();
            return For(gameRoot, process.Install.Overrides.Roots, addons, progress);
        }

        public static C3AssetSet ForActiveGameRoot(C3Process process, string gameRoot, C3LoadProgress? progress = null) =>
            ForActiveContent(process, gameRoot, C3AddonSet.Empty, progress);

        // ForActiveContent with the stage run off the calling thread.
        public static Task<C3AssetSet> ForActiveContentAsync(
            C3Process process, string gameRoot, C3AddonSet addons, C3LoadProgress? progress = null)
        {
            process.Settings.InitializeAssets();
            IReadOnlyList<string> overrides = process.Install.Overrides.Roots;
            return Task.Run(() => For(gameRoot, overrides, addons, progress));
        }

        // Runs the stage, off the calling thread, for every set built under
        // the active override roots as it will be under these: a change of
        // overrides then finds its sets built instead of running the stage
        // where it lands. Sets built under other roots, such as the game's
        // own, never follow the overrides; with the same roots, nothing runs.
        public static Task PrepareAsync(C3Process process, IReadOnlyList<string> overrides)
        {
            process.Settings.InitializeAssets();
            string[] active = process.Install.Overrides.Roots.Select(Path.GetFullPath).ToArray();
            string[] next = overrides.Select(Path.GetFullPath).ToArray();
            if (active.SequenceEqual(next, PathComparer())) return Task.CompletedTask;
            C3AssetSet[] built = Sets.Values.Select(entry => entry.Load).Where(set => set.IsValueCreated)
                .Select(set => set.Value).Where(set => set.overrideRoots.SequenceEqual(active, PathComparer())).ToArray();
            if (built.Length == 0) return Task.CompletedTask;
            return Task.Run(() =>
            {
                foreach (C3AssetSet set in built) For(set.GameRoot, next, set.Addons, null);
            });
        }

        private static C3AssetSet For(string gameRoot, IReadOnlyList<string> overrides, C3AddonSet addons,
            C3LoadProgress? progress)
        {
            if (string.IsNullOrWhiteSpace(gameRoot)) throw new ArgumentException("Game root is empty", nameof(gameRoot));
            string root = Path.GetFullPath(gameRoot.Trim());
            string[] before = overrides.Select(Path.GetFullPath).ToArray();
            string key = Key(root, before, addons);
            string stamp = addons.ContentStamp(before);
            if (Sets.TryGetValue(key, out var cached) && cached.Stamp == stamp) return cached.Load.Value;
            var next = (stamp, new Lazy<C3AssetSet>(() => new C3AssetSet(root, before, addons, progress),
                LazyThreadSafetyMode.ExecutionAndPublication));
            return Sets.AddOrUpdate(key, next, (_, current) => current.Stamp == stamp ? current : next).Load.Value;
        }

        private static string Key(string root, string[] before, C3AddonSet addons) =>
            string.Join("\n", before.Append("|" + root + "|").Append(addons.Key));

        // Whether the asset overrides are no longer the ones this set ran
        // with: its holder takes the set for the active roots instead.
        public bool HasAssetChanges(C3Process process)
        {
            process.Settings.InitializeAssets();
            return !process.Install.Overrides.Roots.SequenceEqual(overrideRoots, PathComparer());
        }

        // The data, once the named catalog of it is known to have built: a
        // catalog whose files do not map fails whoever needs it, not the others.
        public C3AssetData Of(string catalog)
        {
            foreach (C3AssetErrorRow error in Data.Errors)
                if (error.Catalog == catalog) throw new InvalidDataException(error.Message);
            return Data;
        }

        // An object by the key its names carry.
        public C3ObjectRow Object(string key) => objects[key];

        // The file an asset key of these catalogs names.
        public string File(string key) => files.TryGetValue(key, out string? file)
            ? file
            : throw new FileNotFoundException("Cossacks asset was not found", key);

        // The file of an asset the stage names for the engine.
        public string Named(string name)
        {
            foreach (C3NamedAssetRow named in Data.Named)
                if (named.Name == name) return File(named.Asset);
            throw new InvalidDataException($"The asset stage names no '{name}'.");
        }

        // The catalog row's name the stage names for the engine.
        public string NamedValue(string name)
        {
            foreach (C3NamedAssetRow named in Data.Named)
                if (named.Name == name && !string.IsNullOrEmpty(named.Value)) return named.Value;
            throw new InvalidDataException($"The asset stage names no '{name}'.");
        }

        public string File(C3AssetPath key) => File(key.Value ?? throw new InvalidDataException("Cossacks asset key is empty"));

        private C3AssetData Run()
        {
            // A host call that fails is the stage's data failing.
            using C3DataStage stage = new("assets", Addons, MemoryBytes, LimitSeconds, C3AssetDataRecords.Schema,
                (exception, account) => new InvalidDataException(account, exception));
            var hostCalls = new Dictionary<string, C3DataStage.HostCall>
            {
                ["resolve"] = (stack, name) => PushPath(stack, Resolve(name, sectionFile: true)),
                ["text"] = (stack, name) =>
                {
                    C3Luau.Push(stack, Encoding.UTF8.GetBytes(System.IO.File.ReadAllText(Inside(name))));
                    return 1;
                },
                ["list"] = (stack, name) =>
                {
                    C3Luau.Push(stack, string.Join("\n", List(name)));
                    return 1;
                },
                ["file"] = (stack, name) => PushPath(stack, Resolve(name, sectionFile: false)),
                ["folder"] = (stack, name) =>
                {
                    C3Luau.Push(stack, C3FileResolver.Resolve(GameRoot, name) ?? throw Leaves(name));
                    return 1;
                },
                ["files"] = (stack, name) =>
                {
                    C3Luau.Push(stack, string.Join("\n", name.Split('\n').Select(key => Resolve(key, sectionFile: false) ?? string.Empty)));
                    return 1;
                },
                // Each root's own file of the first of these paths it has.
                ["layers"] = (stack, name) =>
                {
                    C3Luau.Push(stack, string.Join("\n", Layers(name.Split('\n'))));
                    return 1;
                }
            };
            return stage.Call("assets", stack =>
            {
                // The core packages are the first layers.
                stage.PushLayers(stack, "assets.luau");
                C3Luau.Push(stack, nameof(C3AssetData));
                return 2;
            }, stack =>
            {
                C3LuaColumns columns = new(C3Luau.Bytes(stack, -1) ?? throw stage.Drop("the asset stage returned no data"));
                C3AssetData data = C3AssetDataRecords.ReadC3AssetDataColumns(columns, 1)[0];
                if (!columns.AtEnd) throw new InvalidDataException("The packed asset data holds more than its records.");
                return data;
            }, hostCalls);

            static int PushPath(IntPtr stack, string? path)
            {
                if (path != null) C3Luau.Push(stack, path);
                else C3Luau.PushNil(stack);
                return 1;
            }
        }

        // The names in a folder of the game, a folder's own with a slash
        // behind it; none where the game has no such folder.
        private IEnumerable<string> List(string path)
        {
            if (C3FileResolver.Resolve(GameRoot, path) is not { } directory || !Directory.Exists(directory))
                return Array.Empty<string>();
            return Directory.EnumerateDirectories(directory).Select(entry => Path.GetFileName(entry) + "/")
                .Concat(Directory.EnumerateFiles(directory).Select(Path.GetFileName))
                .OrderBy(entry => entry, StringComparer.Ordinal);
        }

        // An asset address: @<package>/<path> is that
        // package's file and no other; a path without the prefix is the
        // game's, an asset override's or a Workshop item's over it, never a
        // package's, so no package shadows the game or another package. A
        // section file is the original's alone.
        private string? Resolve(string path, bool sectionFile)
        {
            if (path.Length == 0) return null;
            if (path[0] == '@') return sectionFile ? null : Addressed(path);
            return Layers(new[] { path }, sectionFile).FirstOrDefault();
        }

        // Every root's own file of the first of these paths it has, the
        // topmost root first: Resolve picks the first.
        private IEnumerable<string> Layers(IReadOnlyList<string> paths, bool sectionFile = false)
        {
            foreach (string root in overrideRoots.Concat(overlaid).Append(GameRoot))
                foreach (string path in paths)
                {
                    // A Workshop item contains only the files it replaces, and
                    // one the game does not know gives only content the game reads.
                    string file;
                    try { file = C3FileResolver.Existing(root, path); }
                    catch (Exception exception) when (exception is FileNotFoundException || !sectionFile && exception is InvalidDataException)
                    {
                        continue;
                    }
                    if (contentOnly.Contains(root) && !C3LegacyAddons.Loads(root, file)) continue;
                    yield return file;
                    break;
                }
        }

        // A package's file by its address. An address that names no package
        // of this set, or no file inside it, fails the stage: it is an
        // author's mistake, never content a player lacks.
        private string Addressed(string address)
        {
            C3GameRoot.Split(address, out string id, out string path);
            if (!C3AddonManifest.IsId(id) || path.Length == 0)
                throw new InvalidDataException($"Asset address '{address}' is not @<addon>/<path>.");
            // The game's own file, and a Workshop item's by its addon id,
            // whatever else is laid over the game.
            string? root = id == C3GameRoot.AddressId ? GameRoot
                : Addons.Find(id) is { Legacy: not null } item ? item.Directory : null;
            if (root == null && !packageRoots.TryGetValue(id, out root))
                throw new InvalidDataException($"Asset address '{address}' names addon '{id}', which this match does not load.");
            if (C3FileResolver.Resolve(root, path) is not { } file || !System.IO.File.Exists(file))
                throw new InvalidDataException($"Asset address '{address}': addon '{id}' has no file '{path}'.");
            return file;
        }

        // A path a layer hands the stage, as a file: one under the game, an
        // asset override or a package. A layer reaches the host by the
        // stage's own calls, so each call holds to these roots itself.
        private string Inside(string path) =>
            C3FileResolver.Inside(overrideRoots.Append(GameRoot).Concat(Addons.Select(addon => addon.Directory)), path) ?? throw Leaves(path);

        private static InvalidDataException Leaves(string path) => new($"The asset stage's path leaves its roots: {path}");

        private static StringComparer PathComparer() =>
            Path.DirectorySeparatorChar == '\\' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    }
}
