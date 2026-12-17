// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using C3Runtime;

namespace C3World
{
    // What a child server said while it started: the build it reported
    // (C3ServerControl.Build), the reason it failed with
    // (C3ServerFailure), and its whole output for the failure's details.
    internal sealed class C3ServerStartReport
    {
        // Bounds the details of a child that logs without end and never gets ready.
        private const int KeptLines = 4000;
        private const int ShownCommit = 10;

        private readonly Queue<string> output = new();
        private string? build;
        private string? reason;
        private bool started;

        public void Note(string line, C3ServerControl? message)
        {
            lock (output)
            {
                if (message is C3ServerControl.Build reported) build = reported.Identity;
                else if (message is C3ServerControl.Failure failure) reason = failure.Reason;
                if (started) return;
                if (output.Count == KeptLines) output.Dequeue();
                output.Enqueue(line);
            }
        }

        // The child is ready: what it prints from now on is no start failure.
        public void Started()
        {
            lock (output)
            {
                started = true;
                output.Clear();
            }
        }

        public string Output()
        {
            lock (output)
            {
                return string.Join("\n", output);
            }
        }

        // One plain line: the exit code and the reason the child reported, or
        // the exit code's own meaning without one, which depends on whether
        // the child got ready first. A child of another build than this
        // process's says so first: its command line may differ.
        public string Summary(int exitCode, string clientBuild)
        {
            string? reported;
            string? serverBuild;
            bool wasStarted;
            lock (output)
            {
                reported = reason;
                serverBuild = build;
                wasStarted = started;
            }

            string exited = $"The server exited with code {exitCode}: " + (reported ?? (wasStarted
                ? C3ServerExitCode.DescribeAfterStart(exitCode)
                : C3ServerExitCode.Describe(exitCode)));
            if (serverBuild == null || clientBuild.Length == 0 || serverBuild == clientBuild) return exited;
            string server = serverBuild.Length == 0 ? "an unknown commit" : Short(serverBuild);
            return $"The server executable is another build ({server}, this game {Short(clientBuild)}); " +
                $"rebuild the server. {exited}";
        }

        // A build identity (C3Build.Identity) keeps its kind after the short commit.
        private static string Short(string build)
        {
            int kind = build.IndexOf('/');
            string commit = kind < 0 ? build : build[..kind];
            return (commit.Length > ShownCommit ? commit[..ShownCommit] : commit) + (kind < 0 ? "" : build[kind..]);
        }
    }

    // A child server that exited before it was ready. Message is the
    // summary line; Output everything the child printed until then.
    public sealed class C3ServerStartException : InvalidOperationException
    {
        public C3ServerStartException(string message, string output) : base(message)
        {
            Output = output;
        }

        public string Output { get; }
    }
}
