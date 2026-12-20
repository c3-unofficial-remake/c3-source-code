// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using C3Lua;

namespace C3Scripting
{
    // The match scenario.play starts: map settings and match rules by key,
    // as a room's script gives them, and its countries
    // in slot order. The first country is the player's; the others play
    // only as the scenario commands them. Settings are the game's for this
    // run alone, by field name as -c3-settings names them (Locale = "uk",
    // GraphicsPreset = "High"): over the player's, under the command
    // line's; nothing is saved.
    [C3LuaRecord(Read = true)]
    internal sealed class C3ScriptScenarioMatch
    {
        public Dictionary<string, string>? Settings;
        public Dictionary<string, string>? Map;
        public int? WeatherSeed;
        public Dictionary<string, string>? Rules;
        public List<C3ScriptScenarioCountry>? Countries;
    }

    // A country: its nation by id, its team (each its own when left out),
    // its colour (its slot's when left out) and the name it shows under,
    // in place of its player's (the side's own when left out).
    [C3LuaRecord(Read = true)]
    internal sealed class C3ScriptScenarioCountry
    {
        public string Nation = string.Empty;
        public int? Team;
        public int? Color;
        public string? Name;
    }

    // The main menu scenario.menu goes to: the game's settings for this
    // run alone, as scenario.play takes them.
    [C3LuaRecord(Read = true)]
    internal sealed class C3ScriptScenarioMenu
    {
        public Dictionary<string, string>? Settings;
    }

    // A film's shot, as the script opens it: its name,
    // how long it runs in seconds, or in video frames at a rate the script
    // assumes, whether the interface
    // draws and the fog is lifted, and the live enhancements it turns on
    // or off for its length.
    [C3LuaRecord(Read = true)]
    internal sealed class C3ScriptShot
    {
        public string Name = string.Empty;
        public double? Frames;
        public double? Seconds;
        public bool? Panels;
        public bool? RevealFog;
        public Dictionary<string, bool>? Effects;
    }

    // What a scenario reaches beyond @engine/server and @engine/client: the
    // matches it plays (C3ScenarioPlayer).
    internal interface IC3ScenarioStage
    {
        Task<bool> Play(C3ScriptScenarioMatch match, CancellationToken cancellationToken);
        Task<bool> Replay(string? path, CancellationToken cancellationToken);
        Task<int> Shot(C3ScriptShot shot, CancellationToken cancellationToken);
        Task Cut(CancellationToken cancellationToken);
        Task<bool> Menu(C3ScriptScenarioMenu? menu, CancellationToken cancellationToken);
        Task<bool> Follow(CancellationToken cancellationToken);
        void Settings(Dictionary<string, string> settings);
    }

    // @engine/scenario, which only a scenario's runtime serves.
    [C3ScriptGlobal("scenario")]
    internal sealed partial class C3ScenarioScripts
    {
        private readonly IC3ScenarioStage stage;
        // The runtime its waiting functions suspend threads of.
        internal C3ScriptHost host = null!;

        public C3ScenarioScripts(IC3ScenarioStage stage) => this.stage = stage;

        // Starts a match in this game, its server and client in this
        // process, on the map and rules given, and waits until it shows;
        // @engine/server and @engine/client then serve it; a match playing
        // before ends. In the map editor the map goes onto the editor's
        // world instead, as its New map makes one, and runs; the rules and
        // countries stay the editor's. Answers true once it shows.
        [C3ScriptFunction("play")]
        private Task<bool> Play(C3ScriptScenarioMatch match, CancellationToken cancellationToken) => stage.Play(match, cancellationToken);

        // Opens a film's shot: a recorder films from the next frame on, and
        // holds the script meanwhile while it prepares. Answers the frames
        // the shot runs at the recording's rate, so a script steps through
        // the same game time at any rate. Played on its own, the script films
        // nothing, goes on at once and hears the frames at 60 a second.
        [C3ScriptFunction("shot")]
        private Task<int> Shot(C3ScriptShot shot, CancellationToken cancellationToken) => stage.Shot(shot, cancellationToken);

        // Ends the shot open once its last frame has drawn; a recorder
        // that filmed fewer frames than the shot runs fails the film.
        [C3ScriptFunction("cut")]
        private Task Cut(CancellationToken cancellationToken) => stage.Cut(cancellationToken);

        // Sets one of the game's settings for the rest of this run alone, by
        // field name as scenario.play's settings name them
        // (scenario.setting("InterfaceScale", "1.5")), over that call's and
        // earlier ones', under the command line's; nothing is saved, and a
        // shot's enhancements stay over it.
        [C3ScriptFunction("setting")]
        private void Setting(string name, string value) =>
            stage.Settings(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [name] = value });

        // Opens a replay, the last match this scenario played when no file
        // is given, and waits until it shows; @engine/client serves it and
        // @engine/server serves nothing. Answers true; false in the map
        // editor, which it does not leave.
        [C3ScriptFunction("replay")]
        private Task<bool> Replay(string? path, CancellationToken cancellationToken) => stage.Replay(path, cancellationToken);

        // Goes to the main menu, out of any match playing, and waits until
        // it shows: @engine/client then serves its interface (client.ui)
        // and no match. Settings go as scenario.play's. Answers true; false
        // in the map editor, which it does not leave.
        [C3ScriptFunction("menu")]
        private Task<bool> Menu(C3ScriptScenarioMenu? menu, CancellationToken cancellationToken) => stage.Menu(menu, cancellationToken);

        // Waits for the match the script started through the interface
        // (Custom Game's Start, a campaign's Load, Load Game's Watch) to
        // show, then serves it as scenario.play's or scenario.replay's.
        // While a scenario plays, local play the interface starts runs in
        // this game, whatever the child server setting says. Answers true;
        // false in the map editor.
        [C3ScriptFunction("follow")]
        private Task<bool> Follow(CancellationToken cancellationToken) => stage.Follow(cancellationToken);
    }
}
