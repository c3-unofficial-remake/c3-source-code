// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using C3Presentation;
using C3Runtime;
using C3World;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine.UIElements;

namespace C3Editor
{
    internal static class C3EditorSettings
    {

        [SettingsProvider]
        public static SettingsProvider CreateProvider()
        {
            return new SettingsProvider("Project/C3", SettingsScope.Project)
            {
                label = "C3",
                keywords = new HashSet<string> { "game root", "Cossacks", "server", "executable", "child process" },
                activateHandler = (_, root) =>
                {
                    root.style.paddingLeft = 12;
                    root.style.paddingRight = 12;
                    root.style.paddingTop = 8;
                    var title = new Label("C3 Editor Settings");
                    title.style.fontSize = 19;
                    title.style.unityFontStyleAndWeight = UnityEngine.FontStyle.Bold;
                    title.style.marginBottom = 12;
                    root.Add(title);
                    root.Add(new HelpBox("Stored in this worktree's UserSettings/. These settings affect only the editor.",
                        HelpBoxMessageType.Info));

                    var gameRoot = new TextField("Game root")
                    {
                        name = "game-root",
                        isDelayed = true,
                        value = C3EditorProcess.Process.Config.EditorGameRoot
                    };
                    gameRoot.RegisterValueChangedCallback(change => C3EditorProcess.Process.Config.EditorGameRoot = change.newValue);
                    var gameRootRow = new VisualElement();
                    gameRootRow.style.flexDirection = FlexDirection.Row;
                    gameRoot.style.flexGrow = 1;
                    gameRootRow.Add(gameRoot);
                    gameRootRow.Add(new Button(() =>
                    {
                        string selected = EditorUtility.OpenFolderPanel("Cossacks 3 game root", gameRoot.value, string.Empty);
                        if (!string.IsNullOrEmpty(selected)) gameRoot.value = selected;
                    }) { text = "Browse...", tooltip = "Choose game root folder" });
                    root.Add(gameRootRow);
                    root.Add(new HelpBox("Overrides gameRoot in c3.json; C3_GAME_ROOT and -c3-game-root override this. Leave blank to use c3.json.",
                        HelpBoxMessageType.None));

                    var childServer = new Toggle("Server in child process")
                    {
                        name = "child-server",
                        value = C3ServerProcessSettings.Enabled(C3EditorProcess.Process.EditorPreferences)
                    };
                    childServer.style.marginTop = 12;
                    childServer.RegisterValueChangedCallback(change =>
                        C3ServerProcessSettings.SetEnabled(C3EditorProcess.Process.EditorPreferences, change.newValue));
                    root.Add(childServer);
                    var executable = new TextField("Server executable")
                    {
                        name = "server-executable",
                        isDelayed = true,
                        value = C3EditorProcess.Process.EditorPreferences.Get(C3ServerProcessSettings.ExecutableKey) ?? string.Empty
                    };
                    executable.RegisterValueChangedCallback(change =>
                        C3ServerProcessSettings.SetExecutable(C3EditorProcess.Process.EditorPreferences, change.newValue));
                    var executableRow = new VisualElement();
                    executableRow.style.flexDirection = FlexDirection.Row;
                    executable.style.flexGrow = 1;
                    executableRow.Add(executable);
                    executableRow.Add(new Button(() =>
                    {
                        string selected = EditorUtility.OpenFilePanel("C3 server executable",
                            Path.GetDirectoryName(C3ServerProcessSettings.Executable(C3EditorProcess.Process.EditorPreferences)),
#if UNITY_EDITOR_OSX
                            "app");
#elif UNITY_EDITOR_LINUX
                            "x86_64");
#else
                            "exe");
#endif
                        if (!string.IsNullOrEmpty(selected)) executable.value = selected;
                    }) { text = "Browse...", tooltip = "Choose server executable" });
                    root.Add(executableRow);
                    root.Add(new HelpBox($"Leave blank to use {C3ServerProcessSettings.DefaultExecutable}.\n" +
                        "Local matches run in-process when the toggle is off or the executable is missing.\n" +
                        "LAN hosting always needs a built server.", HelpBoxMessageType.None));
                }
            };
        }
    }
}
