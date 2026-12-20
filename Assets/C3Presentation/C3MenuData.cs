// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Audio;
using C3Gameplay;
using C3Lobby;
using C3MapGenerator;
using C3Objects;
using C3Runtime;
using C3Terrain;
using C3UI;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.CustomGame;
using C3UI.Screens.Lobby;
using C3UI.Screens.Menu;
using C3UI.Screens.Settings;
using C3UI.Screens.Statistics;
using C3UI.Screens.UnitControl;
using C3Bot;
using C3World;
using Unity.Entities;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;
using C3Net;
using C3Replication;

namespace C3Presentation
{
    // What the menus are built from, loaded on workers while Unity boots
    // and while the menus are idle, and whether this process opens them.
    internal static class C3MenuData
    {
        // Starts what the menus are built from on workers while Unity boots,
        // where the menus will open; Open then waits for it.
        internal static void Prepare(C3Process process)
        {
            try
            {
                if (Opens(process)) _ = LoadAsync(process, process.Install.ResolveGameRoot());
            }
            catch (Exception exception)
            {
                // Startup or Open meets the same failure and reports it.
                Debug.Log($"C3 menu data did not start early: {exception.Message}");
            }
        }

        internal static bool Opens(C3Process process)
        {
            C3DevFlags dev = process.Config.Dev;
            // A recording draws offscreen in batch mode too (C3CommandLineRecording).
            if (Application.isBatchMode && dev.Record.Length == 0) return false;
            return !(dev.Server || dev.ChildServer || dev.PlayerHost || dev.PlayerPerformanceHost && !dev.InputFlows ||
                dev.CentralProbe.Length != 0);
        }

        // The Lua stages the menus need, run off the main thread: the asset
        // stage (art, sounds, cursors) and the texts, and the gameplay data
        // Custom Game reads: the menu stands once its first click finds
        // them. A second call shares the first's stages. Only the menus' own
        // stages fail it.
        internal static async Task LoadAsync(C3Process process, string gameRoot)
        {
            Task menu = Task.WhenAll(
                C3Assets.C3AssetSet.ForActiveContentAsync(process, gameRoot, C3Runtime.C3AddonSet.Empty),
                Task.Run(() => C3Assets.C3AssetSet.ForGameRoot(gameRoot)),
                process.TextCatalogs.PrepareAsync(process.Settings.Current));
            Task[] customGame = C3WorldCatalogLoader.PreloadAddonData(process.Install, process.Settings.Current)
                .Append(C3WorldCatalogLoader.LoadDataAsync(gameRoot)).ToArray();
            // Looked at each frame: a continuation would wait for a free
            // worker, and the loads keep them busy.
            while (!menu.IsFaulted && !(menu.IsCompleted && Array.TrueForAll(customGame, task => task.IsCompleted)) &&
                   !process.Lifetime.IsCancellationRequested)
                await Awaitable.NextFrameAsync();
            await menu;
        }

        // The gameplay data loads and the catalogs build on workers while the menu
        // is idle. A launch awaits this same shared load, or starts it. A
        // failed load is never reused: the launch loads again and shows why.
        internal static async Task<C3WorldCatalogs?> PreloadCatalogsAsync(string gameRoot, C3LoadProgress? progress = null)
        {
            try { return await C3WorldCatalogLoader.LoadAsync(gameRoot, CancellationToken.None, progress); }
            catch (Exception exception)
            {
                Debug.Log($"C3 catalogs did not preload: {exception.Message}");
                return null;
            }
        }

        // The map generator's stage, run on a worker while the menu is idle:
        // Custom Game offers its terrain types, and a match's presentation
        // cuts the ground under deposits with its patterns, the gameplay
        // data naming the deposits.
        internal static async Task PreloadGeneratorAsync(string gameRoot)
        {
            try
            {
                await C3MapGeneration.InstalledTerrainTypesAsync(gameRoot);
                C3Gameplay.C3Scenery scenery = C3WorldCatalogLoader.Scenery(await C3WorldCatalogLoader.LoadDataAsync(gameRoot));
                await Task.Run(() =>
                    _ = new C3DepositTerrain(C3Assets.C3AssetSet.ForGameRoot(gameRoot), C3TerrainSeason.Summer, scenery));
            }
            catch (Exception exception)
            {
                Debug.Log($"C3 map generator did not preload: {exception.Message}");
            }
        }
    }
}
