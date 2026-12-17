// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace C3Runtime
{
    // A child process, started without a shell, through c3proc in c3net
    // (Native/c3net/include/c3proc.h) on every platform and scripting
    // backend: libil2cpp leaves Process.Start unimplemented.
    public sealed class C3ChildProcess : IDisposable
    {
        private const int StandardInput = 0;
        private const int StandardOutput = 1;
        private const int PollMilliseconds = 10;
        private const int WaitMilliseconds = 100;

        // c3proc's error codes, which only the library knows.
        [C3ProcessShared("constants of the loaded c3net")]
        private static readonly (int WouldBlock, int BrokenPipe, int TimedOut) Errors = ReadErrors();

        // A thread blocked in native code is never stopped, and IL2CPP waits
        // for every thread at quit: reads and waits poll, and stop once the
        // player quits (a graphics relaunch left the old window hung).
        [C3ProcessShared("the OS process quitting, which ends every child's waits")]
        private static volatile bool quitting;
        [C3ProcessShared("the one quitting subscription of the OS process")]
        private static int subscribed;

        private readonly IntPtr process;
        // c3proc is not thread-safe per process: reads, waits and kills take
        // turns; stdin, whose pipe nothing else touches, has its own turn.
        private readonly object state = new();
        private readonly object input = new();
        private readonly TaskCompletionSource<int> exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // The process is freed once both the exit wait and Dispose are done.
        private int released;
        private int disposed;
        private bool destroyed;

        private C3ChildProcess(IntPtr process, bool redirect)
        {
            this.process = process;
            Id = C3Proc.c3proc_pid(process);
            ControlHandle = C3Proc.c3proc_control_handle(process);
            if (redirect) Input = new StreamWriter(new InputStream(this), new UTF8Encoding(false));
        }

        // arguments is one command line, quoted as C3CommandLine.Quote does.
        // Redirected: Input is the child's stdin, and BeginOutput hands its
        // stdout and stderr lines to one callback (from another thread);
        // otherwise its standard streams are discarded. Control opens a separate
        // child output pipe, drained by BeginOutput's optional callback.
        public static C3ChildProcess Start(string executable, string arguments, string? workingDirectory, bool redirect, bool control = false)
        {
            var strings = new List<IntPtr>();
            IntPtr started;
            try
            {
                List<string> argv = C3CommandLine.Split(arguments);
                argv.Insert(0, executable);
                var pointers = new IntPtr[argv.Count + 1];
                for (int index = 0; index < argv.Count; index++) pointers[index] = Utf8(argv[index], strings);
                started = C3Proc.c3proc_start(pointers, IntPtr.Zero,
                    string.IsNullOrEmpty(workingDirectory) ? IntPtr.Zero : Utf8(workingDirectory, strings),
                    redirect ? 1 : 0, control ? 1 : 0, out int error);
                if (started == IntPtr.Zero) throw new IOException($"{executable} did not start: {Describe(error)}");
            }
            finally
            {
                foreach (IntPtr allocated in strings) Marshal.FreeHGlobal(allocated);
            }

            if (Interlocked.Exchange(ref subscribed, 1) == 0)
            {
#if UNITY_EDITOR
                UnityEditor.EditorApplication.quitting += () => quitting = true;
#else
                UnityEngine.Application.quitting += () => quitting = true;
#endif
            }
            var child = new C3ChildProcess(started, redirect);
            if (!redirect && !control) child.Wait(null, null);
            return child;
        }

        // Windows: starts a program shown, its command line as written, and
        // lets it go (c3proc_open); for Explorer, which Start's hidden,
        // requoted start shows nothing for.
        public static void Open(string executable, string arguments)
        {
            int error = C3Proc.c3proc_open(executable, arguments);
            if (error != 0) throw new IOException($"{executable} did not start: Windows error {-error}.");
        }

        // Called by a child at startup (c3proc_bind_to_parent).
        public static void BindToParent() => C3Proc.c3proc_bind_to_parent();

        public int Id { get; }

        // The child's inherited control write handle, or -1 without control.
        public long ControlHandle { get; }

        public StreamWriter? Input { get; }

        // The exit code, once the child exited and its output (after
        // BeginOutput) is drained.
        public Task<int> Exited => exited.Task;

        public void BeginOutput(Action<string?> line, Action<string?>? control = null) => Wait(line, control);

        // Does nothing once the child has exited.
        public void Kill()
        {
            lock (state)
                if (!destroyed) C3Proc.c3proc_kill(process);
        }

        // The child and, on POSIX, the process group it leads (BindToParent).
        public void KillTree()
        {
            lock (state)
            {
                if (destroyed) return;
                // Only while it runs: a reaped child's pid may lead another group.
                if (C3Proc.c3proc_wait(process, 0) == Errors.TimedOut) C3Proc.c3proc_kill_group(Id);
                C3Proc.c3proc_kill(process);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) Release();
        }

        // Threads, not pool tasks: they block for the child's whole life.
        private void Wait(Action<string?>? line, Action<string?>? control)
        {
            new Thread(() =>
            {
                try
                {
                    if (line != null) Pump(line, control);
                    while (!quitting && Volatile.Read(ref disposed) == 0)
                    {
                        int result;
                        lock (state) result = C3Proc.c3proc_wait(process, 0);
                        if (result >= 0)
                        {
                            exited.TrySetResult(result);
                            return;
                        }

                        if (result != Errors.TimedOut) throw new IOException(Describe(result));
                        Thread.Sleep(WaitMilliseconds);
                    }
                }
                catch (Exception exception)
                {
                    exited.TrySetException(exception);
                }
                finally
                {
                    Release();
                }
            }) { IsBackground = true }.Start();
        }

        // Every selected output stream is drained before the exit is reported.
        private void Pump(Action<string?> line, Action<string?>? control)
        {
            var streams = ControlHandle < 0
                ? new[] { new Lines(line), new Lines(line) }
                : new[] { new Lines(line), new Lines(line), new Lines(control ?? (_ => { })) };
            byte[] buffer = new byte[8192];
            int remaining = streams.Length;
            while (!quitting && remaining > 0)
            {
                bool read = false;
                for (int index = 0; index < streams.Length; index++)
                {
                    if (streams[index].Ended) continue;
                    int result;
                    lock (state) result = C3Proc.c3proc_read(process, StandardOutput + index, buffer, buffer.Length);
                    if (result > 0)
                    {
                        streams[index].Add(buffer, result);
                        read = true;
                    }
                    else if (result != Errors.WouldBlock)
                    {
                        // The end, or an error that ends the stream as well.
                        streams[index].End();
                        remaining--;
                    }
                }

                if (!read) Thread.Sleep(PollMilliseconds);
            }
        }

        private void Release()
        {
            if (Interlocked.Increment(ref released) != 2) return;
            lock (state)
            lock (input)
            {
                destroyed = true;
                C3Proc.c3proc_destroy(process);
            }
        }

        private static (int, int, int) ReadErrors()
        {
            C3Proc.c3proc_errors(out int wouldBlock, out int brokenPipe, out int timedOut);
            return (wouldBlock, brokenPipe, timedOut);
        }

        private static string Describe(int error) =>
            $"{Marshal.PtrToStringAnsi(C3Proc.c3proc_strerror(error))} ({error})";

        private static IntPtr Utf8(string text, List<IntPtr> strings)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            IntPtr pointer = Marshal.AllocHGlobal(bytes.Length + 1);
            strings.Add(pointer);
            Marshal.Copy(bytes, 0, pointer, bytes.Length);
            Marshal.WriteByte(pointer, bytes.Length, 0);
            return pointer;
        }

        // One output stream's UTF-8, cut into lines without their line ends.
        private sealed class Lines
        {
            private readonly Action<string?> line;
            private readonly Decoder decoder = new UTF8Encoding(false).GetDecoder();
            private readonly StringBuilder pending = new();
            private char[] characters = new char[8192];

            public Lines(Action<string?> line) => this.line = line;

            public bool Ended { get; private set; }

            public void Add(byte[] bytes, int count)
            {
                int needed = decoder.GetCharCount(bytes, 0, count);
                if (needed > characters.Length) characters = new char[needed];
                int decoded = decoder.GetChars(bytes, 0, count, characters, 0);
                for (int index = 0; index < decoded; index++)
                {
                    char next = characters[index];
                    if (next != '\n')
                    {
                        pending.Append(next);
                        continue;
                    }

                    if (pending.Length > 0 && pending[pending.Length - 1] == '\r') pending.Length--;
                    line(pending.ToString());
                    pending.Clear();
                }
            }

            public void End()
            {
                Ended = true;
                if (pending.Length > 0) line(pending.ToString());
                pending.Clear();
                line(null);
            }
        }

        // The child's stdin; closing it closes the pipe.
        private sealed class InputStream : Stream
        {
            private readonly C3ChildProcess child;
            private bool closed;

            public InputStream(C3ChildProcess child) => this.child = child;

            public override bool CanRead => false;
            public override bool CanWrite => true;
            public override bool CanSeek => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            // How long one write waits for room before it checks the pipe is
            // still open; the child that stopped reading is the caller's to kill.
            private const int RoomMilliseconds = 1000;

            // A full pipe is waited out in the kernel (c3proc_write_all): a
            // POSIX pipe holds 16 to 64 KB, so a video frame refills it
            // dozens of times, and neither a spin nor fixed sleeps fit.
            public override void Write(byte[] buffer, int offset, int count)
            {
                while (count > 0)
                {
                    int result;
                    lock (child.input)
                    {
                        if (closed || child.destroyed) throw new IOException("The child's input is closed.");
                        result = C3Proc.c3proc_write_all(child.process, buffer, offset, count, RoomMilliseconds);
                    }

                    if (result > 0)
                    {
                        offset += result;
                        count -= result;
                    }
                    else if (result != Errors.TimedOut)
                    {
                        throw new IOException($"The child's input is closed: {Describe(result)}");
                    }
                }
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                lock (child.input)
                {
                    if (!closed && !child.destroyed) C3Proc.c3proc_close(child.process, StandardInput);
                    closed = true;
                }

                base.Dispose(disposing);
            }
        }

        // Native/c3net/include/c3proc.h.
        internal static class C3Proc
        {
            private const string Library = "c3net";

            [DllImport(Library)]
            internal static extern IntPtr c3proc_start(IntPtr[] argv, IntPtr envp, IntPtr cwd, int redirect, int control, out int error);

            [DllImport(Library)]
            internal static extern long c3proc_control_handle(IntPtr process);

            [DllImport(Library)]
            internal static extern int c3proc_write_fd(long handle, byte[] buffer, int size);

            [DllImport(Library)]
            internal static extern void c3proc_close_fd(long handle);

            [DllImport(Library)]
            internal static extern int c3proc_pid(IntPtr process);

            [DllImport(Library)]
            internal static extern int c3proc_read(IntPtr process, int stream, byte[] buffer, int size);

            internal static int c3proc_write_all(IntPtr process, byte[] buffer, int offset, int count, int timeoutMilliseconds)
            {
                GCHandle pinned = GCHandle.Alloc(buffer, GCHandleType.Pinned);
                try
                {
                    return c3proc_write_all(process, Marshal.UnsafeAddrOfPinnedArrayElement(buffer, offset), count, timeoutMilliseconds);
                }
                finally
                {
                    pinned.Free();
                }
            }

            [DllImport(Library)]
            private static extern int c3proc_write_all(IntPtr process, IntPtr buffer, int size, int timeoutMilliseconds);

            [DllImport(Library)]
            internal static extern int c3proc_close(IntPtr process, int stream);

            [DllImport(Library)]
            internal static extern int c3proc_wait(IntPtr process, int timeoutMilliseconds);

            [DllImport(Library)]
            internal static extern int c3proc_kill(IntPtr process);

            [DllImport(Library)]
            internal static extern void c3proc_destroy(IntPtr process);

            [DllImport(Library)]
            internal static extern IntPtr c3proc_strerror(int error);

            [DllImport(Library)]
            internal static extern void c3proc_errors(out int wouldBlock, out int brokenPipe, out int timedOut);

            [DllImport(Library)]
            internal static extern int c3proc_open([MarshalAs(UnmanagedType.LPUTF8Str)] string program,
                [MarshalAs(UnmanagedType.LPUTF8Str)] string commandLine);

            [DllImport(Library)]
            internal static extern void c3proc_bind_to_parent();

            [DllImport(Library)]
            internal static extern void c3proc_kill_group(int pid);
        }

        // Child side: a pipe its parent handed down by number
        // (C3ServerControl.ReadChildOutputHandle), written as a stream and
        // closed with it.
        internal sealed class Output : Stream
        {
            private long handle;

            public Output(long handle) => this.handle = handle;

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (handle == -1) throw new ObjectDisposedException(nameof(Output));
                byte[] bytes = offset == 0 ? buffer : buffer.AsSpan(offset, count).ToArray();
                int result = C3Proc.c3proc_write_fd(handle, bytes, count);
                if (result < 0) throw new IOException($"A write to the parent's pipe failed: {Describe(result)}");
            }

            public override void Flush()
            {
            }

            protected override void Dispose(bool disposing)
            {
                if (handle != -1) C3Proc.c3proc_close_fd(handle);
                handle = -1;
                base.Dispose(disposing);
            }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }
}
