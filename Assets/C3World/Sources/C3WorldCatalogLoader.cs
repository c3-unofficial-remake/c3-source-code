// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Gameplay;
using C3Lua;
using C3Objects;
using C3Assets;
using C3Runtime;
using C3Scripting;

namespace C3World
{
    // Loads a world's catalogs from the gameplay data the Lua stage produces
    // (C3GameplayStage). A failure is a C3GameplayDataException.
    public static class C3WorldCatalogLoader
    {
        // Called when catalogs start to build; the editor's test sandbox
        // fails a test that is not tagged Scenario here.
        [C3ProcessShared("the test sandbox's guard on the process-wide catalog loads, which any test reaches without a root")]
        internal static Action? CatalogsBuilding;

#if UNITY_EDITOR
        [C3ProcessShared("the editor test's barrier after a preset load has selected its catalogs")]
        internal static Action? PresetsLoading;
#endif

        // The base game's catalogs, without addons. A load this call starts
        // reports to progress.
        public static Task<C3WorldCatalogs> LoadAsync(
            string gameRoot,
            CancellationToken cancellationToken,
            C3LoadProgress? progress = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Load(Path.GetFullPath(gameRoot), cancellationToken, C3AddonSet.Empty, progress, out _);
        }

        // Editing: an editor session's, which loads every layer.
        // install: the installation whose addons the rules name.
        internal static async Task<C3WorldCatalogs> LoadAsync(
            string gameRoot, CancellationToken cancellationToken, C3MatchRules rules, C3GameInstallation install,
            bool editing = false, C3LoadProgress? progress = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string resolvedRoot = Path.GetFullPath(gameRoot);
            C3AddonSet addons = C3MatchAddons.Set(install, rules);
            Task<C3WorldCatalogs> loading = Load(resolvedRoot, cancellationToken, addons, progress, out string stamp);
            try { return await loading; }
            catch (C3GameplayDataException exception) when (addons.Count != 0)
            {
                // The addons are to blame only when the base game loads
                // without them; else the base data's own error stands.
                await Load(resolvedRoot, cancellationToken, C3AddonSet.Empty, null, out _);
                throw C3MatchAddons.Blamed(addons, exception, stamp);
            }
        }

        private static Task<C3WorldCatalogs> Load(string resolvedRoot, CancellationToken cancellationToken,
            C3AddonSet addons, C3LoadProgress? progress, out string stamp)
        {
            Task<C3WorldCatalogs> catalogs;
            DataLoad load = CheckedData(resolvedRoot, addons, progress);
            lock (loads)
            {
                stamp = load.Stamp;

                if (load.Catalogs == null || load.Catalogs.IsFaulted || load.Catalogs.IsCanceled)
                {
                    load.Catalogs = Task.Run(() => BuildAsync(resolvedRoot, load.Source, addons, progress));
                }

                catalogs = load.Catalogs;
            }

            return WithCancellation(catalogs, cancellationToken);
        }

        // The gameplay data, the base game's or with these packages, shared like the catalogs. The data is
        // a struct tree over arrays: callers that alter it replace arrays on
        // their own copy, never write into shared ones.
        internal static Task<C3GameplayData> LoadDataAsync(string gameRoot, C3AddonSet? addons = null,
            C3LoadProgress? progress = null)
        {
            string resolvedRoot = Path.GetFullPath(gameRoot);
            C3AddonSet layers = addons ?? C3AddonSet.Empty;
            return CheckedData(resolvedRoot, layers, progress).Data;
        }

        // Readers use the current published gameplay load. A fresh load
        // checks the addon stamp and replaces that result for future reads.
        internal static Task<C3GameplayData> ObserveData(string gameRoot, C3AddonSet addons)
        {
            string root = Path.GetFullPath(gameRoot);
            var key = (root, addons.Key);
            lock (loads)
            {
                if (loads.TryGetValue(key, out DataLoad? current)) return current.Data;
                if (addons.Count == 0) return Shared(root, addons, string.Empty, null).Data;
                if (!observing.TryGetValue(key, out var loading))
                {
                    loading = Task.Run(() =>
                    {
                        try { return CheckedData(root, addons, null, onlyIfCold: true).Data; }
                        finally { lock (loads) observing.Remove(key); }
                    });
                    observing.Add(key, loading);
                    _ = loading.ContinueWith(task => task.Exception, TaskContinuationOptions.OnlyOnFaulted);
                }
                return loading;
            }
        }

        // A failed warm-up is left to whoever needs the data to report.
        internal static async Task PreloadAddonDataAsync(C3GameInstallation install, C3SettingsValues values)
        {
            try { await Task.WhenAll(PreloadAddonData(install, values)).ConfigureAwait(false); }
            catch (Exception failure) when (failure is C3PresetLoadException || IsPresetFailure(failure)) { }
        }

        // PreloadAddonDataAsync's loads, each its own task, which may fail,
        // with the presets of the base game's and these addons' rules, which
        // Custom Game reads too. The catalogs a match under these addons
        // loads build on after them.
        internal static Task[] PreloadAddonData(C3GameInstallation install, C3SettingsValues values)
        {
            C3MatchRules rules = C3MatchRules.Default.WithAddons(
                C3MatchRules.Fitting(C3MatchRules.EnabledAddons(install.Addons, values), install.Addons));
            C3AddonSet addons;
            try { addons = C3MatchAddons.Set(install, rules); }
            catch (InvalidDataException) { return Array.Empty<Task>(); }
            string gameRoot = Path.GetFullPath(install.ResolveGameRoot());
            // Threads of their own: the stages may already run on workers,
            // and these would wait in line behind the busy others.
            Task OwnThread(Action action) => Task.Factory.StartNew(action, CancellationToken.None,
                TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var work = new List<Task>
            {
                BasePresetsAsync(install),
                LocalPresetsAsync(install, values)
            };
            if (addons.Count != 0)
            {
                _ = Task.Run(() => Load(gameRoot, CancellationToken.None, addons, null, out _))
                    .ContinueWith(task => task.Exception, TaskContinuationOptions.OnlyOnFaulted);
                work.Add(Task.Run(() => LoadDataAsync(gameRoot, addons)));
                work.Add(OwnThread(() => C3AssetSet.ForContent(gameRoot, addons)));
            }
            return work.ToArray();
        }

        // The preset rows of the gameplay data a match under these rules
        // loads, the base game's and the rules' addons', and the generators
        // the side's server runtime registered with those addons: the
        // lobby's choices. The synchronous consumer is map generation on a worker.
        public static C3MatchPresets Presets(C3GameInstallation install, C3MatchRules rules, bool allowMissingAddons = false,
            bool includeLocalGenerators = true, CancellationToken cancellationToken = default) =>
            PresetsWithGeneration(install, rules, allowMissingAddons, includeLocalGenerators, cancellationToken).Presets;

        internal static (C3MatchPresets Presets, C3ServerScripts.CatalogGeneration Generation) PresetsWithGeneration(
            C3GameInstallation install, C3MatchRules rules, bool allowMissingAddons = false, bool includeLocalGenerators = true,
            CancellationToken cancellationToken = default) =>
            ReadPresetsAsync(install, rules, allowMissingAddons, includeLocalGenerators, cancellationToken, cancelBuild: true)
                .GetAwaiter().GetResult();

        public static async Task<C3MatchPresets> PresetsAsync(C3GameInstallation install, C3MatchRules rules,
            bool allowMissingAddons = false, bool includeLocalGenerators = true, CancellationToken cancellationToken = default) =>
            (await ReadPresetsAsync(install, rules, allowMissingAddons, includeLocalGenerators, cancellationToken)
                .ConfigureAwait(false)).Presets;

        private static async Task<(C3MatchPresets Presets, C3ServerScripts.CatalogGeneration Generation)> ReadPresetsAsync(
            C3GameInstallation install, C3MatchRules rules, bool allowMissingAddons, bool includeLocalGenerators,
            CancellationToken cancellationToken, bool cancelBuild = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            C3AddonRegistry registry = install.Addons;
            foreach (string id in rules.Addons)
                if (registry.Find(id) is { Refused: { } reason } refused)
                    throw new C3PresetLoadException(refused.Name, reason);
            if (allowMissingAddons && rules.Addons.Any(id => registry.Find(id) == null))
                return await ReadPresetsAsync(install, C3AddonSet.Empty, cancellationToken, cancelBuild).ConfigureAwait(false);
            IReadOnlyList<string> generators = Array.Empty<string>();
            if (includeLocalGenerators && install.Settings?.Invoke() is { } values)
            {
                CheckRequested(registry, values, includeCommon: false);
                generators = C3MatchAddons.GeneratorAddons(registry, values);
            }
            return await ReadPresetsAsync(install, registry, rules, generators, cancellationToken, cancelBuild).ConfigureAwait(false);
        }

        // A save's addons are recorded in load order. Inspect the copies the
        // file will open with, without pinning them in the player's menu.
        internal static async Task<C3MatchPresets> SavedPresetsAsync(C3GameInstallation install,
            IReadOnlyList<C3AddonNeed> needs, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var addons = new List<C3Addon>();
            bool missing = false;
            foreach (C3AddonNeed need in needs)
            {
                if (C3AddonNeeds.Copy(install, need) is { } addon) addons.Add(addon);
                else if (install.Addons.Versions(need.Id).FirstOrDefault(copy => need.Fits(copy.Version)) is
                         { Refused: { } reason } refused)
                    throw new C3PresetLoadException(refused.Name, reason);
                else missing = true;
            }

            // Opening the file offers to find the missing copies.
            return (await ReadPresetsAsync(install, missing ? C3AddonSet.Empty : new C3AddonSet(addons), cancellationToken)
                .ConfigureAwait(false)).Presets;
        }

        internal static C3MatchRules LocalRules(C3AddonRegistry registry, C3SettingsValues values) =>
            C3MatchRules.Default.WithAddons(C3MatchRules.Fitting(C3MatchRules.EnabledAddons(registry, values), registry));

        // The presets a locally configured game would use, including a draft in Addons.
        internal static async Task<C3MatchPresets> LocalPresetsAsync(C3GameInstallation install, C3SettingsValues values,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            C3AddonRegistry registry = install.AddonsFor(values);
            CheckRequested(registry, values, includeCommon: true);
            return (await ReadPresetsAsync(install, registry, LocalRules(registry, values),
                C3MatchAddons.GeneratorAddons(registry, values), cancellationToken).ConfigureAwait(false)).Presets;
        }

        private static void CheckRequested(C3AddonRegistry registry, C3SettingsValues values, bool includeCommon)
        {
            foreach (C3Addon addon in registry.Addons)
                if (!addon.Manifest.Core && addon.Refused is { } reason &&
                    (addon.Manifest.GeneratorOnly || includeCommon && (addon.Manifest.Common || addon.ManifestUnreadable)) &&
                    registry.Requested(addon, values))
                    throw new C3PresetLoadException(addon.Name, reason);
        }

        private static async Task<(C3MatchPresets Presets, C3ServerScripts.CatalogGeneration Generation)> ReadPresetsAsync(
            C3GameInstallation install, C3AddonRegistry registry, C3MatchRules rules, IReadOnlyList<string> generators,
            CancellationToken cancellationToken, bool cancelBuild = false)
        {
            C3AddonSet addons;
            try { addons = C3MatchAddons.GeneratorSet(registry, rules, generators); }
            catch (InvalidDataException exception)
            {
                string names = string.Join(", ", rules.Addons.Select(id => registry.Find(id)?.Name ?? id));
                throw new C3PresetLoadException(names, exception.Message, exception);
            }
            var presets = ReadPresetsAsync(install, addons, cancellationToken, cancelBuild);
            if (generators.Count != 0)
            {
                // The room's nations and palette use the common addons.
                C3AddonSet common = C3MatchAddons.GeneratorSet(registry, rules, Array.Empty<string>());
                try
                {
                    string root = install.ResolveGameRoot();
                    await Task.WhenAll(presets, WithCancellation(Task.Run(() => LoadDataAsync(root, common), cancellationToken),
                        cancellationToken))
                        .ConfigureAwait(false);
                }
                catch (Exception failure) when (IsPresetFailure(failure)) { throw PresetFailure(common, failure); }
            }
            return await presets.ConfigureAwait(false);
        }

        internal static async Task<C3MatchPresets> BasePresetsAsync(C3GameInstallation install, CancellationToken cancellationToken = default) =>
            (await ReadPresetsAsync(install, C3AddonSet.Empty, cancellationToken).ConfigureAwait(false)).Presets;

        // A room listing or match summary can still show base labels for
        // content it cannot load. Settings forms use the failure instead.
        internal static async Task<C3MatchPresets> SummaryPresetsAsync(C3GameInstallation install, C3MatchRules rules,
            bool includeLocalGenerators = true, CancellationToken cancellationToken = default)
        {
            try
            {
                return await PresetsAsync(install, rules, allowMissingAddons: true, includeLocalGenerators: includeLocalGenerators,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (C3PresetLoadException failure)
            {
                UnityEngine.Debug.LogWarning($"C3 match presets are unavailable: {failure.Message}");
                return await FallbackPresetsAsync(install, failure, cancellationToken).ConfigureAwait(false);
            }
        }

        internal static async Task<C3MatchPresets> FallbackPresetsAsync(C3GameInstallation install, C3PresetLoadException failure,
            CancellationToken cancellationToken = default)
        {
            if (failure.Addons.Length == 0) return C3MatchPresets.None;
            try { return await BasePresetsAsync(install, cancellationToken).ConfigureAwait(false); }
            catch (C3PresetLoadException) { return C3MatchPresets.None; }
        }

        private static async Task<(C3MatchPresets Presets, C3ServerScripts.CatalogGeneration Generation)> ReadPresetsAsync(
            C3GameInstallation install, C3AddonSet addons, CancellationToken cancellationToken, bool cancelBuild = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                string root = Path.GetFullPath(install.ResolveGameRoot());
                DataLoad load = addons.Count == 0 ? CheckedData(root, addons, null)
                    : await Task.Run(() => CheckedData(root, addons, null), cancellationToken).ConfigureAwait(false);
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Task<C3MatchPresets> presets;
                    bool ownsBuild;
                    lock (loads)
                    {
                        bool start = load.Presets == null || load.Presets.IsFaulted || load.Presets.IsCanceled;
                        ownsBuild = start && cancelBuild;
                        if (start)
                        {
                            CancellationToken buildToken = ownsBuild ? cancellationToken : CancellationToken.None;
                            load.Presets = Task.Run(() => BuildPresetsAsync(root, addons, load, buildToken));
                            _ = load.Presets.ContinueWith(task => task.Exception, TaskContinuationOptions.OnlyOnFaulted);
                        }
                        presets = load.Presets!;
                    }
                    try
                    {
                        C3MatchPresets loaded = await (ownsBuild ? presets : WithCancellation(presets, cancellationToken))
                            .ConfigureAwait(false);
                        return (loaded, load.Generation);
                    }
                    // Map generation can cancel a build it started. A screen
                    // still waiting for the same presets can build them again.
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
                }
            }
            catch (Exception exception) when (IsPresetFailure(exception))
            {
                throw PresetFailure(addons, exception);
            }
        }

        private static async Task<C3MatchPresets> BuildPresetsAsync(string root, C3AddonSet addons, DataLoad load,
            CancellationToken cancellationToken)
        {
#if UNITY_EDITOR
            PresetsLoading?.Invoke();
#endif
            C3GameplayData data = await WithCancellation(load.Data, cancellationToken).ConfigureAwait(false);
            C3ServerScripts.GeneratorForms forms = C3ServerScripts.LoadGeneratorForms(root, addons, cancellationToken);
            try
            {
                C3MatchPresets presets = C3GameplayCatalogBuilder.Presets(data, forms.Generators);
                // Room options may need the addon's own names for these fields.
                if (addons.Items.Count != 0)
                {
                    C3AssetSet.ForGameRoot(root);
                    C3AssetSet.ForContent(root, new C3AddonSet(addons.Items));
                }
                C3AddonSet texts = new(addons.Packages.Where(addon => addon.Manifest.Texts != null));
                if (texts.Count != 0) C3UI.Localization.C3UiOverlayLocalization.For(texts);
                foreach (C3Generator generator in presets.Generators)
                {
                    C3GeneratorResolution Resolve(IReadOnlyDictionary<string, string> values, int players, string? changed,
                        int most, CancellationToken cancellation, bool forGeneration)
                    {
                        try
                        {
                            var resolved = forGeneration ? null : forms.Resolve(generator.Id, values, players, changed, most, cancellation);
                            return Resolution(resolved ?? C3ServerScripts.Resolve(root, addons, generator.Id, values, players,
                                changed, most, cancellation, load.Generation));
                        }
                        catch (Exception exception) when (IsPresetFailure(exception)) { throw PresetFailure(addons, exception); }
                    }
                    generator.Resolver = (values, players, changed, most, cancellation) =>
                        Resolve(values, players, changed, most, cancellation, forGeneration: false);
                    generator.GenerationResolver = (values, players, changed, most, cancellation) =>
                        Resolve(values, players, changed, most, cancellation, forGeneration: true);
                }
                cancellationToken.ThrowIfCancellationRequested();
                bool retained;
                lock (loads)
                {
                    retained = !load.Retired && load.Generation == C3ServerScripts.CurrentCatalogGeneration;
                    if (retained) load.Forms = forms;
                }
                if (!retained) forms.Dispose();
                return presets;
            }
            catch
            {
                forms.Dispose();
                throw;
            }
        }

        internal static bool IsPresetFailure(Exception exception) => exception is C3GameplayDataException or
            InvalidDataException or IOException or C3LuaException or FormatException or OverflowException or UnauthorizedAccessException;

        internal static C3PresetLoadException PresetFailure(C3AddonSet addons, Exception exception)
        {
            string reason = exception is C3GameplayDataException { InnerException: { } cause } ? cause.Message : exception.Message;
            return new C3PresetLoadException(string.Join(", ", addons.Select(addon => addon.Name)), reason, exception);
        }

        private static C3GeneratorResolution Resolution(C3GeneratorResolutionRow row) => new(
            (row.Settings ?? Array.Empty<C3GeneratorSettingRow>()).ToDictionary(setting => setting.Key, setting => setting.Value),
            row.Players,
            (row.Fields ?? Array.Empty<C3ResolvedFieldRow>())
                .Select(field => (field.Id, (IReadOnlyCollection<string>)(field.Values ?? Array.Empty<string>()))).ToArray(),
            row.Counts ?? Array.Empty<int>());

        // Runs the full load: null when the catalogs build, else why not.
        public static async Task<string?> ValidateAsync(
            string gameRoot,
            CancellationToken cancellationToken,
            C3LoadProgress? progress = null)
        {
            try
            {
                await LoadAsync(gameRoot, cancellationToken, progress);
                return null;
            }
            catch (C3GameplayDataException exception)
            {
                return exception.Message;
            }
        }

        // One load per game root and layer set for the process: every world
        // shares the immutable catalogs. A failed or cancelled load is never
        // reused.
        private sealed class DataLoad
        {
            public DataLoad(C3AddonSet addons, string stamp, Task<C3GameplayStage.Result> source,
                C3ServerScripts.CatalogGeneration generation)
            {
                Addons = addons;
                Stamp = stamp;
                Source = source;
                Data = ReadData(source);
                Generation = generation;
            }
            public C3AddonSet Addons { get; }
            public string Stamp { get; }
            public Task<C3GameplayStage.Result> Source { get; }
            private static async Task<C3GameplayData> ReadData(Task<C3GameplayStage.Result> source) => (await source.ConfigureAwait(false)).Data;

            public Task<C3GameplayData> Data { get; }
            public C3ServerScripts.CatalogGeneration Generation { get; }
            public Task<C3WorldCatalogs>? Catalogs { get; set; }
            public Task<C3MatchPresets>? Presets { get; set; }
            public C3ServerScripts.GeneratorForms? Forms { get; set; }

            public bool Retired { get; private set; }

            public void Retire()
            {
                Retired = true;
                if (Forms is not { } forms) return;
                Forms = null;
                C3Background.Run("retired generator forms", () => Task.Run(forms.Dispose), CancellationToken.None);
            }
        }

        [C3ProcessShared("immutable catalogs by game root and content layers, which every world shares")]
        private static readonly Dictionary<(string Root, string Content), DataLoad> loads = new();
        [C3ProcessShared("keeps checked addon stamps in publish order without holding the readers' lock during the file walk")]
        private static readonly object stampChecks = new();
        [C3ProcessShared("the requests that check a cold addon set before it has a shared stage")]
        private static readonly Dictionary<(string Root, string Content), Task<C3GameplayData>> observing = new();

        // The next load starts anew; loads already handed out stay whole.
        internal static void Forget()
        {
            C3ServerScripts?[] idle;
            lock (loads)
            {
                foreach (DataLoad load in loads.Values) load.Retire();
                loads.Clear();
                idle = C3ServerScripts.ResetSidePools();
            }
            foreach (C3ServerScripts? scripts in idle) scripts?.Dispose();
        }

        private static DataLoad CheckedData(string gameRoot, C3AddonSet addons, C3LoadProgress? progress, bool onlyIfCold = false)
        {
            if (addons.Count == 0)
            {
                lock (loads) return Shared(gameRoot, addons, string.Empty, progress);
            }
            lock (stampChecks)
            {
                if (onlyIfCold)
                {
                    lock (loads)
                        if (loads.TryGetValue((gameRoot, addons.Key), out DataLoad? current)) return current;
                }
                string stamp = addons.ContentStamp();
                lock (loads) return Shared(gameRoot, addons, stamp, progress);
            }
        }

        // Call under the loads lock.
        private static DataLoad Shared(string gameRoot, C3AddonSet addons, string stamp, C3LoadProgress? progress)
        {
            string content = addons.Key;
            if (loads.TryGetValue((gameRoot, content), out DataLoad? load) &&
                load.Stamp == stamp && load.Addons.HasSameServerEntries(addons) && !load.Data.IsFaulted && !load.Data.IsCanceled)
            {
                return load;
            }

            load?.Retire();
            load = new DataLoad(addons, stamp, Task.Run(() => Stage(gameRoot, addons, progress)),
                C3ServerScripts.CurrentCatalogGeneration);
            loads[(gameRoot, content)] = load;
            return load;
        }

        private static C3GameplayStage.Result Stage(
            string gameRoot, C3AddonSet addons, C3LoadProgress? progress)
        {
            try
            {
                using var timing = C3LoadProfiler.Measure(progress, "catalogs/gameplay data");
                C3GameplayStage.Result data = C3GameplayStage.Load(gameRoot, addons);
                C3GameplayCatalogBuilder.ValidateData(data.Data);
                return data;
            }
            catch (Exception exception) when (
                exception is InvalidDataException or FormatException or
                OverflowException or C3LuaException)
            {
                throw new C3GameplayDataException(
                    "The gameplay data could not be read from the original game's scripts: " + exception.Message, exception);
            }
        }

        private static async Task<C3WorldCatalogs> BuildAsync(
            string gameRoot,
            Task<C3GameplayStage.Result> data,
            C3AddonSet addons,
            C3LoadProgress? progress)
        {
            // The game's object files load while the stage runs.
            C3GameplayStage.Result parsed;
            C3ObjectCatalog objects;
            using (C3LoadProfiler.Measure(progress, "catalogs/object catalog"))
            {
                Task<C3AssetSet> assets = Task.Run(() => C3AssetSet.ForContent(gameRoot, addons, progress));
                try
                {
                    parsed = await data;
                }
                catch
                {
                    _ = assets.ContinueWith(task => task.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    throw;
                }
                objects = BuildObjects(await assets, parsed.Data);
            }
            CatalogsBuilding?.Invoke();
            try
            {
                using var timing = C3LoadProfiler.Measure(progress, "catalogs/build");
                C3WorldCatalogs catalogs = C3GameplayCatalogBuilder.Build(parsed.Data, objects);
                catalogs.ImportMetadata = parsed.Imports;
                return catalogs;
            }
            catch (Exception exception) when (
                exception is InvalidDataException or FormatException or
                OverflowException)
            {
                throw new C3GameplayDataException(
                    "The gameplay data does not convert with the installed declarative assets: " +
                    exception.Message, exception);
            }
        }

        internal static async Task<C3ObjectCatalog> LoadObjectsAsync(string gameRoot, C3AssetSet sections,
            CancellationToken cancellationToken, C3LoadProgress? progress = null)
        {
            // The definitions of the packages the assets were built with.
            C3GameplayData data = await LoadDataAsync(gameRoot, sections.Addons, progress);
            cancellationToken.ThrowIfCancellationRequested();
            return BuildObjects(sections, data);
        }

        private static C3ObjectCatalog BuildObjects(C3AssetSet sections, C3GameplayData data) =>
            new(sections, data.Objects, data.Rules.UnitCollisionRadius, data.SceneryYields, Scenery(data), data.Animations);

        // What the gameplay data says of scenery by its names: what winter
        // drops, what only the desert shows, what the palettes hide, the
        // stumps, the sown field and its looks, and the deposits.
        internal static C3Scenery Scenery(C3GameplayData data)
        {
            C3SceneryRules scenery = data.Scenery;
            return new C3Scenery(scenery.WinterDropped ?? Array.Empty<string>(), scenery.DesertOnly ?? Array.Empty<string>(),
                scenery.Hidden ?? Array.Empty<string>(),
                (data.Rules.Stumps ?? Array.Empty<C3StumpRow>()).Select(stump => new C3Stump((byte)stump.Number, stump.Model,
                    stump.Mesh, stump.Above, stump.MinimumScale, stump.ScaleSpread)),
                scenery.FieldLooks ?? Array.Empty<string>(), scenery.WinterLook ?? string.Empty, data.Rules.Sowing.Field,
                (data.Deposits ?? Array.Empty<C3DepositDefinition>()).SelectMany(C3ObjectCatalog.Deposit));
        }

        // The shared load keeps running for the next caller when this one
        // cancels.
        private static async Task<T> WithCancellation<T>(
            Task<T> task,
            CancellationToken cancellationToken)
        {
            if (cancellationToken.CanBeCanceled)
            {
                TaskCompletionSource<bool> cancelled = new(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                using (cancellationToken.Register(() => cancelled.TrySetResult(true)))
                {
                    if (await Task.WhenAny(task, cancelled.Task).ConfigureAwait(false) != task)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                }
            }

            return await task.ConfigureAwait(false);
        }
    }
}
