// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using C3Runtime;
using C3Net;
using Debug = UnityEngine.Debug;
using LogOption = UnityEngine.LogOption;
using LogType = UnityEngine.LogType;

namespace C3World
{
    // How a match's server process is started.
    public sealed class C3ServerProcessOptions
    {
        public const string LoopbackAddress = "127.0.0.1";

        public C3ServerProcessOptions(
            string executable,
            string listenAddress = LoopbackAddress,
            params string[] arguments)
        {
            if (string.IsNullOrWhiteSpace(executable))
            {
                throw new ArgumentException(
                    "The server executable path is empty.",
                    nameof(executable));
            }

            if (!IPAddress.TryParse(listenAddress, out IPAddress address))
            {
                throw new ArgumentException(
                    $"'{listenAddress}' is not an IP address.",
                    nameof(listenAddress));
            }

            Executable = Path.GetFullPath(executable);
            ListenAddress = listenAddress;
            // This process connects to the address the server binds, or to
            // loopback when it binds every interface.
            ConnectAddress = address.Equals(IPAddress.Any) ? LoopbackAddress
                : address.Equals(IPAddress.IPv6Any) ? IPAddress.IPv6Loopback.ToString()
                : listenAddress;
            Arguments = arguments;
        }

        public string Executable { get; }

        // Local play binds loopback only; a player-hosted LAN match would bind
        // a LAN address through the same launch.
        public string ListenAddress { get; }
        public string ConnectAddress { get; }

        // Extra server arguments, such as -c3-debug for measurement.
        public IReadOnlyList<string> Arguments { get; }

        // The archive the server records the match to; null records nothing.
        public string? ReplayPath { get; set; }

        // The port the server listens on; 0 takes any free one.
        public ushort Port { get; set; }

        // Game seconds between the server's autosaves (autosaveSeconds);
        // null leaves them to the server's own config.
        public int? AutosaveSeconds { get; set; }

        // Autosave snapshots retained by the server; 0 keeps every one,
        // null leaves it to the server's own config.
        public int? CheckpointsKept { get; set; }

        // Selected campaign mission difficulty (0..3); null keeps the map's default.
        public int? MissionDifficulty { get; set; }

        // Room password required from external spectators; empty allows anyone.
        [C3Secret]
        public string SpectatorPassword { get; set; } = string.Empty;
    }

    internal sealed class C3ServerProcessStartInfo
    {
        private readonly C3CommandLineBuilder arguments;

        private C3ServerProcessStartInfo(C3ServerProcessOptions options, C3CommandLineBuilder arguments,
            int? localPlayer, bool outlivesParent = false, string? continuedMatch = null)
        {
            Executable = options.Executable;
            OutlivesParent = outlivesParent;
            Local = IPAddress.IsLoopback(IPAddress.Parse(options.ListenAddress));
            ConnectAddress = options.ConnectAddress;
            ReplayPath = continuedMatch ?? options.ReplayPath;
            if (ReplayPath != null) arguments.Add("-c3-match", ReplayPath);
            LocalPlayer = localPlayer;
            this.arguments = arguments.Append(options.Arguments);
        }

        // More arguments for the child, such as the addon folders its parent found.
        public C3ServerProcessStartInfo With(IEnumerable<string> more)
        {
            arguments.Append(more);
            return this;
        }

        public string Executable { get; }
        public string ConnectAddress { get; }
        public string? ReplayPath { get; }

        // The roster index of this process's own player, whose loading
        // progress the process reports to its child; null for a standby
        // child, which has no match yet.
        public int? LocalPlayer { get; }

        // A player-hosted match with other humans: the child plays on for
        // them once its parent is gone, so nothing
        // kills it with the parent.
        public bool OutlivesParent { get; }

        // Bound to loopback: no other machine reaches it, so nobody else
        // plays or watches (Custom Game, Load Game).
        public bool Local { get; }


        // A child started before its match is chosen: it boots and loads the
        // export, and C3ServerProcess.Begin hands it the match.
        public static C3ServerProcessStartInfo ForStandby(C3ServerProcessOptions options, string gameRoot) =>
            new(options, Server(options, gameRoot).Flag("-c3-standby"), localPlayer: null);

        public static C3ServerProcessStartInfo ForSetup(
            C3ServerProcessOptions options,
            string gameRoot,
            C3MatchSetup setup,
            C3JoinCredential credential,
            string name = C3MatchRoster.DefaultPlayerName) =>
            ForSetup(options, gameRoot, setup, C3MatchRoster.Local(setup, credential, name));

        // A LAN room: the finalized roster carries every player's credential.
        public static C3ServerProcessStartInfo ForSetup(
            C3ServerProcessOptions options,
            string gameRoot,
            C3MatchSetup setup,
            C3MatchRoster roster) =>
            new(options, roster.AddArguments(Server(options, gameRoot)
                .Append(setup.ToArguments()), includeSlots: false), HostOf(roster), OthersPlay(roster));

        // A save the child continues, from the checkpoint at a tick or the
        // last saved; the local human takes its saved seat.
        public static C3ServerProcessStartInfo ForContinue(
            C3ServerProcessOptions options,
            string gameRoot,
            string savePath,
            C3JoinCredential credential,
            string name = C3MatchRoster.DefaultPlayerName,
            ulong? tick = null) =>
            new(options, Continue(Server(options, gameRoot), tick, null)
                .AddSecret("-c3-credential", credential.ToArgument())
                .Add("-c3-player-name", name), localPlayer: 0, continuedMatch: savePath);

        // rules: the chosen rules, of which the child takes those a continued
        // match may change (C3MatchRules.Continued); null keeps the checkpoint's.
        private static C3CommandLineBuilder Continue(C3CommandLineBuilder arguments, ulong? tick, C3MatchRules? rules)
        {
            arguments.Flag("-c3-continue");
            if (tick is { } at) arguments.Add("-c3-continue-tick", at.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (rules is { } chosen)
                arguments.Add("-c3-rules", C3MatchArgument.Write(chosen.ContinueMap()));
            return arguments;
        }

        // A save the child continues with a room's or Custom Game's roster:
        // every saved country, each played by the roster's players or a bot.
        public static C3ServerProcessStartInfo ForContinue(
            C3ServerProcessOptions options,
            string gameRoot,
            string savePath,
            C3MatchRoster roster,
            ulong? tick = null,
            C3MatchRules? rules = null) =>
            new(options, roster.AddArguments(Continue(Server(options, gameRoot), tick, rules)),
                HostOf(roster), OthersPlay(roster), continuedMatch: savePath);

        public string CommandLine() => arguments.ToString();

        internal IReadOnlyList<string> Arguments => arguments.Arguments;

        private static int HostOf(C3MatchRoster roster)
        {
            for (int index = 0; index < roster.Players.Count; index++)
            {
                if (roster.Players[index].IsHost) return index;
            }

            return 0;
        }

        private static bool OthersPlay(C3MatchRoster roster)
        {
            int humans = 0;
            foreach (C3MatchPlayer player in roster.Players) humans += player.Kind == C3PlayerKind.Human ? 1 : 0;
            return humans > 1;
        }

        public string LoggedCommandLine() => arguments.ToRedactedString();

        private static C3CommandLineBuilder Server(C3ServerProcessOptions options, string gameRoot)
        {
            C3CommandLineBuilder arguments = new C3CommandLineBuilder()
                .Flag("-batchmode")
                .Flag("-nographics")
                .Add("-logFile", "-")
                .Flag("-c3-child-server")
                .Flag("-c3-local-player")
                .Add("-c3-bind-address", options.ListenAddress)
                .Add("-c3-port", options.Port)
                .Add("-c3-game-root", gameRoot);
            if (options.AutosaveSeconds is { } autosave) arguments.Add("-c3-autosave-seconds", autosave);
            if (options.CheckpointsKept is { } kept) arguments.Add("-c3-checkpoints-kept", kept);
            if (options.MissionDifficulty is { } diff and >= 0) arguments.Add("-c3-mission-difficulty", diff);
            if (options.SpectatorPassword.Length != 0) arguments.AddSecret("-c3-spectator-password", options.SpectatorPassword);
            return arguments;
        }
    }

    // The child server of one local match. Output goes to this process's log.
    // Lifetime contract on every platform: the child quits at the end of its
    // stdin, which this process holds open and the OS closes when this
    // process dies for any reason. A child that OutlivesParent plays on at
    // the end of its stdin while other players do. The child leads its own
    // process group (C3ChildProcess.BindToParent).
    internal sealed class C3ServerProcess : IDisposable
    {
        // A child started with PeersArgument also accepts peer-to-peer
        // connections: it reports its identity before it listens, and its ICE
        // signals travel as control messages (C3ServerControl) both ways, for
        // the parent to carry.
        public const string PeersArgument = "-c3-peers";
        private const string TickLine = "C3 server ticks:";
        private const int KeptOutputLines = 10;
        private static readonly TimeSpan QuitTimeout = TimeSpan.FromSeconds(5);

        private readonly C3ChildProcess process;
        private readonly Queue<string> lastOutput = new();
        private readonly C3ServerStartReport report = new();
        private string clientBuild = string.Empty;
        private string executable = string.Empty;
        private string? startFailure;
        private readonly TaskCompletionSource<ushort> ready = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<string> exited = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private StreamWriter? input;
        // Waits for its command line (Begin), which a stop message is not.
        private bool standby;
        private string prefix = "[C3 server] ";
        private readonly ConcurrentQueue<(string Peer, byte[] Signal)> signals = new();

        private C3ServerProcess(C3ChildProcess process)
        {
            this.process = process;
        }

        public int Id { get; private set; }

        // See C3ServerProcessStartInfo.OutlivesParent.
        public bool OutlivesParent { get; private set; }

        // See C3ServerProcessStartInfo.Local.
        public bool Local { get; private set; }

        // Completes with a failure message once the child has exited.
        public Task<string> Exited => exited.Task;

        // Set before Exited completes: the child got ready, then exited with
        // a code other than Success.
        public bool StoppedUnexpectedly { get; private set; }

        // A child with PeersArgument: its peer-to-peer identity, from before
        // the ready line.
        public string PeerIdentity { get; private set; } = string.Empty;

        // As the server last reported (C3ServerControl.Players), read as one
        // pair; none until it does and once it exited.
        public PlayerCounts Players => players;
        private volatile PlayerCounts players = new(0, 0);

        public sealed class PlayerCounts
        {
            public PlayerCounts(int connected, int mayRejoin)
            {
                Connected = connected;
                MayRejoin = mayRejoin;
            }

            public int Connected { get; }
            public int MayRejoin { get; }
        }

        // This process's ICE servers for a child with PeersArgument: without
        // them it offers only its local addresses, which a player behind
        // another NAT cannot reach.
        public void SendIceServers()
        {
            (string stun, string turn, string users, string passwords) = C3GnsLink.IceServers;
            Send(new C3ServerControl.IceServers(stun, turn, users, passwords));
        }

        // A signal from a peer for the child.
        public void SendSignal(byte[] signal) => Send(new C3ServerControl.Signal(signal));

        public void SendPlayerProgress(int player, long progress) => Send(new C3ServerControl.PlayerProgress(player, progress));

        public void SendPlayerLeft(int player) => Send(new C3ServerControl.PlayerLeft(player));

        public void SendOverlayHold(bool held) => Send(new C3ServerControl.OverlayHold(held));

        public void SendRoom(string coordinator, string room, string summary, string credential, string secret,
            string coordinatorToken, string[] members, string passwordHash = "") =>
            Send(new C3ServerControl.Room(coordinator, room, summary, credential, secret, coordinatorToken, members,
                passwordHash ?? string.Empty));

        private void Send(C3ServerControl message)
        {
            string line = message.Write();
            lock (lastOutput)
            {
                try
                {
                    input?.WriteLine(line);
                    input?.Flush();
                }
                catch (IOException)
                {
                    // The child is gone; Exited reports it.
                }
            }
        }

        // This process's own loading progress, once a second while it grows,
        // until the child is released. The counter is thread-safe and the
        // writer locked, so this runs off the main thread: a hung main thread
        // stops the reports, as it should.
        // A standby child (ForStandby) takes the match it would have been
        // started for; one that outlives this process is started fresh.
        public void Begin(C3ServerProcessStartInfo info)
        {
            if (!CanBegin(info)) throw new ArgumentException("A standby server cannot take this match.", nameof(info));
            Local = info.Local;
            Send(new C3ServerControl.Standby(info.Arguments));
            standby = false;
            if (info.LocalPlayer is { } local) _ = ReportOwnProgressAsync(local);
            Debug.Log($"C3 server process {Id} begins: {info.LoggedCommandLine()}");
        }

        public bool CanBegin(C3ServerProcessStartInfo info) => !info.OutlivesParent && info.Executable == executable;

        // The child's side of Begin: the command line, or null when the
        // parent is gone first. Reads unbuffered and leaves the handle open,
        // so later readers of stdin miss nothing.
        public static IReadOnlyList<string>? ReadStandbyArguments()
        {
            Stream input = Console.OpenStandardInput(1);
            var bytes = new List<byte>();
            for (int next = input.ReadByte(); next != '\n'; next = input.ReadByte())
            {
                if (next < 0) return null;
                bytes.Add((byte)next);
            }

            return StandbyArguments(Encoding.UTF8.GetString(bytes.ToArray()), Environment.GetCommandLineArgs()[0]);
        }

        // The process's arguments, its executable first, as a fresh child has them.
        internal static IReadOnlyList<string> StandbyArguments(string line, string executable) =>
            C3ServerControl.Read(line) is C3ServerControl.Standby standby
                ? new[] { executable }.Concat(standby.Arguments).ToList()
                : throw new InvalidDataException("A standby server's first line is not its command line.");

        // The load of the match its launch loads (C3MatchRuntime sets it);
        // its progress is this process's own.
        internal C3LoadProgress? Load { get; set; }

        private async Task ReportOwnProgressAsync(int player)
        {
            C3LoadProgressReport progress = default;
            var clock = Stopwatch.StartNew();
            while (true)
            {
                await Task.Delay(1000).ConfigureAwait(false);
                lock (lastOutput)
                {
                    if (input == null) return;
                }

                if (Load is { } load && progress.Due(load, clock.Elapsed.TotalSeconds))
                    SendPlayerProgress(player, progress.Reported);
            }
        }

        // The next signal the child has for a peer, by the peer's identity.
        public bool TryTakeSignal(out string peer, out byte[] signal)
        {
            bool taken = signals.TryDequeue(out (string Peer, byte[] Signal) next);
            (peer, signal) = next;
            return taken;
        }

        public static C3ServerProcess Start(C3ServerProcessStartInfo info)
        {
            if (!File.Exists(info.Executable))
            {
                throw new FileNotFoundException(
                    "The server executable was not found.",
                    info.Executable);
            }

            // Main thread only in the editor, which asks git.
            string clientBuild = C3Build.Identity;

            C3ServerProcess server = Attach(info.Executable, info.CommandLine(), clientBuild);
            server.OutlivesParent = info.OutlivesParent;
            server.Local = info.Local;
            server.standby = info.LocalPlayer == null;
            if (info.LocalPlayer is { } local) _ = server.ReportOwnProgressAsync(local);
            Debug.Log(
                $"C3 server process {server.Id} started: " +
                $"{info.Executable} {info.LoggedCommandLine()}");
            return server;
        }

        internal static C3ServerProcess Attach(string executable, string arguments, string clientBuild)
        {
            C3ChildProcess process = C3ChildProcess.Start(executable, arguments,
                Path.GetDirectoryName(executable), redirect: true, control: true);
            C3ServerProcess server = new(process);
            server.Id = process.Id;
            server.executable = executable;
            server.clientBuild = clientBuild;
            server.prefix = $"[C3 server {server.Id}] ";
            server.input = process.Input;
            _ = process.Exited.ContinueWith(server.OnExited, TaskScheduler.Default);
            process.BeginOutput(server.ReceiveLog, server.ReceiveControl);
            try
            {
                server.input!.WriteLine(process.ControlHandle.ToString(CultureInfo.InvariantCulture));
                server.input.Flush();
            }
            catch (IOException)
            {
                // A child that exits before reading still reports its output.
            }
            return server;
        }

        public async ValueTask<ushort> WaitForReadyAsync(
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            using CancellationTokenSource deadline =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeout);
            TaskCompletionSource<bool> stopped = new(
                TaskCreationOptions.RunContinuationsAsynchronously);
            using (deadline.Token.Register(() => stopped.TrySetResult(true)))
            {
                if (await Task.WhenAny(ready.Task, stopped.Task) != ready.Task)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Debug.LogWarning($"C3 server process {Id} timed out:\n{LastOutput()}");
                    throw new C3ServerStartException(
                        $"The server process was not ready within {timeout.TotalSeconds:0} s.", report.Output());
                }
            }

            return await ready.Task;
        }

        // The port the child listens on; 0 until it is ready.
        public ushort Port => ready.Task.IsCompletedSuccessfully ? ready.Task.Result : (ushort)0;

        public string LastOutput()
        {
            lock (lastOutput)
            {
                return string.Join("\n", lastOutput);
            }
        }

        // Closes the child's stdin, the orphan fallback, and returns at once.
        // The match has already sent Shutdown over the game connection; a
        // background task kills the child if it has not exited in time.
        public void Dispose()
        {
            // A child with a roster takes the bare end of its stdin as its
            // host leaving and plays on for it: a host alone waited out the
            // hostless timeout, its match file held open meanwhile.
            if (!standby) Send(new C3ServerControl.Stop());
            if (CloseInput()) _ = ReapAsync();
        }

        // Lets a child that OutlivesParent play on: the end of its stdin
        // tells it the host left. Its output still reaches this log while
        // this process runs.
        public void Release()
        {
            if (CloseInput()) _ = exited.Task.ContinueWith(_ => process.Dispose(), TaskScheduler.Default);
        }

        private bool CloseInput()
        {
            lock (lastOutput)
            {
                if (input == null)
                {
                    return false;
                }

                try
                {
                    input.Close();
                }
                catch (IOException)
                {
                }

                input = null;
                return true;
            }
        }

        private async Task ReapAsync()
        {
            Task timeout = Task.Delay(QuitTimeout);
            if (await Task.WhenAny(exited.Task, timeout).ConfigureAwait(false) != exited.Task)
            {
                Debug.LogWarning(
                    $"C3 server process {Id} did not quit within " +
                    $"{QuitTimeout.TotalSeconds:0} s; killing it.");
                // Its process group too: what it started dies with it.
                process.KillTree();

                await Task.WhenAny(exited.Task, Task.Delay(QuitTimeout)).ConfigureAwait(false);
            }

            process.Dispose();
        }

        private void ReceiveControl(string? line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            C3ServerControl? message;
            try
            {
                message = C3ServerControl.Read(line);
            }
            catch (FormatException exception)
            {
                // The child runs this build, so it never writes one: a child
                // that does cannot be trusted to start.
                Debug.LogError($"C3 server process {Id} sent a malformed control message: {exception.Message}");
                ready.TrySetException(new InvalidDataException(
                    $"The server process sent a malformed control message: {exception.Message}"));
                message = null;
            }

            switch (message)
            {
                case C3ServerControl.PeerSignal signal:
                    signals.Enqueue((signal.Peer, signal.Signal));
                    return;
                case C3ServerControl.PeerIdentity identity:
                    PeerIdentity = identity.Identity;
                    break;
                case C3ServerControl.Players counts:
                    players = new PlayerCounts(counts.Connected, counts.MayRejoin);
                    break;
            }

            report.Note(line, message);

            if (message is C3ServerControl.Listening listening && !ready.Task.IsCompleted)
            {
                report.Started();
                ready.TrySetResult(listening.Port);
            }
        }

        private void ReceiveLog(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            report.Note(line, null);
            // Periodic tick statistics would crowd out the lines that explain a failure.
            if (!line.StartsWith(TickLine, StringComparison.Ordinal))
            {
                lock (lastOutput)
                {
                    if (lastOutput.Count == KeptOutputLines)
                    {
                        lastOutput.Dequeue();
                    }

                    lastOutput.Enqueue(line);
                }
            }

            Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "{0}{1}", prefix, line);
        }

        // A child that exited before it was ready: why, with its whole
        // output until then; null for one that got ready or still runs.
        public C3ServerStartException? StartFailure() =>
            startFailure == null ? null : new C3ServerStartException(startFailure, report.Output());

        private void OnExited(Task<int> exit)
        {
            string message;
            if (exit.IsCompletedSuccessfully)
            {
                message = report.Summary(exit.Result, clientBuild);
                StoppedUnexpectedly = ready.Task.IsCompletedSuccessfully && exit.Result != C3ServerExitCode.Success;
            }
            else
            {
                message = $"The server process exited: {exit.Exception!.InnerException!.Message}";
            }

            // A crashed child never reported its players gone.
            players = new PlayerCounts(0, 0);
            Debug.Log($"C3 server process {Id}: {message}\n{LastOutput()}");
            if (!ready.Task.IsCompleted)
            {
                startFailure = message;
                ready.TrySetException(StartFailure()!);
            }

            exited.TrySetResult(message);
        }
    }
}
