// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System.Collections.Generic;
using System.ComponentModel;
using Newtonsoft.Json;

namespace C3Runtime
{
    // What a player host plays: offline, against a remote server, or as a
    // LAN host.
    public enum C3LaunchMode : byte
    {
        Offline,
        Remote,
        Host
    }

    // Per-launch, test, benchmark and debug flags: the command line and the
    // environment, never c3.json.
    [Description("Development, test and benchmark flags")]
    public sealed class C3DevFlags
    {
        [JsonProperty("server"), Description("Run as a server (batch mode): a room server with a hosting token, a dedicated server with match input.")]
        public bool Server { get; set; }

        [JsonProperty("childServer"), C3CommandLineOnly, Description("Child server: passed by the player that starts it, never typed.")]
        public bool ChildServer { get; set; }

        [JsonProperty("script"), Description("A .luau file the match server runs with the match; a player passes it to its child server.")]
        public string Script { get; set; } = string.Empty;

        [JsonProperty("scriptArgs"), Description("The match server script's arguments, as key=value&key=value.")]
        public Dictionary<string, string> ScriptArgs { get; set; } = new();

        [JsonProperty("playerHost"), Description("Play a map without the menu, offline or against a server.")]
        public bool PlayerHost { get; set; }

        [JsonProperty("playerPerformanceHost"), Description("Measure player frame times on a map.")]
        public bool PlayerPerformanceHost { get; set; }

        [JsonProperty("mode"), Description("Player host mode: offline, remote or host.")]
        public C3LaunchMode? Mode { get; set; }

        [JsonProperty("localPlayer"), Description("The server belongs to a parent's local match.")]
        public bool LocalPlayer { get; set; }

        [JsonProperty("stepped"), Description("Server: bots only, played in steps by its stdin console.")]
        public bool Stepped { get; set; }

        [JsonProperty("singleThreaded"), Description("Server: every simulation job on the main thread, so a console match replays tick for tick on the same build, seed and machine; bots keep their think workers.")]
        public bool SingleThreaded { get; set; }

        [JsonProperty("botSeed"), C3Range(0, int.MaxValue), Description("What the bots' random numbers start from; 0 draws one a match.")]
        public int BotSeed { get; set; }

        [JsonProperty("botOrderDelayTicks"), C3Range(0, 76), Description("Ticks after its turn's start a bot's orders are admitted, or when its think ends if later; unset keeps the server's default.")]
        public int? BotOrderDelayTicks { get; set; }

        [JsonProperty("standby"), C3CommandLineOnly,
         Description("Child server: boot and load the gameplay data, then take the command line from the first stdin line.")]
        public bool Standby { get; set; }

        [JsonProperty("splashWindow"), C3CommandLineOnly,
         Description("Launcher: the window opens borderless at the splash's size and takes its saved size and frame once the splash closes.")]
        public bool SplashWindow { get; set; }

        [JsonProperty("link"), C3CommandLineOnly,
         Description("Launcher: the c3:// link the player was started with, which joins or watches an online room.")]
        public string Link { get; set; } = string.Empty;

        [JsonProperty("inProcessServer"), Description("Run local matches in this process instead of a child server.")]
        public bool InProcessServer { get; set; }

        [JsonProperty("peers"), Description("Accept peer-to-peer connections and print this process's identity.")]
        public bool Peers { get; set; }

        [JsonProperty("logScroll"), Description("Log every wheel event the interface gets: its delta and which device sent it.")]
        public bool LogScroll { get; set; }

        [JsonProperty("debug"), Description("Answer match control Debug messages; development builds always do.")]
        public bool Debug { get; set; }

        [JsonProperty("speed"), Description("Initial match speed: normal, fast, veryfast, ultrafast or a factor.")]
        public string Speed { get; set; } = string.Empty;

        [JsonProperty("settingsFile"), Description("Settings JSON the player starts with instead of its saved settings; nothing is saved.")]
        public string SettingsFile { get; set; } = string.Empty;

        [JsonProperty("userDatabase"), Description("User database file instead of the per-user one, so several players on one machine keep their profiles apart.")]
        public string UserDatabase { get; set; } = string.Empty;

        [JsonProperty("logUnits"), C3Range(0, 64), Description("Units whose state the player host logs.")]
        public int LogUnits { get; set; }

        [JsonProperty("hangWatchdogSeconds"), C3Range(0, 3600),
         Description("Seconds the main thread may stand still before the session log names what it was updating; 0 turns the watchdog off.")]
        public int HangWatchdogSeconds { get; set; } = C3HangWatchdog.DefaultStallSeconds;

        [JsonProperty("connectAddress"), Description("Server address a remote player host connects to.")]
        public string ConnectAddress { get; set; } = "127.0.0.1";

        [JsonProperty("connectTimeoutSeconds"), C3Range(1, 3600), Description("How long a remote player host tries to connect.")]
        public int ConnectTimeoutSeconds { get; set; } = 60;

        [JsonProperty("netFake"), JsonConverter(typeof(C3KeyedValuesConverter)),
         Description("Simulated network conditions on this process's sends: loss and reorder percent, lag, " +
             "reorder-time and jitter-avg/-max ms, jitter-pct percent, rate bytes per second.")]
        public Dictionary<string, string>? NetFake { get; set; }

        [JsonProperty("fixtureSupply"), C3Range(0, int.MaxValue), Description("Resources granted to every player at launch.")]
        public int? FixtureSupply { get; set; }

        [JsonProperty("output"), Description("Report file of a performance run.")]
        public string Output { get; set; } = string.Empty;

        [JsonProperty("syntheticCrossing"), Description("Performance host: the synthetic crossing map.")]
        public bool SyntheticCrossing { get; set; }

        [JsonProperty("idle"), Description("Performance host: measure an idle match.")]
        public bool Idle { get; set; }

        [JsonProperty("renderPhases"), Description("Performance host: per-phase render timings (with idle).")]
        public bool RenderPhases { get; set; }

        [JsonProperty("cameraPan"), Description("Performance host: pan the camera (with idle).")]
        public bool CameraPan { get; set; }

        [JsonProperty("melee"), Description("Performance host: whole-army melee through the client gateway.")]
        public bool Melee { get; set; }

        [JsonProperty("meleeTarget"), Description("Melee target x,z in world coordinates.")]
        public string MeleeTarget { get; set; } = string.Empty;

        [JsonProperty("matchScenario"), Description("Performance host: continue the -c3-match file on a child server and play fight, economy or siege.")]
        public string MatchScenario { get; set; } = string.Empty;

        [JsonProperty("cameraScript"), Description("Match scenario camera: static, pan, overview or jumps.")]
        public string CameraScript { get; set; } = "static";

        [JsonProperty("cameraFocus"), Description("Match scenario camera: world x,z it looks at instead of the action.")]
        public string CameraFocus { get; set; } = string.Empty;

        [JsonProperty("inputFlows"), Description("Performance host: selection and command flows through the menu.")]
        public bool InputFlows { get; set; }

        [JsonProperty("flows"), Description("Input flows to report, comma separated; empty reports all.")]
        public string Flows { get; set; } = string.Empty;

        [JsonProperty("flowSeconds"), C3Range(1, 600), Description("Seconds each input flow runs.")]
        public int FlowSeconds { get; set; } = 10;

        [JsonProperty("scenario"), C3CommandLineOnly, Description("A .luau scenario to play once the menu opens; a .luau file given alone on the command line is one too.")]
        public string Scenario { get; set; } = string.Empty;

        [JsonProperty("record"), Description("Record a video into this folder, of -c3-replay or of the -c3-scenario film, or of each film of a -c3-scenario folder, from the game's default settings (-c3-settings and -c3-settings-file set others), then quit.")]
        public string Record { get; set; } = string.Empty;

        [JsonProperty("replay"), Description("A replay (.c3match) to watch; with -c3-record, the one recorded.")]
        public string Replay { get; set; } = string.Empty;

        [JsonProperty("recordSize"), Description("Recording: the video's size, WIDTHxHEIGHT, whatever the window's; a scenario film's manifest names its own.")]
        public string RecordSize { get; set; } = "1920x1080";

        [JsonProperty("recordFps"), C3Range(1, 240), Description("Recording: video frames a second; game time advances one frame's worth each frame drawn.")]
        public int RecordFps { get; set; } = 60;

        [JsonProperty("recordFrom"), Description("Recording a replay: game seconds from its start where the video starts.")]
        public double? RecordFrom { get; set; }

        [JsonProperty("recordTo"), Description("Recording a replay: game seconds from its start where the video ends; unset, at the replay's end.")]
        public double? RecordTo { get; set; }

        [JsonProperty("recordPlayer"), C3Range(1, 16), Description("Recording a replay: the slot whose recorded view the video shows; unset, the first with a recorded view.")]
        public int? RecordPlayer { get; set; }

        [JsonProperty("recordSpeed"), Description("Recording a replay: game speed, game seconds a video second.")]
        public double RecordSpeed { get; set; } = 1;

        [JsonProperty("recordInterface"), Description("Recording a replay: the HUD as its player had it drawn in the video.")]
        public bool RecordInterface { get; set; } = true;



        [JsonProperty("recordEncoder"), Description("Recording: ffmpeg output options for the video in place of this machine's GPU encoder, such as -c:v libx264 -crf 16 with a -c3-record-ffmpeg that has it.")]
        public string RecordEncoder { get; set; } = string.Empty;

        [JsonProperty("recordFfmpeg"), Description("Recording: the ffmpeg to encode with in place of the game's own.")]
        public string RecordFfmpeg { get; set; } = string.Empty;

        [JsonProperty("uncapped"), Description("Input flows run without the default frame cap.")]
        public bool Uncapped { get; set; }

        [JsonProperty("playerQuit"), Description("Performance host quits after its report; a host-mode player host once every player joined.")]
        public bool PlayerQuit { get; set; }

        [JsonProperty("serverProcess"), Description("Child server executable for melee; self is this executable, empty in-process.")]
        public string ServerProcess { get; set; } = string.Empty;

        [JsonProperty("renderScalePercent"), C3Range(50, 200), Description("Render scale in 5 percent steps.")]
        public int? RenderScalePercent { get; set; }

        [JsonProperty("frameReport"), Description("Performance host report file.")]
        public string FrameReport { get; set; } = string.Empty;

        [JsonProperty("screenshot"), Description("Match scenario: a PNG of the frame two seconds into the window.")]
        public string Screenshot { get; set; } = string.Empty;

        [JsonProperty("profilerLogFile"), Description("Unity profiler capture file.")]
        public string ProfilerLogFile { get; set; } = string.Empty;

        [JsonProperty("warmupFrames"), C3Range(0, 100000), Description("Frames before sampling.")]
        public int WarmupFrames { get; set; } = 120;

        [JsonProperty("sampleFrames"), C3Range(1, 1000000), Description("Frames sampled.")]
        public int SampleFrames { get; set; } = 600;

        [JsonProperty("profileOwner"), C3Range(1, int.MaxValue), Description("Player slot the performance host plays.")]
        public int ProfileOwner { get; set; } = 3;

        [JsonProperty("measureSeconds"), C3Range(1, 3600), Description("Seconds a melee is measured.")]
        public int MeasureSeconds { get; set; } = 60;

        [JsonProperty("centralProbe"), Description("Coordinator URL a central probe connects to.")]
        public string CentralProbe { get; set; } = string.Empty;

        [JsonProperty("centralNickname"), Description("Central probe nickname.")]
        public string CentralNickname { get; set; } = string.Empty;

        [JsonProperty("centralHost"), Description("Central probe hosts a lobby.")]
        public bool CentralHost { get; set; }

        [JsonProperty("centralSeconds"), C3Range(5, 3600), Description("Central probe run and play time.")]
        public int CentralSeconds { get; set; } = 20;

        [JsonProperty("centralPlay"), Description("Central probe starts and plays a match.")]
        public bool CentralPlay { get; set; }

        [JsonProperty("centralShot"), Description("Central probe screenshot file.")]
        public string CentralShot { get; set; } = string.Empty;

        [JsonProperty("centralStart"), C3Range(0, 12), Description("Players the central probe waits for before Start.")]
        public int CentralStart { get; set; }

        [JsonProperty("centralRejoin"), Description("Central probe rejoins its remembered match.")]
        public bool CentralRejoin { get; set; }

        [JsonProperty("centralAbandon"), Description("Central probe abandons its seat.")]
        public bool CentralAbandon { get; set; }

        [JsonProperty("centralLeave"), C3Range(0, 12), Description("Players the central probe waits for before leaving.")]
        public int CentralLeave { get; set; }

        [JsonProperty("centralHandHost"), C3Range(0, 12), Description("Players the central probe waits for before handing host.")]
        public int CentralHandHost { get; set; }

        [JsonProperty("centralJoinHost"), Description("Host nickname whose lobby the central probe joins.")]
        public string CentralJoinHost { get; set; } = string.Empty;

        [JsonProperty("profileMatch"), Description("Match load benchmark output.")]
        public string ProfileMatch { get; set; } = string.Empty;

        [JsonProperty("profilePlayers"), C3Range(2, 8), Description("Players in the match load benchmark.")]
        public int ProfilePlayers { get; set; } = 2;

        [JsonProperty("buildOutput"), Description("Editor builds: output executable path.")]
        public string BuildOutput { get; set; } = string.Empty;

        [JsonProperty("buildVersion"), Description("Editor builds: the version they carry; empty keeps the project's.")]
        public string BuildVersion { get; set; } = string.Empty;

        [JsonProperty("profile"), Description("Editor: raw profiler capture to report on.")]
        public string Profile { get; set; } = string.Empty;

        [JsonProperty("profileOutput"), Description("Editor: profiler hierarchy report file.")]
        public string ProfileOutput { get; set; } = string.Empty;

        [JsonProperty("profileBattle4"), Description("Battle4 tests capture a tick profile.")]
        public bool ProfileBattle4 { get; set; }

        [JsonProperty("profileServerSystems"), Description("Collect detailed per-system server tick timings; adds tracing overhead.")]
        public bool ProfileServerSystems { get; set; }

        [JsonProperty("serverSystemsReport"), Description("Server: write each system's tick-time percentiles over the whole run to this file when the match ends; implies profileServerSystems.")]
        public string ServerSystemsReport { get; set; } = string.Empty;

        [JsonProperty("profileReplication"), Description("Multiplayer load scenarios capture the replication hierarchy.")]
        public bool ProfileReplication { get; set; }
    }
}
