// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace C3Runtime
{
    // The reader stays off the room and match threads. A live server favors
    // drain when overloaded; a stepped caller can wait for queue space.
    internal sealed class C3ServerConsoleInput
    {
        private const int MaximumLineLength = 256;
        private const int MaximumPendingLines = 32;
        private const int LinesPerUpdate = 8;

        private readonly bool stepped;
        // Null marks a line whose contents were too long to keep.
        private readonly Queue<string?> lines = new(MaximumPendingLines);
        private bool eof;
        private bool stopping;

        public C3ServerConsoleInput(bool stepped = false) => this.stepped = stepped;

        public bool Finished
        {
            get { lock (lines) return eof && lines.Count == 0; }
        }

        public void Read(TextReader input)
        {
            try
            {
                char[] line = new char[MaximumLineLength];
                int length = 0;
                bool overlong = false;
                int value;
                while ((value = input.Read()) >= 0)
                {
                    char character = (char)value;
                    if (character is '\r' or '\n')
                    {
                        if (!Enqueue(line, length, overlong)) return;
                        length = 0;
                        overlong = false;
                    }
                    else if (length < line.Length)
                        line[length++] = character;
                    else
                        overlong = true;
                }

                Enqueue(line, length, overlong);
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException)
            {
                // A closed input is equivalent to EOF.
            }
            finally
            {
                lock (lines) eof = true;
            }
        }

        public void ReadStream(Stream stream)
        {
            using var input = new StreamReader(stream);
            Read(input);
        }

        public void Update(C3ServerConsole console)
        {
            for (int i = 0; i < LinesPerUpdate && !console.Ended && TryTake(console, out string? line); i++)
                console.Handle(line);
            if (!console.Ended) console.Update();
        }

        public void Stop()
        {
            lock (lines)
            {
                stopping = true;
                Monitor.PulseAll(lines);
            }
        }

        private bool Enqueue(char[] line, int length, bool overlong)
        {
            string? command = overlong ? null : new string(line, 0, length).Trim();
            if (command?.Length == 0) return true;
            lock (lines)
            {
                while (stepped && !stopping && lines.Count == MaximumPendingLines)
                    Monitor.Wait(lines);
                if (stopping) return false;

                if (lines.Count == MaximumPendingLines)
                {
                    if (!string.Equals(command, "drain", StringComparison.OrdinalIgnoreCase)) return true;
                    lines.Dequeue();
                }

                lines.Enqueue(command);
                return true;
            }
        }

        private bool TryTake(C3ServerConsole console, out string? line)
        {
            lock (lines)
            {
                if (!lines.TryPeek(out line) || console.Busy && (line == null || !console.Interrupts(line))) return false;
                lines.Dequeue();
                if (stepped) Monitor.Pulse(lines);
                return true;
            }
        }
    }
}
