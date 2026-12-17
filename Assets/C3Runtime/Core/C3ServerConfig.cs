// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using System.ComponentModel;
using Newtonsoft.Json;

namespace C3Runtime
{
    [Description("Server and installation settings")]
    public sealed class C3ServerConfig
    {
        [JsonProperty("gameRoot"), Description("Cossacks 3 installation; the launcher finds it when empty.")]
        public string GameRoot { get; set; } = string.Empty;

        [JsonProperty("workshopRoots"),
         Description("Folders of Cossacks 3 Workshop items, one subfolder per item id, the first to hold an item winning; the launcher finds them when empty.")]
        public List<string> WorkshopRoots { get; set; } = new();

        [JsonProperty("port"), C3Range(0, ushort.MaxValue),
         Description("UDP port a dedicated server listens on, or a hosted room server advertises with publicAddress; 0 picks a free one.")]
        public int Port { get; set; } = 49152;

        [JsonProperty("bindAddress"),
         Description("IP address a dedicated server listens on; empty is 0.0.0.0.")]
        public string BindAddress { get; set; } = string.Empty;

        [JsonProperty("publicAddress"),
         Description("Public IPv4 address a hosted room server advertises with port; empty keeps ICE only.")]
        public string PublicAddress { get; set; } = string.Empty;

        [JsonProperty("coordinator"), Description("Game coordinator URL for online play and hosted rooms; empty disables online play.")]
        public string Coordinator { get; set; } = string.Empty;

        [JsonProperty("coordinatorToken"), C3Secret, Description("Optional coordinator token, sent on every coordinator request.")]
        public string CoordinatorToken { get; set; } = string.Empty;

        [JsonProperty("aboutUrl"), Description("The game's about page, linked from the disclaimer; empty shows no link.")]
        public string AboutUrl { get; set; } = string.Empty;

        [JsonProperty("privacyUrl"), Description("The privacy policy page, linked from the disclaimer; empty shows no link.")]
        public string PrivacyUrl { get; set; } = string.Empty;

        [JsonProperty("hostingToken"), C3Secret,
         Description("Account hosting credential for independently launched room servers; supply privately, preferably through C3_HOSTING_TOKEN.")]
        public string HostingToken { get; set; } = string.Empty;

        // Builds bundle their coordinator's Discord sign-in application.
        [JsonProperty("discordApplication"),
         Description("Discord application id the player's Discord activity shows under; empty shows none.")]
        public string DiscordApplication { get; set; } = string.Empty;

        [JsonProperty("stun"), Description("Comma-separated STUN servers for peer-to-peer connections; empty uses public ones.")]
        public string Stun { get; set; } = string.Empty;

        [JsonProperty("onlineName"),
         Description("Online nickname, 3 to 16 letters, digits, _, - or .; empty is the player name setting, or room-<random> on a hosted room server.")]
        public string OnlineName { get; set; } = string.Empty;

        [JsonProperty("onlineKey"), C3Secret,
         Description("Coordinator session key; empty is the one saved in settings, or a fresh one on a hosted room server.")]
        public string OnlineKey { get; set; } = string.Empty;

        [JsonProperty("roomName"), Description("Hosted room's game name; empty is the online name.")]
        public string RoomName { get; set; } = string.Empty;

        [JsonProperty("motd"),
         Description("Hosted room's message of the day, shown to each player who joins; may hold line breaks; empty shows none.")]
        public string Motd { get; set; } = string.Empty;

        [JsonProperty("drainFile"),
         Description("Writing this file drains a hosted room server: it quits once nobody plays; empty disables draining.")]
        public string DrainFile { get; set; } = string.Empty;

        [JsonProperty("dataFolder"),
         Description("Folder a dedicated or hosted room server keeps its matches, addons, maps, logs and caches in; empty is the working directory.")]
        public string DataFolder { get; set; } = string.Empty;

        [JsonProperty("matchFolder"),
         Description("Folder a dedicated or hosted room server records match files to; empty is Matches in the data folder, a relative path is under it.")]
        public string MatchFolder { get; set; } = string.Empty;

        [JsonProperty("addonFolder"),
         Description("A dedicated or hosted room server's Addons folder; empty is Addons in the data folder, a relative path is under it.")]
        public string AddonFolder { get; set; } = string.Empty;

        [JsonProperty("mapFolder"),
         Description("A dedicated or hosted room server's maps folder; empty is Maps in the data folder, a relative path is under it.")]
        public string MapFolder { get; set; } = string.Empty;

        [JsonProperty("logFolder"),
         Description("Folder a dedicated or hosted room server keeps session logs in; empty is Logs in the data folder, a relative path is under it.")]
        public string LogFolder { get; set; } = string.Empty;

        [JsonProperty("cacheFolder"),
         Description("A dedicated or hosted room server's cache and working files; empty is Cache in the data folder, a relative path is under it.")]
        public string CacheFolder { get; set; } = string.Empty;

        [JsonProperty("matchFilesKept"), C3Range(0, 100000),
         Description("Finished match files a dedicated or hosted room server keeps in its match folder; 0 keeps every one.")]
        public int MatchFilesKept { get; set; }

        [JsonProperty("captureReplay"), Description("Capture the replay feed in match files; disabling it keeps saves and checkpoints.")]
        public bool CaptureReplay { get; set; } = true;

        // The original's interval.
        [JsonProperty("autosaveSeconds"), C3Range(0, 24 * 3600),
         Description("Game seconds between a match server's autosaves; 0 disables them.")]
        public int AutosaveSeconds { get; set; } = 450;

        [JsonProperty("checkpointsKept"), C3Range(0, 1000),
         Description("Autosave checkpoints a match file keeps; 0 keeps every one, 1 keeps the last.")]
        public int CheckpointsKept { get; set; } = 1;

        [JsonProperty("endGraceSeconds"), C3Range(0, 24 * 3600),
         Description("Seconds a hosted room's match plays on after its result before it ends.")]
        public int EndGraceSeconds { get; set; } = 5 * 60;

        [JsonProperty("settings"),
         Description("Settings by field name over the saved ones, as a headless server takes them: Addons, AddonOrder, AddonVersions, AddonSharing.")]
        public Dictionary<string, string> Settings { get; set; } = new();

        [JsonProperty("addons"),
         Description("Addon folders, relative to c3.json, searched after the Addons folder: each is an addon, ours or a legacy addon, or a folder of them.")]
        public List<string> Addons { get; set; } = new();

        [JsonProperty("requiredAddons"),
         Description("Addon ids always on in a hosted room; with no policy key set, the addons its settings turn on.")]
        public List<string> RequiredAddons { get; set; } = new();

        [JsonProperty("optionalAddons"),
         Description("Addon ids a hosted room's controller turns on and off; empty is every addon the build bundles that is neither required nor hidden.")]
        public List<string> OptionalAddons { get; set; } = new();

        [JsonProperty("defaultAddons"),
         Description("Optional addon ids a hosted room starts with on.")]
        public List<string> DefaultAddons { get; set; } = new();

        [JsonProperty("hiddenAddons"),
         Description("Addon ids no addon list shows and no room offers as optional; they load as they would shown.")]
        public List<string> HiddenAddons { get; set; } = new();

        [JsonProperty("defaultEnabledAddons"),
         Description("Addon ids that start enabled until the player turns them off.")]
        public List<string> DefaultEnabledAddons { get; set; } = new();
    }
}
