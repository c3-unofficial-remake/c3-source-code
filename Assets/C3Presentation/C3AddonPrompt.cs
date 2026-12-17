// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using C3UI.Controls;
using C3UI.Localization;
using C3UI.Screens.Menu;
using UnityEngine;
using UnityEngine.UIElements;

namespace C3Presentation
{
    // The paper a file or a room opens with when it needs addons the player
    // lacks in their versions: a line an addon, Get, and
    // Continue once every one is installed. The open waits on it and goes on
    // where it stopped; nothing restarts.
    internal sealed class C3AddonPrompt
    {
        // How often the installed addons are read again while the paper is
        // open, so an addon that arrived by any way is seen.
        private const long RescanMilliseconds = 2000;

        private readonly C3Process process;
        private readonly C3UiText text;
        private readonly IReadOnlyList<C3AddonNeed> needs;
        private readonly Func<C3AddonNeed, CancellationToken, Task>? fromRoom;
        // A line under the list about the room's sharing, and whether Get
        // may fall back on the Addons folder.
        private readonly string? note;
        private readonly bool folder;
        private readonly IReadOnlyList<C3AddonNeed> asked;
        private readonly TaskCompletionSource<bool> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource getting = new();
        private readonly HashSet<string> fetching = new();
        private readonly Dictionary<string, string> failed = new();
        private bool busy;

        private C3AddonPrompt(C3Process process, C3UiText text, IReadOnlyList<C3AddonNeed> needs,
            Func<C3AddonNeed, CancellationToken, Task>? fromRoom, string? note, bool folder)
        {
            this.process = process;
            this.text = text;
            this.needs = needs;
            this.fromRoom = fromRoom;
            this.note = note;
            this.folder = folder;
            // What it asks for: the addons not there as needed when it opens.
            asked = C3AddonNeeds.Unmet(process.Install, needs);
            Paper = new C3ConfirmDialog(text.Key("ui.addons.needed.title", "Addons needed"), string.Empty,
                "@menu.btn.continue", "@btn.cancel") { name = "addons-needed", PrimaryControl = "confirm" };
            Get = Paper.AddAction(text.Key("ui.addons.needed.get", "Get"), () => _ = GetAsync());
            Get.name = "get";
            Paper.Confirmed += () =>
            {
                if (Unmet().Count == 0) Finish(true);
            };
            Paper.Cancelled += () => Finish(false);
            Paper.schedule.Execute(Rescan).Every(RescanMilliseconds);
            // A Workshop mod's name links to its page (C3WorkshopLinks).
            C3WorkshopLinks.Links(Paper.Q<Label>("message"), C3TextColors.InkLink, C3TextColors.InkLinkHover,
                () => C3WorkshopLinks.FromSteam(process.Install));
            Refresh();
        }

        internal C3ConfirmDialog Paper { get; }
        internal C3UI.Controls.C3Button Get { get; }

        // True once every need is installed, at once when it already is;
        // false when the player cancels or the token does. fromRoom: Get
        // fetches an addon from the room's server; null outside a room or
        // in one that does not share addons, which says so in note and
        // offers no folder: only a Workshop page or a manifest's source.
        public static async Task<bool> RequireAsync(C3Process process, C3UiText text, VisualElement owner,
            IReadOnlyList<C3AddonNeed> needs, Func<C3AddonNeed, CancellationToken, Task>? fromRoom,
            CancellationToken cancellationToken, Action<C3AddonPrompt>? opened = null, string? note = null,
            bool folder = true)
        {
            if (C3AddonNeeds.Unmet(process.Install, needs).Count == 0) return true;
            // Dropped into a folder since the addons were last read.
            process.Install.ReloadAddons();
            if (C3AddonNeeds.Unmet(process.Install, needs).Count == 0) return true;
            var prompt = new C3AddonPrompt(process, text, needs, fromRoom, note, folder);
            prompt.Paper.Open(owner);
            opened?.Invoke(prompt);
            using (cancellationToken.Register(() => prompt.Finish(false)))
                return await prompt.done.Task;
        }

        private IReadOnlyList<C3AddonNeed> Unmet() => C3AddonNeeds.Unmet(process.Install, needs);

        internal void Rescan()
        {
            if (done.Task.IsCompleted || busy) return;
            process.Install.ReloadAddons();
            Refresh();
        }

        private void Refresh()
        {
            C3AddonRegistry registry = process.Install.Addons;
            var lines = new List<string> { C3TextMarkup.Escape(text.Key("ui.addons.needed.message", "This match needs these addons:")) };
            foreach (C3AddonNeed need in asked)
            {
                C3Addon? copy = C3AddonNeeds.Copy(process.Install, need);
                IReadOnlyList<C3Addon> versions = registry.Versions(need.Id);
                string name = C3WorkshopLinks.Name(need.Id, NameOf(process.Install, need), C3TextColors.InkLink);
                string state = copy != null ? text.Key("ui.addons.needed.installed", "installed")
                    : fetching.Contains(need.Id) ? text.Key("ui.addons.needed.getting", "getting…")
                    : failed.TryGetValue(need.Id, out string? why) ? why
                    : versions.Any(version => need.Fits(version.Version))
                        ? text.Key("ui.addons.needed.differs", "your copy differs")
                    : versions.Count > 0
                        ? string.Format(text.Key("ui.addons.needed.other_version", "you have {0}"),
                            string.Join(", ", versions.Select(version => version.Manifest.Version)))
                    : text.Key("ui.addons.needed.missing", "missing");
                // A legacy addon has no version of its own.
                lines.Add(Legacy(need) ? $"{name}: {C3TextMarkup.Escape(state)}"
                    : $"{name} {C3TextMarkup.Escape(need.Shown)}: {C3TextMarkup.Escape(state)}");
            }

            if (note != null) lines.Add(C3TextMarkup.Escape(note));
            if (Unmet().Count != 0 && fromRoom == null && Where() is { } where) lines.Add(where);
            // Bound, so the paper's own text binding does not put its source back on attach.
            C3UiText.Apply(Paper.Q<Label>("message"), string.Join("\n", lines));
            bool met = Unmet().Count == 0;
            Paper.ConfirmButton.SetEnabled(met);
            Get.SetEnabled(!met && !busy && (fromRoom != null || folder || Where() != null));
        }

        // Where an addon outside a room comes from, said under the list.
        private string? Where()
        {
            C3AddonNeed need = Unmet()[0];
            return C3LegacyAddons.Item(need.Id) != null
                ? string.Format(C3TextMarkup.Escape(text.Key("ui.addons.needed.workshop", "Get subscribes to Steam Workshop item {0}.")),
                    C3WorkshopLinks.Name(need.Id, NameOf(process.Install, need), C3TextColors.InkLink))
                : Source(need) is { } source
                    ? C3TextMarkup.Escape(string.Format(text.Key("ui.addons.needed.source", "Get opens {0}."), source))
                    : folder ? C3TextMarkup.Escape(text.Key("ui.addons.needed.folder", "Get opens the Addons folder: put the addon there.")) : null;
        }

        // An addon as the player knows it: the name of a copy here, else
        // one made of its id.
        internal static string NameOf(C3GameInstallation install, C3AddonNeed need) =>
            C3AddonNeeds.Copy(install, need)?.Name ?? install.Addons.Versions(need.Id).FirstOrDefault()?.Name ?? Name(need);

        internal static bool Legacy(C3AddonNeed need) =>
            C3LegacyAddons.Item(need.Id) != null || C3LegacyAddons.Folder(need.Id) != null;

        private static string Name(C3AddonNeed need) =>
            C3LegacyAddons.Item(need.Id) is { } item ? "Workshop mod " + item.ToString(CultureInfo.InvariantCulture)
            : C3LegacyAddons.Folder(need.Id) ?? need.Id;

        private string? Source(C3AddonNeed need) =>
            process.Install.Addons.Versions(need.Id).Select(addon => addon.Manifest.Source).FirstOrDefault(source =>
                !string.IsNullOrWhiteSpace(source));

        // In a room each addon comes from its server, one after another;
        // otherwise Get opens where the first comes from, and the rescan
        // sees it arrive.
        private async Task GetAsync()
        {
            if (busy || done.Task.IsCompleted) return;
            if (fromRoom == null)
            {
                C3AddonNeed need = Unmet()[0];
                if (C3LegacyAddons.Item(need.Id) is { } item)
                    C3WorkshopLinks.Opener(() => C3WorkshopLinks.FromSteam(process.Install))(C3WorkshopLinks.PageUrl(item));
                else if (Source(need) is { } source) Application.OpenURL(source);
                else if (folder)
                {
                    System.IO.Directory.CreateDirectory(process.Install.AddonsDirectory);
                    C3FileBrowser.Open(process.Install.AddonsDirectory);
                }
                return;
            }

            busy = true;
            failed.Clear();
            try
            {
                foreach (C3AddonNeed need in Unmet())
                {
                    fetching.Add(need.Id);
                    Refresh();
                    try
                    {
                        await fromRoom(need, getting.Token);
                    }
                    catch (OperationCanceledException) when (getting.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception exception)
                    {
                        Debug.LogWarning($"C3 cannot get the addon {need.Id} {need.Version}: {exception.Message}");
                        failed[need.Id] = exception.Message;
                    }
                    finally
                    {
                        fetching.Remove(need.Id);
                    }
                }
            }
            finally
            {
                busy = false;
                if (!done.Task.IsCompleted) Refresh();
            }
        }

        private void Finish(bool met)
        {
            if (!done.TrySetResult(met)) return;
            getting.Cancel();
            Paper.RemoveFromHierarchy();
        }
    }
}
