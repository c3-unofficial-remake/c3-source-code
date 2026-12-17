// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using C3Runtime;
using C3UI.Controls;
using C3UI.Localization;
using C3World;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3UI.Screens.Menu
{
    // Save and Load share the browser, including filtering and previews.
    public sealed class C3SaveGameDialog : C3Screen
    {
        private readonly Func<string, bool> exists;
        private readonly string titleKey;
        private readonly string titleFallback;
        private C3ConfirmDialog? confirmation;
        private bool saving;

        // matchFile: the match being saved, whose own name is no other file
        // to replace.
        public C3SaveGameDialog(C3Process process, C3UiText text, string defaultName, string matchFile) : this(text, defaultName,
            name => File.Exists(C3MatchFiles.SavedPath(name, process.UserData.Matches)) && !string.Equals(Path.GetFullPath(C3MatchFiles.SavedPath(name, process.UserData.Matches)),
                Path.GetFullPath(matchFile), StringComparison.OrdinalIgnoreCase),
            new C3LoadGameScreen(process, text, process.Install.ResolveGameRoot(), C3LoadGameMode.Save))
        {
        }

        // A save made on the match server, which lands in the saves folder
        // under its name.
        public C3SaveGameDialog(C3Process process, C3UiText text, string defaultName) : this(text, defaultName,
            name => File.Exists(C3MatchFiles.SavedPath(name, process.UserData.Matches)),
            new C3LoadGameScreen(process, text, process.Install.ResolveGameRoot(), C3LoadGameMode.Save))
        {
        }

        // The editor's Save Map: a playable map, in the maps folder under its name.
        public static C3SaveGameDialog ForMap(C3Process process, C3UiText text, string defaultName)
        {
            return new C3SaveGameDialog(text, defaultName, name => File.Exists(C3MapFiles.SavedPath(name, process.UserData.Maps)),
                C3LoadGameScreen.ForMapSave(process, text), "ui.editor.save_map", "Save Map");
        }

        internal C3SaveGameDialog(C3Process process, C3UiText text, string defaultName, Func<string, bool> exists) :
            this(text, defaultName, exists, new C3LoadGameScreen(process, text, Array.Empty<C3MapFileEntry>(), C3LoadGameMode.Save))
        {
        }

        private readonly C3UiText text;

        private C3SaveGameDialog(C3UiText text, string defaultName, Func<string, bool> exists, C3LoadGameScreen browser,
            string titleKey = "loadgame.savegame", string titleFallback = "Save Game")
        {
            this.text = text;
            this.exists = exists;
            this.titleKey = titleKey;
            this.titleFallback = titleFallback;
            name = "save-game";
            style.position = Position.Absolute;
            style.left = style.right = style.top = style.bottom = 0;
            Browser = browser;
            PrimaryControl = "save-name";
            Add(browser);
            browser.BackRequested += Close;
            browser.SaveActivated += RequestSave;
            browser.SelectionChanged += () =>
            {
                if (browser.SelectedSaveName is { } selected)
                {
                    NameInput.SetValueWithoutNotify(selected);
                    SaveButton.SetEnabled(Name.Length != 0);
                }
            };
            browser.Modal.SetTitleKey(titleKey, titleFallback);
            NameInput = new C3Input { name = "save-name", value = defaultName };
            NameInput.style.width = 320;
            NameInput.style.flexShrink = 1;
            NameInput.style.minWidth = 0;
            NameInput.RegisterCallback<KeyDownEvent>(evt =>
            {
                if (evt.keyCode is not (KeyCode.Return or KeyCode.KeypadEnter)) return;
                RequestSave();
                evt.StopPropagation();
            }, TrickleDown.TrickleDown);
            browser.Q<C3Flex>("bottom-bar").Insert(0, NameInput);
            // Destructive on the left, the primary action rightmost.
            CancelButton = new C3Button { name = "cancel", Size = C3ButtonSize.Medium };
            CancelButton.SetCaptionKey("btn.cancel", "Cancel");
            CancelButton.clicked += Close;
            browser.Q<C3Flex>("actions").Add(CancelButton);
            SaveButton = new C3Button { name = "save", Size = C3ButtonSize.Medium };
            SaveButton.SetCaptionKey("loadgame.save", "Save");
            SaveButton.SetEnabled(Name.Length != 0);
            SaveButton.clicked += RequestSave;
            NameInput.RegisterValueChangedCallback(_ =>
            {
                browser.List.Select(-1);
                SaveButton.SetEnabled(Name.Length != 0);
            });
            browser.Q<C3Flex>("actions").Add(SaveButton);
        }

        public C3SaveGameDialog Dialog => this;
        public C3LoadGameScreen Browser { get; }
        public C3Input NameInput { get; }
        public C3Button SaveButton { get; }
        public C3Button CancelButton { get; }
        public C3Button ReplaceButton => confirmation!.ConfirmButton;
        public C3Button KeepButton => confirmation!.CancelButton;
        public bool AsksToReplace => confirmation != null;
        public string Name => NameInput.value.Trim();
        public event Action<string>? SaveRequested;
        public event Action? Closed;

        public void Show(C3ControlsRoot host) => host.Add(this);

        public void Close()
        {
            if (parent == null) return;
            RemoveFromHierarchy();
            Closed?.Invoke();
        }

        // A notice on paper takes the input while the server writes.
        // Disabling the dialog would fade it to half opacity over the match.
        public void ShowSaving()
        {
            saving = true;
            Browser.ShowProgress(text.Key("text.saving", "Saving..."));
        }

        // The server saved; its file comes down. size: 0 until it is known.
        public void ShowDownloading(long received, long size)
        {
            string shown = DownloadingText(text, received, size);
            if (!saving)
            {
                saving = true;
                Browser.ShowProgress(shown);
            }
            else Browser.UpdateProgress(shown);
        }

        public static string DownloadingText(C3UiText text, long received, long size) =>
            text.Key("ui.save.downloading", "Downloading the save from the match server... %percent%%")
                .Replace("%percent%", (size <= 0 ? 0 : Math.Min(100, received * 100 / size))
                    .ToString(System.Globalization.CultureInfo.CurrentCulture));

        public void ShowFailure(string message)
        {
            saving = false;
            Browser.ShowLaunchFailure(message);
        }

        private void RequestSave()
        {
            if (Name.Length == 0 || saving || confirmation != null) return;
            if (!exists(Name))
            {
                SaveRequested?.Invoke(Name);
                return;
            }

            // Keep the name that was confirmed, even if the field changes.
            string replace = Name;
            AskToOverwrite(text.Key("loadgame.savegameapprove", "Do you want to overwrite %savefilename%?")
                .Replace("%savefilename%", replace), () => SaveRequested?.Invoke(replace));
        }

        // A question on paper before a save replaces a file, at the window's
        // scale, No left and Yes right.
        public void AskToOverwrite(string question, Action confirmed)
        {
            if (confirmation != null) return;
            saving = false;
            Browser.HideNotice();
            confirmation = new C3ConfirmDialog(text.Key(titleKey, titleFallback), question,
                text.Key("btn.approve.yes", "Yes"), text.Key("btn.approve.no", "No"));
            confirmation.Confirmed += () =>
            {
                CloseConfirmation();
                confirmed();
            };
            confirmation.Cancelled += CloseConfirmation;
            confirmation.Open(this);
        }

        private void CloseConfirmation()
        {
            confirmation?.RemoveFromHierarchy();
            confirmation = null;
            NameInput.Focus();
        }
    }
}
