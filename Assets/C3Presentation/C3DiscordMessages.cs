// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using Newtonsoft.Json;

namespace C3Presentation
{
    // The JSON of the Discord client's IPC (C3DiscordIpc). Discord wants an
    // unset field absent, so the serializer leaves out nulls; link.xml keeps
    // these types for Newtonsoft under IL2CPP.
    internal sealed class C3DiscordHandshake
    {
        [JsonProperty("v")] public int Version = 1;
        [JsonProperty("client_id")] public string ClientId = string.Empty;
    }

    internal sealed class C3DiscordCommand
    {
        [JsonProperty("cmd")] public string Command = "SET_ACTIVITY";
        [JsonProperty("nonce")] public string Nonce = string.Empty;
        [JsonProperty("args")] public C3DiscordActivityArguments Arguments = new();
    }

    internal sealed class C3DiscordActivityArguments
    {
        [JsonProperty("pid")] public int Process;

        // Null clears the activity, so it is sent as null.
        [JsonProperty("activity", NullValueHandling = NullValueHandling.Include)]
        public C3DiscordActivityPayload? Activity;
    }

    internal sealed class C3DiscordActivityPayload
    {
        [JsonProperty("type")] public int Type;
        [JsonProperty("details")] public string? Details;
        [JsonProperty("state")] public string? State;
        [JsonProperty("assets")] public C3DiscordActivityAssets Assets = new();
        [JsonProperty("timestamps")] public C3DiscordActivityTimestamps? Timestamps;
        [JsonProperty("party")] public C3DiscordActivityParty? Party;
        [JsonProperty("buttons")] public C3DiscordActivityButton[]? Buttons;
    }

    internal sealed class C3DiscordActivityAssets
    {
        [JsonProperty("large_image")] public string? LargeImage;
        [JsonProperty("large_text")] public string? LargeText;
        [JsonProperty("small_image")] public string? SmallImage;
        [JsonProperty("small_text")] public string? SmallText;
    }

    internal sealed class C3DiscordActivityTimestamps
    {
        // Unix seconds.
        [JsonProperty("start")] public long Start;
    }

    internal sealed class C3DiscordActivityParty
    {
        [JsonProperty("id")] public string Id = string.Empty;
        // The members, then the most there may be.
        [JsonProperty("size")] public int[] Size = { 0, 0 };
    }

    internal sealed class C3DiscordActivityButton
    {
        [JsonProperty("label")] public string Label = string.Empty;
        [JsonProperty("url")] public string Url = string.Empty;
    }

    // Discord's answer to a command, and the payload of its close: data
    // names the error of an ERROR answer, and the close's reason itself.
    internal sealed class C3DiscordAnswer
    {
        [JsonProperty("cmd")] public string? Command;
        [JsonProperty("evt")] public string? Event;
        [JsonProperty("nonce")] public string? Nonce;
        [JsonProperty("data")] public C3DiscordError? Data;
        [JsonProperty("code")] public int Code;
        [JsonProperty("message")] public string? Message;
    }

    internal sealed class C3DiscordError
    {
        [JsonProperty("code")] public int Code;
        [JsonProperty("message")] public string? Message;
    }
}
