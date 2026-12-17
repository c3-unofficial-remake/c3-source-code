// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using C3UI.Assets;
using C3UI.Controls;
using C3Runtime;
using UnityEditor;
using UnityEngine;

namespace C3UI.Editor
{
    [InitializeOnLoad]
    internal static class C3UiBuilderAssetPreview
    {
        private static C3UiAssetProvider? assetProvider;
        // The root it was built on: the test sandbox rebuilds the editor's.
        private static C3Process? assetProviderProcess;
        private static string? assetProviderRoot;
        private static string? failedRoot;
        private static double retryAfter;

        static C3UiBuilderAssetPreview()
        {
            C3Image.SetEditorAssetProvider(GetAssetProvider);
            AssemblyReloadEvents.beforeAssemblyReload += Shutdown;
            EditorApplication.quitting += Shutdown;
        }

        private static C3UiAssetProvider? GetAssetProvider()
        {
            C3Process process = C3EditorProcess.Process;
            string gameRoot = string.Empty;
            try
            {
                gameRoot = process.Install.ResolveGameRoot();
            }
            catch (Exception exception)
            {
                ReportFailure(gameRoot, exception);
                return null;
            }

            if (assetProvider != null &&
                ReferenceEquals(assetProviderProcess, process) &&
                string.Equals(
                    assetProviderRoot,
                    gameRoot,
                    StringComparison.OrdinalIgnoreCase))
            {
                return assetProvider;
            }

            if (string.Equals(failedRoot, gameRoot, StringComparison.OrdinalIgnoreCase) &&
                EditorApplication.timeSinceStartup < retryAfter)
            {
                return null;
            }

            DisposeAssetProvider();
            try
            {
                assetProvider = new C3UiAssetProvider(process, gameRoot);
                assetProviderProcess = process;
                assetProviderRoot = gameRoot;
                failedRoot = null;
                return assetProvider;
            }
            catch (Exception exception)
            {
                ReportFailure(gameRoot, exception);
                return null;
            }
        }

        private static void ReportFailure(string gameRoot, Exception exception)
        {
            string root = gameRoot;
            bool shouldLog = !string.Equals(
                failedRoot,
                root,
                StringComparison.OrdinalIgnoreCase);
            failedRoot = root;
            retryAfter = EditorApplication.timeSinceStartup + 2.0;
            if (shouldLog)
            {
                Debug.LogWarning(
                    $"C3 UI Builder preview could not read the game assets: {exception.Message}");
            }
        }

        private static void Shutdown()
        {
            C3Image.SetEditorAssetProvider(null);
            DisposeAssetProvider();
        }

        private static void DisposeAssetProvider()
        {
            assetProvider?.Dispose();
            assetProvider = null;
            assetProviderProcess = null;
            assetProviderRoot = null;
        }
    }
}
