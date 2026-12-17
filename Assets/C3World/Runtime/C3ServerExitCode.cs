// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

namespace C3World
{
    // Exit codes of the headless host; the parent of a local match turns them
    // into the failure message.
    public static class C3ServerExitCode
    {
        public const int Success = 0;
        public const int Failure = 1;
        public const int InvalidCommandLine = 2;
        public const int GameplayDataNotReady = 3;
        public const int GameDataNotFound = 4;

        public static string Describe(int code) => code switch
        {
            Success => "The server stopped.",
            InvalidCommandLine => "The server rejected its command line.",
            GameplayDataNotReady =>
                "The server could not read the gameplay data from the Cossacks 3 scripts; its log names why.",
            GameDataNotFound =>
                "The server did not find the Cossacks 3 game data.",
            _ => "The server could not start the match. See the log for details."
        };

        // A child that exits after it was ready did start its match: a code
        // other than Success means it crashed or failed mid-match.
        public static string DescribeAfterStart(int code) =>
            code == Success ? Describe(code) : "The match server stopped unexpectedly. See the log for details.";
    }
}
