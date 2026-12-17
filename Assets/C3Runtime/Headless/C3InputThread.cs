// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using UnityEngine;

namespace C3Runtime
{
    // A background thread that reads standard input. IL2CPP joins every
    // managed thread when the process exits, background ones included, and
    // a read of a stdin whose writer stays open never returns: the process
    // would hang after its quit. Stop ends the read first.
    internal sealed class C3InputThread
    {
        private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);
        private const int PollMilliseconds = 100;

        private readonly string name;
        private readonly Action<Stream> read;
        private readonly PipeStream? pipe;
        private Thread? thread;
        private volatile bool stopping;
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        private IntPtr handle;
#else
        private readonly int descriptor;
#endif

        public C3InputThread(string name, Action<Stream> read, PipeStream? pipe = null)
        {
            this.name = name;
            this.read = read;
            this.pipe = pipe;
#if !(UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN)
            descriptor = pipe?.SafePipeHandle.DangerousGetHandle().ToInt32() ?? 0;
#endif
        }

        public void Start()
        {
            thread = new Thread(Run) { IsBackground = true, Name = name };
            thread.Start();
        }

        public void Stop()
        {
            if (thread == null) return;
            stopping = true;
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (thread.IsAlive && waited.Elapsed < StopTimeout)
            {
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
                // A read that starts after the cancel blocks again, so cancel until the thread is gone.
                lock (this)
                    if (handle != IntPtr.Zero)
                        C3Platform.ThreadCancelIo(handle);
#endif
                thread.Join(10);
            }

            if (thread.IsAlive) Debug.LogWarning($"C3 {name} still reads standard input; the process may not exit.");
        }

        private void Run()
        {
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            lock (this) handle = C3Platform.ThreadOpen();
#endif
            try
            {
                Stream source = pipe ?? OpenStandardInput();
                using Stream input = source == Stream.Null ? source : new Input(source, this);
                read(input);
            }
            catch (OperationCanceledException) when (stopping)
            {
            }
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
            finally
            {
                lock (this)
                {
                    C3Platform.ThreadClose(handle);
                    handle = IntPtr.Zero;
                }
            }
#endif
        }

        private static Stream OpenStandardInput()
        {
            try
            {
                return Console.OpenStandardInput();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Stream.Null;
            }
        }

        // Standard input that ends its reads once the thread stops.
        private sealed class Input : Stream
        {
            private readonly Stream inner;
            private readonly C3InputThread owner;

            public Input(Stream inner, C3InputThread owner)
            {
                this.inner = inner;
                this.owner = owner;
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (owner.stopping) throw new OperationCanceledException();
#if !(UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN)
                // A POSIX read cannot be cancelled from another thread; it
                // starts only once the input says it returns at once.
                int ready;
                do
                {
                    if (owner.stopping) throw new OperationCanceledException();
                    ready = C3Platform.InputWait(owner.descriptor, PollMilliseconds);
                } while (ready == 0);

                if (ready < 0) return 0;
#endif
                try
                {
                    return inner.Read(buffer, offset, count);
                }
                // A cancelled read: readers take any other IOException for the input's end.
                catch (IOException) when (owner.stopping)
                {
                    throw new OperationCanceledException();
                }
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing) inner.Dispose();
                base.Dispose(disposing);
            }
        }
    }
}
