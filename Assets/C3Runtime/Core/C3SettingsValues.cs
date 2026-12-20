// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace C3Runtime
{
    // A recorded video's size; Window, the default: the game window's.
    public enum C3VideoSize { Window, FullHd, Qhd, Uhd, Custom }

    public enum C3FrameRateLimit
    {
        Unlimited = -1,
        Fps30 = 30,
        Fps60 = 60,
        Fps90 = 90,
        Fps120 = 120,
        Fps144 = 144,
        Fps240 = 240
    }

    public enum C3FullscreenType { Borderless, Exclusive, Native }
    public enum C3InspectionMode { Modern, Legacy }
    // When a group of world badges shows. ShowOnHover: over the object under
    // the cursor and the selected ones. The badge key (interface:badges)
    // shows every badge of a hover or hold-to-show group and hides a
    // hold-to-hide group while it is down.
    public enum C3WorldBadgeMode { Always, ShowOnHover, HoldToShow, HoldToHide, Off }
    // Which kind a mixed box or click keeps: land units or ships, or both.
    public enum C3BoxSelection { LandUnitsFirst, ShipsFirst, Everything }
    // Whether a room this player hosts sends a joiner a common addon it
    // lacks: always, never, or once the host confirms.
    public enum C3AddonSharing { On, Off, Request }
    public enum C3TextureFiltering { None, Isotropic, Anisotropic, Anisotropic4x, Anisotropic8x, Anisotropic16x }
    public enum C3TextureQuality { Low, Medium, High }
    public enum C3ShaderQuality { ShaderModel2, ShaderModel3 }
    public enum C3ShadowQuality { Off, Low, Medium, High }
    public enum C3ShadowSamplingStyle { Default, Original, Hard, Soft350, Soft512, Soft1000 }
    public enum C3WaterReflectionQuality { Low, Medium, High }
    public enum C3LightingStyle { Original, Bright, MGraphics }
    public enum C3GraphicsPreset { Low, Medium, High, Custom }
    public enum C3Upscaler { Fsr, Bilinear }
    public enum C3GraphicsBackend { Automatic, Direct3D11, Direct3D12, Vulkan, Metal }

    // The base package's locale ids, the original's locale folder names; the
    // set of locales is data.
    public static class C3VanillaLocales
    {
        public const string English = "en";
        public const string Ukrainian = "uk";
        public const string Polish = "pl";
        public const string Czech = "cs";
        public const string German = "de";
        public const string French = "fr";
        public const string Russian = "ru";
        public const string Turkish = "tu";
    }

    [Serializable]
    public struct C3SettingsValues
    {
        public const float MinimumInterfaceScale = 0.5f;
        public const float MaximumInterfaceScale = 3f;
        public const int PlayerColors = 16;
        // The locale every text falls back to; the others are data.
        public const string DefaultLocale = C3VanillaLocales.English;

        public bool VerticalSync;
        public bool Fullscreen;
        // Applies while Fullscreen is on; windowed keeps it for the next switch.
        public C3FullscreenType FullscreenType;
        public int ResolutionWidth;
        public int ResolutionHeight;
        public int WindowWidth;
        public int WindowHeight;
        public C3FrameRateLimit FrameRateLimit;
        public C3TextureFiltering TextureFiltering;
        public C3TextureQuality TextureQuality;
        public C3ShaderQuality ShaderQuality;
        public C3ShadowQuality ShadowQuality;
        public C3WaterReflectionQuality WaterReflectionQuality;
        public bool ScreenSpaceAmbientOcclusion;
        public bool FastApproximateAntiAliasing;
        public int RenderScalePercent;
        public C3Upscaler Upscaler;
        public float FsrSharpness;
        public C3GraphicsBackend GraphicsBackend;
        // The enhancements set apart from their defaults: entries "key=1" or
        // "key=0" separated by ';', in key order (C3Enhancement). One text,
        // so two settings compare by value.
        public string Enhancements;
        public bool ScaleCursorWithInterface;
        public bool NewUI;
        public C3InspectionMode InspectionMode;
        public C3BoxSelection BoxSelection;
        public float MasterVolume;
        public float MusicVolume;
        public float AmbientVolume;
        public float SoundEffectsVolume;
        public float InterfaceVolume;
        public float VoiceVolume;
        // A chat line from someone else sounds in an always-shown chat (a room's), while a chat is
        // closed, or while the game is in the background.
        public bool ChatSound;
        public float InterfaceScale;
        public bool EdgeScrolling;
        // The wheel zooms the minimap and a middle drag pans it.
        public bool MinimapZoom;
        // Our touchpad gestures (C3Trackpad); off, a touchpad is a plain mouse.
        public bool Touchpad;
        public bool RepeatingProductionOnLeftClick;
        public bool ZSelectsAllTypes;
        public bool SquadCenterOnFirstRow;
        // Shift-drag previews a construction row; mouse up orders it.
        public bool ShiftPlansBuildings;
        // Ctrl over a landing gives selected ferries each their own landing
        // spot (C3FerryLandings).
        public bool FerryLandingSpots;
        // A placed mill's ghost shows the wheat it would sow.
        public bool ShowMillFields;
        // Towers, artillery and ships show their weapon ranges.
        public bool ShowWeaponRanges;
        // The world badges by group: mine counts over their resource icons,
        // a transport's passengers, a building's production and its research.
        public C3WorldBadgeMode MineBadges;
        public C3WorldBadgeMode TransportBadges;
        public C3WorldBadgeMode ProductionBadges;
        public C3WorldBadgeMode UpgradeBadges;
        // Badges also over allies whose economy the match shares, not only
        // the viewer's own.
        public bool AlliedBadges;
        // A command that waits only for a research shows disabled with that
        // research among its requirements; off, it is hidden, as in the
        // original.
        public bool ShowLockedCommands;
        // The control groups beside the squads.
        public bool ShowControlGroups;
        // The squads' tab beside the control groups'.
        public bool ShowSquads;
        public bool Autosave;
        // The player's default game speed preset id for Custom Game and new
        // rooms; saved only on a manual change in Settings.
        public string GameSpeed;
        public bool MouseLock;
        // The chat's /fps, /ping and /tick readouts beside the game time.
        public bool ShowFps;
        public bool ShowPing;
        public bool ShowTick;
        // The match chat stays open while its input has no focus.
        public bool ChatPinned;
        // The match chat's frame in HUD units; zero for the default size.
        public float ChatWidth;
        public float ChatHeight;
        // The game menu's match rules show their title alone.
        public bool MatchRulesFolded;
        // The editor's tool windows folded to their title, by window name, separated by ';'.
        public string EditorWindowsFolded;
        // The replay recorder's video: its size, the custom
        // size, its frames a second, and whether the interface shows in it.
        public C3VideoSize VideoSize;
        public int VideoWidth;
        public int VideoHeight;
        public int VideoFrameRate;
        public bool VideoInterface;

        public readonly bool EditorWindowFolded(string window) =>
            (EditorWindowsFolded ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries).Contains(window);

        public void SetEditorWindowFolded(string window, bool folded)
        {
            List<string> windows = (EditorWindowsFolded ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Where(each => each != window).ToList();
            if (folded) windows.Add(window);
            EditorWindowsFolded = string.Join(";", windows);
        }
        public float CameraMoveSpeed;
        public float CameraZoomSpeed;
        public float CameraRotationSpeed;
        // A locale id, the base package's or an addon's.
        public string Locale;

        // Missing or empty overrides use the default bindings.
        public C3HotkeyBinding[] Hotkeys;

        // The name other players see in rooms and online; empty means the OS
        // user name. The profile keeps it, not the settings (C3Profile).
        public string PlayerName;

        // Streamer mode: every player's nickname, this player's too, shows
        // as a stand-in (C3StreamerNames).
        public bool StreamerMode;

        // Shows what this player does in the local Discord client
        // (C3DiscordPresence).
        public bool DiscordActivity;

        // The flag colour a player takes in a room when it is free: an index
        // into the eight lobby colours.
        public int PlayerColor;

        // What a room this player hosts does when a joiner asks for an addon.
        public C3AddonSharing AddonSharing;

        // The player accepted the configured privacy policy on the
        // disclaimer, which then no longer opens (C3Disclaimer).
        public bool PrivacyPolicyAccepted;

        // The addons the player set: entries separated by ';', each an id,
        // '=', 1 or 0 for on or off, then its options as ",key=value". An
        // addon without an entry is as its kind starts
        // (C3Addon.EnabledByDefault). One text, so two settings compare by
        // value.
        public string Addons;

        // The order the player gave the addons, ids separated by ';'; one
        // not named follows them, as installed.
        public string AddonOrder;

        public readonly IEnumerable<string> AddonOrderIds =>
            (AddonOrder ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries);

        // The version the player chose of an addon installed in several,
        // entries "id=version" separated by ';' (C3AddonRegistry).
        public string AddonVersions;

        public readonly string? AddonVersion(string id)
        {
            foreach (string entry in (AddonVersions ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries))
                if (entry.StartsWith(id + "=", StringComparison.Ordinal)) return entry.Substring(id.Length + 1);
            return null;
        }

        // Sets an addon's chosen version in place, or adds it last; null forgets it.
        public void SetAddonVersion(string id, string? version)
        {
            List<string> entries = (AddonVersions ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Where(entry => !entry.StartsWith(id + "=", StringComparison.Ordinal)).ToList();
            if (version != null) entries.Add(id + "=" + version);
            AddonVersions = string.Join(";", entries);
        }

        public readonly bool Enhancement(C3Enhancement enhancement) =>
            EnhancementEntries().TryGetValue(enhancement.Key, out bool enabled) ? enabled : enhancement.Default;

        // Its default drops the entry, so a setting put back compares equal;
        // one already as asked leaves the text as it was.
        public void SetEnhancement(C3Enhancement enhancement, bool enabled)
        {
            SortedDictionary<string, bool> entries = EnhancementEntries();
            if (enabled == enhancement.Default) entries.Remove(enhancement.Key);
            else entries[enhancement.Key] = enabled;
            string text = Encode(entries);
            if (text != (Enhancements ?? string.Empty)) Enhancements = text;
        }

        // The text in its one form: each key once, in key order, none at its
        // default, so equal choices compare equal however they were made.
        internal void NormalizeEnhancements(IReadOnlyList<C3Enhancement> enhancements)
        {
            SortedDictionary<string, bool> entries = EnhancementEntries();
            foreach (C3Enhancement enhancement in enhancements)
                if (entries.TryGetValue(enhancement.Key, out bool enabled) && enabled == enhancement.Default)
                    entries.Remove(enhancement.Key);
            Enhancements = Encode(entries);
        }

        // The entries that read, "key=1" or "key=0"; of a repeated key the last.
        private readonly SortedDictionary<string, bool> EnhancementEntries()
        {
            var entries = new SortedDictionary<string, bool>(StringComparer.Ordinal);
            foreach (string entry in (Enhancements ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                int equals = entry.IndexOf('=');
                if (equals <= 0) continue;
                string value = entry.Substring(equals + 1);
                if (value is "1" or "0") entries[entry.Substring(0, equals)] = value == "1";
            }
            return entries;
        }

        private static string Encode(SortedDictionary<string, bool> entries) =>
            string.Join(";", entries.Select(entry => entry.Key + (entry.Value ? "=1" : "=0")));

        private readonly IEnumerable<string[]> AddonEntries => (Addons ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries).Select(entry => entry.Split(','));

        // The addons that have an entry.
        public readonly IEnumerable<string> AddonIds => AddonEntries.Select(entry => entry[0].Split('=')[0]);

        public readonly bool? AddonEnabled(string id)
        {
            foreach (string[] entry in AddonEntries)
                if (entry[0].StartsWith(id + "=", StringComparison.Ordinal)) return entry[0].EndsWith("=1", StringComparison.Ordinal);
            return null;
        }

        public readonly string? AddonOption(string id, string key)
        {
            foreach (string[] entry in AddonEntries)
                if (entry[0].StartsWith(id + "=", StringComparison.Ordinal))
                    foreach (string option in entry.Skip(1))
                        if (option.StartsWith(key + "=", StringComparison.Ordinal)) return option.Substring(key.Length + 1);
            return null;
        }

        // Sets an addon's entry in place, or adds it last. One that says
        // what the addon starts as (enabledByDefault) is dropped with its
        // options, so a setting put back compares equal; an entry that
        // stays keeps its options where none is given.
        public void SetAddon(string id, bool enabled, bool enabledByDefault = false, string? option = null)
        {
            List<string> entries = (Addons ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries).ToList();
            int index = entries.FindIndex(other => other.StartsWith(id + "=", StringComparison.Ordinal));
            int options = index < 0 ? -1 : entries[index].IndexOf(',');
            string entry = id + (enabled ? "=1" : "=0") +
                (option != null ? "," + option : options < 0 ? string.Empty : entries[index].Substring(options));
            if (enabled == enabledByDefault && option == null)
            {
                if (index >= 0) entries.RemoveAt(index);
            }
            else if (index >= 0) entries[index] = entry;
            else entries.Add(entry);
            Addons = string.Join(";", entries);
        }

        // The Workshop items the game handles itself are addon entries;
        // these read and set them as the settings they were.
        private readonly bool Item(ulong item) => AddonEnabled(C3LegacyAddons.Id(item)) == true;
        public bool HdTerrain { readonly get => Item(C3WorkshopAssets.HdTerrain); set => SetAddon(C3LegacyAddons.Id(C3WorkshopAssets.HdTerrain), value); }
        public bool DarkWater { readonly get => Item(C3WorkshopAssets.DarkWater); set => SetAddon(C3LegacyAddons.Id(C3WorkshopAssets.DarkWater), value); }
        public bool AlternateUnitIndicators { readonly get => Item(C3WorkshopAssets.Misc); set => SetAddon(C3LegacyAddons.Id(C3WorkshopAssets.Misc), value); }
        public bool MGraphicsInterface { readonly get => Item(C3WorkshopAssets.Interface); set => SetAddon(C3LegacyAddons.Id(C3WorkshopAssets.Interface), value); }
        public bool ImprovedMinimap { readonly get => Item(C3WorkshopAssets.ImprovedMinimap); set => SetAddon(C3LegacyAddons.Id(C3WorkshopAssets.ImprovedMinimap), value); }

        // Whether a Workshop item's files load after another's: the player's
        // order first, then the items the game handles in their own order.
        private readonly bool LoadsAfter(ulong item, ulong other)
        {
            List<string> order = AddonOrderIds.ToList();
            foreach (ulong handled in C3WorkshopAssets.Handled)
                if (!order.Contains(C3LegacyAddons.Id(handled))) order.Add(C3LegacyAddons.Id(handled));
            return order.IndexOf(C3LegacyAddons.Id(item)) > order.IndexOf(C3LegacyAddons.Id(other));
        }

        // The lighting the match takes from the two lighting items, or neither.
        public C3LightingStyle LightingStyle
        {
            readonly get
            {
                bool bright = Item(C3WorkshopAssets.BrightLighting), lights = Item(C3WorkshopAssets.Lights);
                if (bright && lights)
                    // Both on: the one later in the addons' order lights the
                    // match, as its files win (C3WorkshopAssets.GetRoots).
                    return LoadsAfter(C3WorkshopAssets.Lights, C3WorkshopAssets.BrightLighting)
                        ? C3LightingStyle.MGraphics : C3LightingStyle.Bright;
                return lights ? C3LightingStyle.MGraphics : bright ? C3LightingStyle.Bright : C3LightingStyle.Original;
            }
            set
            {
                SetAddon(C3LegacyAddons.Id(C3WorkshopAssets.BrightLighting), value == C3LightingStyle.Bright);
                SetAddon(C3LegacyAddons.Id(C3WorkshopAssets.Lights), value == C3LightingStyle.MGraphics);
            }
        }

        // Better Shadows, on with its sampling option.
        public C3ShadowSamplingStyle ShadowSampling
        {
            readonly get => Item(C3WorkshopAssets.BetterShadows) && Enum.TryParse(
                AddonOption(C3LegacyAddons.Id(C3WorkshopAssets.BetterShadows), "sampling"), out C3ShadowSamplingStyle style)
                ? style : C3ShadowSamplingStyle.Default;
            set => SetAddon(C3LegacyAddons.Id(C3WorkshopAssets.BetterShadows), value != C3ShadowSamplingStyle.Default,
                option: value == C3ShadowSamplingStyle.Default ? null : "sampling=" + value);
        }

        // The player settings open the first window at 1920x1080, so
        // the defaults match it on a 1080p or larger display and nothing changes.
        private static Vector2Int DefaultSize(DisplayInfo? window, bool workArea)
        {
            if (window is not { } display) return new Vector2Int(1920, 1080);
            Vector2Int available = workArea ? display.workArea.size : new Vector2Int(display.width, display.height);
            // A scaled desktop's backing surface can exceed the physical display.
            return new Vector2Int(Math.Clamp(available.x, 640, 1920), Math.Clamp(available.y, 480, 1080));
        }

        public Vector2Int RequestedResolution
        {
            readonly get => Fullscreen
                ? new Vector2Int(ResolutionWidth, ResolutionHeight)
                : new Vector2Int(WindowWidth, WindowHeight);
            set
            {
                if (Fullscreen)
                    (ResolutionWidth, ResolutionHeight) = (value.x, value.y);
                else
                    (WindowWidth, WindowHeight) = (value.x, value.y);
            }
        }

        public readonly FullScreenMode ScreenMode => !Fullscreen ? FullScreenMode.Windowed : FullscreenType switch
        {
            C3FullscreenType.Exclusive => FullScreenMode.ExclusiveFullScreen,
            C3FullscreenType.Native => FullScreenMode.MaximizedWindow,
            _ => FullScreenMode.FullScreenWindow
        };

        // Unity has exclusive mode only on Windows. macOS's own fullscreen is
        // a Space (the green button), which Unity calls MaximizedWindow.
        internal static C3FullscreenType[] FullscreenTypes(RuntimePlatform platform) => platform switch
        {
            RuntimePlatform.WindowsPlayer or RuntimePlatform.WindowsEditor =>
                new[] { C3FullscreenType.Borderless, C3FullscreenType.Exclusive },
            RuntimePlatform.OSXPlayer or RuntimePlatform.OSXEditor =>
                new[] { C3FullscreenType.Native },
            _ => new[] { C3FullscreenType.Borderless }
        };

        // Unity's Wayland backend leaves a smaller fullscreen frame at its own
        // size without scaling the pointer to it, so Linux
        // fullscreen always takes the display's size.
        internal static bool FullscreenAtDisplaySize(RuntimePlatform platform) =>
            platform == RuntimePlatform.LinuxPlayer;

        // The window's mode as settings. A mode this platform offers no type
        // for (a maximized window on Windows) reads as windowed.
        internal static C3SettingsValues WithScreenMode(C3SettingsValues values, FullScreenMode mode,
            RuntimePlatform platform)
        {
            C3FullscreenType[] types = FullscreenTypes(platform);
            C3FullscreenType type = mode switch
            {
                FullScreenMode.ExclusiveFullScreen => C3FullscreenType.Exclusive,
                FullScreenMode.MaximizedWindow => C3FullscreenType.Native,
                _ => types[0]
            };
            values.Fullscreen = mode != FullScreenMode.Windowed && Array.IndexOf(types, type) >= 0;
            if (values.Fullscreen) values.FullscreenType = type;
            return values;
        }

        // The graphics a first run starts with, by the GPU; settings the
        // player saved keep their own. Software and Intel processor graphics
        // take Low, other integrated GPUs and small discrete cards Medium,
        // the rest High. A 4 GB card reports a little under 4096 MB.
        internal const int HighPresetMinimumMemoryMegabytes = 3584;

        public static C3GraphicsPreset DefaultGraphicsPreset(C3Gpu gpu) => gpu.Kind switch
        {
            C3GpuKind.Software => C3GraphicsPreset.Low,
            C3GpuKind.Integrated => gpu.IsIntelProcessorGraphics ? C3GraphicsPreset.Low : C3GraphicsPreset.Medium,
            C3GpuKind.Discrete when gpu.MemoryMegabytes < HighPresetMinimumMemoryMegabytes => C3GraphicsPreset.Medium,
            _ => C3GraphicsPreset.High
        };

        internal static C3SettingsValues MachineDefaults => DefaultsFor(C3Gpu.Current, MachineDisplay());

        // A Linux player without graphics has no display, and asking for one traps.
        internal static DisplayInfo? MachineDisplay() =>
            SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null
                ? null : Screen.mainWindowDisplayInfo;

        internal static C3SettingsValues DefaultsFor(C3Gpu gpu, DisplayInfo? display = null)
        {
            C3SettingsValues values = BaseDefaults(display);
            values.ApplyGraphicsPreset(DefaultGraphicsPreset(gpu));
            return values;
        }

        private static C3SettingsValues BaseDefaults(DisplayInfo? display) => new()
        {
            VerticalSync = false,
            Fullscreen = true,
            FullscreenType = Application.platform is RuntimePlatform.OSXPlayer or RuntimePlatform.OSXEditor
                ? C3FullscreenType.Native : C3FullscreenType.Borderless,
            ResolutionWidth = DefaultSize(display, workArea: false).x,
            ResolutionHeight = DefaultSize(display, workArea: false).y,
            WindowWidth = DefaultSize(display, workArea: true).x,
            WindowHeight = DefaultSize(display, workArea: true).y,
            FrameRateLimit = C3FrameRateLimit.Fps120,
            TextureFiltering = C3TextureFiltering.Anisotropic16x,
            TextureQuality = C3TextureQuality.High,
            ShaderQuality = C3ShaderQuality.ShaderModel3,
            ShadowQuality = C3ShadowQuality.Medium,
            WaterReflectionQuality = C3WaterReflectionQuality.High,
            ScreenSpaceAmbientOcclusion = true,
            FastApproximateAntiAliasing = true,
            RenderScalePercent = 100,
            Upscaler = C3Upscaler.Fsr,
            FsrSharpness = 0.92f,
            GraphicsBackend = C3GraphicsBackend.Automatic,
            Addons = string.Empty,
            AddonOrder = string.Empty,
            AddonVersions = string.Empty,
            EditorWindowsFolded = string.Empty,
            VideoSize = C3VideoSize.Window,
            VideoWidth = 3840,
            VideoHeight = 2160,
            VideoFrameRate = 60,
            VideoInterface = true,
            Enhancements = string.Empty,
            InspectionMode = C3InspectionMode.Modern,
            MasterVolume = 1,
            MusicVolume = 1,
            AmbientVolume = 1,
            SoundEffectsVolume = 1,
            InterfaceVolume = 1,
            VoiceVolume = 1,
            ChatSound = true,
            InterfaceScale = 1,
            EdgeScrolling = true,
            MinimapZoom = true,
            FerryLandingSpots = true,
            Touchpad = true,
            ShowMillFields = true,
            ShowWeaponRanges = true,
            MineBadges = C3WorldBadgeMode.Always,
            TransportBadges = C3WorldBadgeMode.Always,
            ProductionBadges = C3WorldBadgeMode.HoldToShow,
            UpgradeBadges = C3WorldBadgeMode.HoldToShow,
            AlliedBadges = true,
            ShowLockedCommands = true,
            ShowControlGroups = true,
            ShowSquads = true,
            Autosave = true,
            DiscordActivity = true,
            // Empty takes the speed presets' default.
            GameSpeed = string.Empty,
            NewUI = true,
            MouseLock = true,
            CameraMoveSpeed = 1,
            CameraZoomSpeed = 1,
            CameraRotationSpeed = 1,
            Locale = DefaultLocale,
            Hotkeys = Array.Empty<C3HotkeyBinding>(),
            PlayerName = Environment.UserName,
            AddonSharing = C3AddonSharing.Request
        };

        // These settings with the helpers a match's Helpers rule turns off
        // forced off.
        public readonly C3SettingsValues WithoutHelpers()
        {
            C3SettingsValues values = this;
            values.ShowWeaponRanges = false;
            values.ShowMillFields = false;
            values.MineBadges = C3WorldBadgeMode.Off;
            values.TransportBadges = C3WorldBadgeMode.Off;
            values.ProductionBadges = C3WorldBadgeMode.Off;
            values.UpgradeBadges = C3WorldBadgeMode.Off;
            values.AlliedBadges = false;
            values.ShowLockedCommands = false;
            values.InspectionMode = C3InspectionMode.Legacy;
            values.ShiftPlansBuildings = false;
            values.MinimapZoom = false;
            values.FerryLandingSpots = false;
            return values;
        }

        public readonly string EffectivePlayerName =>
            string.IsNullOrWhiteSpace(PlayerName) ? Environment.UserName : PlayerName.Trim();

        internal bool IsValid =>
            Enum.IsDefined(typeof(C3InspectionMode), InspectionMode) &&
            Enum.IsDefined(typeof(C3WorldBadgeMode), MineBadges) &&
            Enum.IsDefined(typeof(C3WorldBadgeMode), TransportBadges) &&
            Enum.IsDefined(typeof(C3WorldBadgeMode), ProductionBadges) &&
            Enum.IsDefined(typeof(C3WorldBadgeMode), UpgradeBadges) &&
            Enum.IsDefined(typeof(C3BoxSelection), BoxSelection) &&
            Enum.IsDefined(typeof(C3FrameRateLimit), FrameRateLimit) &&
            Enum.IsDefined(typeof(C3FullscreenType), FullscreenType) && ResolutionWidth >= 640 && ResolutionHeight >= 480 &&
            WindowWidth >= 640 && WindowHeight >= 480 &&
            Enum.IsDefined(typeof(C3TextureFiltering), TextureFiltering) &&
            Enum.IsDefined(typeof(C3TextureQuality), TextureQuality) &&
            Enum.IsDefined(typeof(C3ShaderQuality), ShaderQuality) &&
            Enum.IsDefined(typeof(C3ShadowQuality), ShadowQuality) &&
            Enum.IsDefined(typeof(C3ShadowSamplingStyle), ShadowSampling) &&
            Enum.IsDefined(typeof(C3WaterReflectionQuality), WaterReflectionQuality) &&
            Enum.IsDefined(typeof(C3LightingStyle), LightingStyle) &&
            RenderScalePercent is >= 50 and <= 200 && RenderScalePercent % 5 == 0 &&
            Enum.IsDefined(typeof(C3Upscaler), Upscaler) && InRange(FsrSharpness, 0, 1) &&
            Enum.IsDefined(typeof(C3GraphicsBackend), GraphicsBackend) &&
            InRange(MasterVolume, 0, 1) &&
            InRange(MusicVolume, 0, 1) &&
            InRange(AmbientVolume, 0, 1) &&
            InRange(SoundEffectsVolume, 0, 1) &&
            InRange(InterfaceVolume, 0, 1) &&
            InRange(VoiceVolume, 0, 1) &&
            InRange(InterfaceScale, MinimumInterfaceScale, MaximumInterfaceScale) &&
            !string.IsNullOrEmpty(Locale) &&
            IsValidGameSpeed(GameSpeed) &&
            PlayerColor is >= 0 and < PlayerColors &&
            Enum.IsDefined(typeof(C3AddonSharing), AddonSharing) &&
            ChatWidth >= 0 && ChatHeight >= 0 &&
            InRange(CameraMoveSpeed, 0.25f, 3) && InRange(CameraZoomSpeed, 0.25f, 3) &&
            InRange(CameraRotationSpeed, 0.25f, 3);

        public C3ShadowQuality EffectiveShadowQuality => ShadowSampling == C3ShadowSamplingStyle.Default
            ? ShadowQuality : C3ShadowQuality.High;

        public int TextureMipOffset => TextureQuality switch
        {
            C3TextureQuality.High => 0,
            C3TextureQuality.Medium => 1,
            C3TextureQuality.Low => 2,
            _ => throw new ArgumentOutOfRangeException(nameof(TextureQuality))
        };

        public C3GraphicsPreset GraphicsPreset => GraphicsPresetAmong(C3Enhancements.All);

        // The preset these settings match, enhancements among them.
        public readonly C3GraphicsPreset GraphicsPresetAmong(IReadOnlyList<C3Enhancement> enhancements)
        {
            for (C3GraphicsPreset preset = C3GraphicsPreset.Low; preset <= C3GraphicsPreset.High; preset++)
            {
                C3SettingsValues candidate = this;
                candidate.ApplyGraphicsPreset(preset, enhancements);
                if (candidate.Equals(this)) return preset;
            }
            return C3GraphicsPreset.Custom;
        }

        // enhancements: the ones the preset sets; null is every one.
        public void ApplyGraphicsPreset(C3GraphicsPreset preset, IReadOnlyList<C3Enhancement>? enhancements = null)
        {
            if (preset != C3GraphicsPreset.Custom)
            {
                ShadowSampling = C3ShadowSamplingStyle.Default;
                foreach (C3Enhancement enhancement in enhancements ?? C3Enhancements.All)
                    if (enhancement.SetByPresets) SetEnhancement(enhancement, enhancement.For(preset));
            }
            // The original's guiSetLow, guiSetMedium and guiSetHigh presets.
            (TextureFiltering, TextureQuality, ShaderQuality, ShadowQuality, WaterReflectionQuality,
                ScreenSpaceAmbientOcclusion, FastApproximateAntiAliasing) = preset switch
            {
                C3GraphicsPreset.Low => (C3TextureFiltering.Isotropic, C3TextureQuality.Low,
                    C3ShaderQuality.ShaderModel2, C3ShadowQuality.Off, C3WaterReflectionQuality.Low, false, false),
                C3GraphicsPreset.Medium => (C3TextureFiltering.Anisotropic4x, C3TextureQuality.Medium,
                    C3ShaderQuality.ShaderModel3, C3ShadowQuality.Low, C3WaterReflectionQuality.Medium, false, false),
                C3GraphicsPreset.High => (C3TextureFiltering.Anisotropic16x, C3TextureQuality.High,
                    C3ShaderQuality.ShaderModel3, C3ShadowQuality.Medium, C3WaterReflectionQuality.High, true, true),
                C3GraphicsPreset.Custom => (TextureFiltering, TextureQuality, ShaderQuality, ShadowQuality,
                    WaterReflectionQuality, ScreenSpaceAmbientOcclusion, FastApproximateAntiAliasing),
                _ => throw new ArgumentOutOfRangeException(nameof(preset))
            };
        }

        private static bool InRange(float value, float minimum, float maximum) =>
            value >= minimum && value <= maximum;

        // Empty is allowed so settings saved before GameSpeed pass validation
        // before defaults fill missing fields; otherwise a preset id.
        private static bool IsValidGameSpeed(string? id)
        {
            if (string.IsNullOrEmpty(id)) return true;
            if (id.Length > 48) return false;
            foreach (char c in id)
                if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_' or '.')) return false;
            return true;
        }
    }
}
