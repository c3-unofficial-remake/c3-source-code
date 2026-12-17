// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using C3Lobby;
using C3Presentation;
using C3Runtime;
using C3UI.Localization;

namespace C3UI.Screens.Settings
{
    // One addon as the Addons window shows it.
    public sealed class C3AddonRow
    {
        public string Id = string.Empty;
        // The name its elements take: "<element>-toggle", "<element>-grip".
        public string Element = string.Empty;
        public string Name = string.Empty;
        public IReadOnlyList<C3AddonSide> Kinds = Array.Empty<C3AddonSide>();
        // Shown after the kinds; null when a version picker shows it, or it has none.
        public string? Version;
        // The rest of its meta line, in order.
        public IReadOnlyList<string> Details = Array.Empty<string>();
        public bool On;
        public bool CanToggle;
        // Why its controls are locked; null while they are not.
        public string? LockReason;
        public bool Movable;
        public bool Refused;
        public string? Note;
        public string? Icon;
        // The installed versions to choose from: the picker shows with more than none.
        public IReadOnlyList<string> Versions = Array.Empty<string>();
        public string ChosenVersion = string.Empty;
        public bool CanChooseVersion;
        public C3AddonOption? Option;
    }

    // A setting of an addon, a row under it while the addon is on.
    public sealed class C3AddonOption
    {
        public string Element = string.Empty;
        public string Title = string.Empty;
        public string Description = string.Empty;
        public IReadOnlyList<string> Choices = Array.Empty<string>();
        public int Value;
    }

    // Where the Addons window's rows come from and where its changes go.
    public interface IC3AddonSource
    {
        // In load order.
        IReadOnlyList<C3AddonRow> Rows { get; }
        // The draft's toggle value, including addons omitted from the rows.
        bool IsOn(string id);
        // What the rows show changed apart from the window: they are built again.
        event Action? Changed;
        void Turn(string id, bool on);
        // The names of the addons that turn off with this one, said before it does.
        IReadOnlyList<string> TurnsOffWith(string id);
        void Choose(string id, string version);
        void SetOption(string id, int value);
        // To a place of the listed order, as near as dependencies allow.
        void Move(string id, int index);
        bool Unapplied { get; }
        // Readies what Apply loads; done, it ends at once.
        Task PrepareAsync();
        // Done once every change took, failed with why when one did not.
        Task ApplyAsync();
    }

    // This install's addons, turned in the player's settings and applied
    // apart from them.
    public sealed class C3LocalAddonSource : IC3AddonSource
    {
        private readonly C3Process process;
        private readonly C3UiText text;
        private readonly bool matchRunning;
        private C3SettingsValues draft;
        private C3AddonRegistry shown;
        private Task? prepared;
        private C3SettingsValues preparedFor;

        // The row ids the Workshop items the game handles itself had as settings.
        private static readonly IReadOnlyDictionary<ulong, string> KnownAddonRows = new Dictionary<ulong, string>
        {
            [C3WorkshopAssets.HdTerrain] = "hd-terrain",
            [C3WorkshopAssets.DarkWater] = "dark-water",
            [C3WorkshopAssets.BetterShadows] = "better-shadows",
            [C3WorkshopAssets.BrightLighting] = "bright-lighting",
            [C3WorkshopAssets.Lights] = "mgraphics-lights",
            [C3WorkshopAssets.Misc] = "alternate-unit-indicators",
            [C3WorkshopAssets.Interface] = "mgraphics-interface",
            [C3WorkshopAssets.ImprovedMinimap] = "improved-minimap"
        };

        private readonly string[] samplings =
        {
            "@ui.settings.better_shadows.original", "@ui.settings.better_shadows.hard",
            "@ui.settings.better_shadows.soft_350", "@ui.settings.better_shadows.soft_512",
            "@ui.settings.better_shadows.soft_1000"
        };

        // matchRunning: a match runs, so only client addons may change.
        public C3LocalAddonSource(C3Process process, C3UiText text, bool matchRunning)
        {
            this.process = process;
            this.text = text;
            this.matchRunning = matchRunning;
            // Addons dropped into their folder since show up.
            process.Install.ReloadAddons();
            draft = process.Settings.Current;
            shown = process.Install.Addons;
        }

        public event Action? Changed;

        public IReadOnlyList<C3AddonRow> Rows
        {
            get
            {
                C3AddonRegistry registry = shown = process.Install.Addons;
                // While a match runs, what every end of it holds stays as it is:
                // a common or bot addon, and a client addon that one requires or
                // that requires one, which would turn it on or off along with it.
                bool HeldBySide(C3Addon addon) => addon.Manifest.Sides().Any(side => side != C3AddonSide.Client);
                bool Locked(C3Addon addon) => matchRunning && (HeldBySide(addon) || registry.Addons.Any(other =>
                    other != addon && HeldBySide(other) &&
                    (registry.DependsOn(addon, other, required: true) || registry.DependsOn(other, addon, required: true))));
                var rows = new List<C3AddonRow>();
                // A copy downloaded for a file or a room is no installed addon;
                // a hidden one stays as it is, unlisted.
                List<string> hidden = process.Config.Server.HiddenAddons;
                foreach (C3Addon addon in registry.Listed(draft)
                             .Where(addon => !process.Install.IsDownloaded(addon) && !hidden.Contains(addon.Id)))
                {
                    List<string> versions = registry.Versions(addon.Id).Where(copy => !process.Install.IsDownloaded(copy))
                        .Select(copy => copy.Manifest.Version).ToList();
                    bool picked = versions.Count > 1 || addon.Replaces != null;
                    var details = new List<string>();
                    if (addon.Legacy != null)
                    {
                        details.Add(text.Key("ui.addons.legacy", "Legacy"));
                        if (addon.Legacy.Support == C3LegacySupport.Partial)
                            details.Add(string.Format(text.Key("ui.addons.partial", "Partial: {0} ignored"),
                                string.Join(", ", addon.Legacy.Ignored)));
                    }

                    if (addon.Refused != null) details.Add(addon.Refused);
                    // The room the player is in loads its own addons, whatever the
                    // player's toggles, in its server's versions (C3GameInstallation.Pin).
                    string? lockReason = Locked(addon) ? text.Key("ui.addons.locked_in_match", "Locked while a match runs.")
                        : process.Install.Pinned(addon.Id) ? text.Key("ui.addons.used_by_room", "Used by this room.") : null;
                    rows.Add(new C3AddonRow
                    {
                        Id = addon.Id,
                        Element = addon.Legacy != null && KnownAddonRows.TryGetValue(addon.Legacy.Item, out string? known)
                            ? known : "addon-" + addon.Id,
                        Name = addon.Name,
                        // A legacy mod with scripts is every end's; one of art alone, the player's.
                        Kinds = addon.Legacy == null ? addon.Manifest.Sides().ToArray()
                            : new[] { addon.Legacy.Gameplay ? C3AddonSide.Common : C3AddonSide.Client },
                        Version = addon.Legacy != null || picked || addon.Version.Equals(default) ? null : addon.Version.ToString(),
                        Details = details,
                        On = On(registry, addon),
                        CanToggle = addon.Refused == null || registry.Requested(addon, draft),
                        LockReason = lockReason,
                        Movable = lockReason == null,
                        Refused = addon.Refused != null,
                        Note = addon.Replaces == null ? null
                            : string.Format(text.Key("ui.addons.version_missing", "Version {0} is no longer installed: using {1}."),
                                addon.Replaces, addon.Manifest.Version),
                        Icon = addon.Icon is { } file && File.Exists(file) ? file : null,
                        Versions = picked ? versions : Array.Empty<string>(),
                        ChosenVersion = draft.AddonVersion(addon.Id) is { } chosen && versions.Contains(chosen)
                            ? chosen : addon.Manifest.Version,
                        CanChooseVersion = true,
                        Option = addon.Legacy?.Item != C3WorkshopAssets.BetterShadows ? null : new C3AddonOption
                        {
                            Element = "shadow-sampling",
                            Title = "@ui.settings.better_shadows.title",
                            Description = "@ui.settings.better_shadows.description",
                            Choices = samplings,
                            Value = Math.Max(0, (int)draft.ShadowSampling - 1)
                        }
                    });
                }

                return rows;
            }
        }

        private bool On(C3AddonRegistry registry, C3Addon addon) => addon.Legacy?.Item switch
        {
            C3WorkshopAssets.BetterShadows => draft.ShadowSampling != C3ShadowSamplingStyle.Default,
            _ => registry.Requested(addon, draft)
        };

        public bool IsOn(string id) => shown.Find(id) is { } addon && On(shown, addon);

        public void Turn(string id, bool on)
        {
            if (shown.Find(id) is not { } addon) return;
            // Better Shadows is on with a sampling.
            if (addon.Legacy?.Item == C3WorkshopAssets.BetterShadows)
                draft.ShadowSampling = on ? C3ShadowSamplingStyle.Original : C3ShadowSamplingStyle.Default;
            else shown.SetEnabled(ref draft, addon, on);
        }

        public IReadOnlyList<string> TurnsOffWith(string id) => shown.Find(id) is { } addon
            ? shown.Dependents(draft, addon).Select(other => other.Name).ToArray()
            : Array.Empty<string>();

        public void Choose(string id, string version) => draft.SetAddonVersion(id, version);

        public void SetOption(string id, int value) => draft.ShadowSampling = (C3ShadowSamplingStyle)(value + 1);

        public void Move(string id, int index)
        {
            if (shown.Find(id) is { } addon) shown.MoveTo(ref draft, addon, index);
        }

        private static bool Same(in C3SettingsValues one, in C3SettingsValues other) =>
            (one.Addons, one.AddonOrder, one.AddonVersions) == (other.Addons, other.AddonOrder, other.AddonVersions);

        public bool Unapplied => !Same(draft, process.Settings.Current);

        // New asset overrides rerun the asset stage, new addons the text
        // stage and the gameplay data: on workers, before an apply takes
        // them. Done, it ends at once.
        public Task PrepareAsync()
        {
            C3SettingsValues values = Applied();
            if (prepared is { IsFaulted: false, IsCanceled: false } && Same(values, preparedFor)) return prepared;
            preparedFor = values;
            C3SettingsValues current = process.Settings.Current;
            bool validate = current.AddonVersions != values.AddonVersions || current.AddonOrder != values.AddonOrder ||
                shown.Addons.Any(addon => shown.Requested(addon, values) && !shown.Requested(addon, current));
            Task presets = validate
                ? Task.Run(async () =>
                {
                    C3World.C3MatchPresets loaded = await C3World.C3WorldCatalogLoader.LocalPresetsAsync(process.Install, values);
                    foreach (C3World.C3Generator generator in loaded.Generators)
                    {
                        C3LobbyMap map = C3LobbyMap.Fresh(new System.Random(0)).WithValues(
                            new Dictionary<string, string> { [C3World.C3MapSettings.Generator] = generator.Id });
                        C3RoomOptions.Build(loaded, C3RoomOptions.Fit(loaded, map));
                    }
                })
                : C3World.C3WorldCatalogLoader.PreloadAddonDataAsync(process.Install, values);
            return prepared = Task.WhenAll(C3Assets.C3AssetSet.PrepareAsync(process, C3WorkshopAssets.GetRoots(values, process.Install)),
                process.TextCatalogs.PrepareAsync(values), presets);
        }

        // Only the addons' own settings apply: the rest stay as they are now.
        public Task ApplyAsync()
        {
            C3AddonRegistry before = shown;
            process.Settings.Save(Applied());
            draft = process.Settings.Current;
            // Another version chosen reads the addons anew.
            if (process.Install.Addons != before) Changed?.Invoke();
            return Task.CompletedTask;
        }

        // The settings with the draft's addons: only those an apply changes.
        private C3SettingsValues Applied()
        {
            C3SettingsValues values = process.Settings.Current;
            (values.Addons, values.AddonOrder, values.AddonVersions) = (draft.Addons, draft.AddonOrder, draft.AddonVersions);
            return values;
        }
    }

    // A hosted room's addons as its server's policy and state have them: its controller turns the optional ones.
    public sealed class C3RoomAddonsView
    {
        public C3RoomAddonsView(IReadOnlyList<C3RoomAddon> addons, bool controls,
            Func<IReadOnlyList<(string Id, bool On)>, Task> turn)
        {
            Addons = addons;
            Controls = controls;
            Turn = turn;
        }

        public IReadOnlyList<C3RoomAddon> Addons { get; }
        public bool Controls { get; }
        // Asks the room's server to turn them in one change: done once the
        // room has them, failed with why it refused.
        public Func<IReadOnlyList<(string Id, bool On)>, Task> Turn { get; }

        public bool Turns(C3RoomAddon addon) => Controls && addon.State != C3RoomAddonState.Required;
    }

    // A hosted room's addons from its server, over this install's for every
    // other addon (local): the room's are turned through a lobby request by
    // its controller alone, on Apply as the others are, load in its order and
    // its server's versions, and one the player has no installed copy of is
    // listed under the others.
    public sealed class C3RoomAddonSource : IC3AddonSource
    {
        private readonly IC3AddonSource local;
        private readonly Func<C3RoomAddonsView?> read;
        private readonly C3UiText text;
        private readonly Func<C3AddonRegistry> registry;
        private readonly IReadOnlyCollection<string> hidden;
        private C3RoomAddonsView? room;
        // The room's addons the controller turned and Apply asks for.
        private readonly Dictionary<string, bool> staged = new();

        public C3RoomAddonSource(IC3AddonSource local, Func<C3RoomAddonsView?> read, C3UiText text,
            Func<C3AddonRegistry> registry, IReadOnlyCollection<string> hidden)
        {
            this.local = local;
            this.read = read;
            this.text = text;
            this.registry = registry;
            this.hidden = hidden;
            room = read();
            local.Changed += () => Changed?.Invoke();
        }

        public event Action? Changed;

        // The room changed: the rows follow once what they show does.
        public void Refresh()
        {
            C3RoomAddonsView? now = read();
            if (now?.Controls == room?.Controls && (now?.Addons ?? Array.Empty<C3RoomAddon>())
                    .SequenceEqual(room?.Addons ?? Array.Empty<C3RoomAddon>())) return;
            room = now;
            foreach (string id in staged.Keys.ToArray())
                if (InRoom(id) is not { } listed || !room!.Turns(listed) || On(listed) == staged[id]) staged.Remove(id);
            Changed?.Invoke();
        }

        private static bool On(C3RoomAddon addon) => addon.State != C3RoomAddonState.Off;

        // As the controller turned it, else as the room has it.
        private bool Shown(C3RoomAddon addon) => staged.TryGetValue(addon.Id, out bool on) ? on : On(addon);

        private C3RoomAddon? InRoom(string id) =>
            room?.Addons.Where(listed => listed.Id == id).Cast<C3RoomAddon?>().FirstOrDefault();

        // Why a room's addon is locked: the room needs it, or only its controller turns it.
        private string Lock(C3RoomAddon addon) => addon.State == C3RoomAddonState.Required
            ? text.Key("ui.addons.required_by_room", "Required by the room's server")
            : text.Key("ui.addons.set_by_room_host", "Set by the room host");

        public IReadOnlyList<C3AddonRow> Rows
        {
            get
            {
                var rows = new List<C3AddonRow>();
                IReadOnlyList<C3AddonRow> locals = local.Rows;
                C3AddonRegistry addons = registry();
                bool Requires(string id, string other) => addons.Find(id) is { } addon && addons.Find(other) is { } needed &&
                    addons.DependsOn(addon, needed, required: true);
                // Hidden and downloaded addons still take part in dependency
                // cascades, though neither has a local row. The room owns
                // every non-client addon; no local toggle may turn one with it.
                C3Addon[] held = room == null ? Array.Empty<C3Addon>() : addons.Addons
                    .Where(addon => !addon.Manifest.Core &&
                        addon.Manifest.Sides().Any(side => side != C3AddonSide.Client)).ToArray();
                foreach (C3AddonRow row in locals)
                {
                    if (InRoom(row.Id) is not { } listed)
                    {
                        string? why = null;
                        string[] needed = held.Where(other => Requires(row.Id, other.Id)).Select(other => other.Id).ToArray();
                        if (held.Any(other => other.Id == row.Id))
                        {
                            why = text.Key("ui.addons.not_in_room", "Not offered by the room's server");
                            row.On = false;
                        }
                        else if (needed.Where(id => InRoom(id) is not { } offered || !Shown(offered))
                                     .Select(id => addons.Find(id)!.Name).ToArray() is { Length: > 0 } unavailable)
                        {
                            why = string.Format(text.Key("ui.addons.requires_in_room", "Requires addons unavailable in this room: {0}"),
                                string.Join(", ", unavailable));
                            row.On = false;
                        }
                        else if (held.Where(other => other.Manifest.Adapts == null && local.IsOn(other.Id) &&
                                     Requires(other.Id, row.Id)).Select(other => other.Name).ToArray() is { Length: > 0 } requiring)
                            why = string.Format(text.Key("ui.addons.turn_off_dependents", "Turning this off also turns off: {0}"),
                                string.Join(", ", requiring));
                        else if (!row.On && needed.Any(id => !local.IsOn(id)))
                            why = text.Key("ui.addons.used_by_room", "Used by this room.");

                        if (why != null)
                        {
                            row.CanToggle = false;
                            row.LockReason = why;
                            row.Details = row.Details.Append(why).ToArray();
                            row.Movable = false;
                            row.CanChooseVersion = false;
                        }
                        rows.Add(row);
                        continue;
                    }

                    bool turns = room!.Turns(listed);
                    row.On = Shown(listed);
                    row.CanToggle = turns;
                    row.LockReason = turns ? null : Lock(listed);
                    if (!turns) row.Details = row.Details.Append(Lock(listed)).ToArray();
                    row.Movable = false;
                    row.CanChooseVersion = false;
                    rows.Add(row);
                }

                foreach (C3RoomAddon listed in room?.Addons ?? Array.Empty<C3RoomAddon>())
                {
                    // An adapter goes with its item, never a row of its own.
                    if (rows.Exists(row => row.Id == listed.Id) || hidden.Contains(listed.Id) ||
                        registry().Versions(listed.Id).FirstOrDefault()?.Manifest.Adapts != null) continue;
                    bool turns = room!.Turns(listed);
                    var details = new List<string> { text.Key("ui.addons.not_installed", "Not installed") };
                    if (!turns) details.Add(Lock(listed));
                    rows.Add(new C3AddonRow
                    {
                        Id = listed.Id,
                        Element = "addon-" + listed.Id,
                        Name = registry().Versions(listed.Id).FirstOrDefault()?.Name ?? listed.Id,
                        Kinds = new[] { listed.Bot || listed.Host ? C3AddonSide.Server : C3AddonSide.Common },
                        Version = listed.Version,
                        Details = details,
                        On = Shown(listed),
                        CanToggle = turns,
                        LockReason = turns ? null : Lock(listed)
                    });
                }

                return rows;
            }
        }

        public bool IsOn(string id) => InRoom(id) is { } offered ? Shown(offered) : local.IsOn(id);

        public void Turn(string id, bool on)
        {
            if (Rows.FirstOrDefault(row => row.Id == id) is not { CanToggle: true, LockReason: null }) return;
            if (InRoom(id) is not { } listed)
            {
                local.Turn(id, on);
                return;
            }

            if (!room!.Turns(listed)) return;
            if (on == On(listed)) staged.Remove(id);
            else staged[id] = on;
        }

        public IReadOnlyList<string> TurnsOffWith(string id) =>
            InRoom(id) == null ? local.TurnsOffWith(id) : Array.Empty<string>();

        public void Choose(string id, string version)
        {
            if (InRoom(id) == null) local.Choose(id, version);
        }

        public void SetOption(string id, int value) => local.SetOption(id, value);

        public void Move(string id, int index)
        {
            if (InRoom(id) == null) local.Move(id, index);
        }

        public bool Unapplied => staged.Count != 0 || local.Unapplied;
        public Task PrepareAsync() => local.PrepareAsync();

        // The room's addons first, all in one request; the player's own
        // only once the room took them, so a refusal applies nothing.
        public async Task ApplyAsync()
        {
            if (room is { } current)
            {
                (string Id, bool On)[] turned = staged
                    .Where(entry => InRoom(entry.Key) is { } listed && current.Turns(listed))
                    .Select(entry => (entry.Key, entry.Value)).ToArray();
                if (turned.Length != 0) await current.Turn(turned);
            }

            staged.Clear();
            if (local.Unapplied) await local.ApplyAsync();
        }
    }
}
