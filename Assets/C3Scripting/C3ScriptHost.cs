// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using C3Lua;
using UnityEngine;

namespace C3Scripting
{
    // A script host: one Luau state and its sandbox,
    // the engine's functions bound into its globals, and the threads it
    // runs. Every thread is one the host started (a module run, spawn), so
    // a function that waits suspends that thread to C#; the host resumes it
    // in its slice once what it waits for is due: a task's end, or a time
    // on the host's clock. It holds no level's logic.
    internal sealed class C3ScriptHost : IC3LuaHost, IDisposable
    {
        // What one resume of a thread may run before it is stopped.
        private const double ResumeSeconds = 2;

        private readonly C3LuaState lua;
        private readonly string kind;
        private readonly Func<double> clock;
        private readonly List<Func<IntPtr, int>> functions = new();
        // Each object kind's metatable reference and number (c3luau_pushobject).
        private readonly Dictionary<string, (int Metatable, int Number)> kinds = new(StringComparer.Ordinal);
        // What releases an object of each kind number once the collector freed it.
        private readonly List<Action<long>?> releases = new();
        private readonly HostObject[] collected = new HostObject[64];
        private readonly Dictionary<string, int> rows = new(StringComparer.Ordinal);
        private readonly List<ScriptThread> threads = new();
        private readonly Dictionary<IntPtr, ScriptThread> byState = new();
        private GCHandle handle;
        private bool disposed;

        private C3ScriptHost(C3LuaState lua, string kind, Func<double> clock)
        {
            this.lua = lua;
            this.kind = kind;
            this.clock = clock;
        }

        // Where a level binds its functions (the generated Bind methods): a
        // function under a global's path, a method of an object kind, an
        // enum's members by name.
        internal sealed class Binder
        {
            internal readonly List<(string Path, Func<IntPtr, int> Call)> Functions = new();
            internal readonly List<(string Kind, string Name, Func<IntPtr, int> Call)> Methods = new();
            internal readonly List<(string Path, Type Enum)> Enums = new();

            public void Function(string path, Func<IntPtr, int> call) => Functions.Add((path, call));
            public void Method(string kind, string name, Func<IntPtr, int> call) => Methods.Add((kind, name, call));
            public void Enum(string path, Type type) => Enums.Add((path, type));
        }

        // A host whose package is @pkg, with the game's lib and host and
        // the given libraries; clock is the level's (wall-clock, match time).
        public static C3ScriptHost Create(string kind, string package, long memoryBytes, Func<double> clock, Action<Binder> bind,
            params (string Alias, string Folder)[] libraries)
        {
            var host = new C3ScriptHost(new C3LuaState(memoryBytes), kind, clock);
            try
            {
                var binder = new Binder();
                host.Own(binder);
                bind(binder);
                host.Load(package, binder, libraries);
            }
            catch
            {
                host.Dispose();
                throw;
            }
            return host;
        }

        private void Load(string package, Binder binder, (string Alias, string Folder)[] libraries)
        {
            handle = GCHandle.Alloc(this);
            IntPtr stack = lua.Stack;
            // Each global's tree of tables, built before the sandbox freezes them.
            var tree = new SortedDictionary<string, object>(StringComparer.Ordinal);
            foreach ((string path, Func<IntPtr, int> call) in binder.Functions) Place(tree, path, call);
            foreach ((string path, Type type) in binder.Enums) Place(tree, path, type);
            // A group is a module the scripts require (@engine/app); a lone
            // function (print) stays a global.
            foreach ((string name, object entry) in tree)
            {
                Push(stack, entry);
                if (entry is SortedDictionary<string, object>) lua.Serve("engine", name, C3Luau.Reference(stack, -1));
                else C3Luau.SetGlobal(stack, C3Luau.Key(name));
                C3Luau.SetTop(stack, 0);
            }

            // One metatable per object kind, its methods shared by every object.
            foreach (IGrouping<string, (string Kind, string Name, Func<IntPtr, int> Call)> group in binder.Methods.GroupBy(method => method.Kind))
            {
                C3Luau.CreateTable(stack, 0, 1);
                C3Luau.CreateTable(stack, 0, 8);
                foreach ((_, string name, Func<IntPtr, int> call) in group)
                {
                    PushFunction(stack, call);
                    C3Luau.SetField(stack, -2, C3Luau.Key(name));
                }
                C3Luau.SetField(stack, -2, C3Luau.Key("__index"));
                // typeof(object) names its kind.
                C3Luau.Push(stack, group.Key);
                C3Luau.SetField(stack, -2, C3Luau.Key("__type"));
                kinds[group.Key] = (C3Luau.Reference(stack, -1), releases.Count);
                releases.Add(null);
                C3Luau.SetTop(stack, -2);
            }

            string root = C3Runtime.C3GameInstallation.Builtin;
            lua.Sandbox(package, Label(package), null,
                libraries.Prepend(("engine", Path.Combine(root, "engine")))
                    .Prepend(("host", Path.Combine(root, "host")))
                    .Prepend(("lib", Path.Combine(root, "lib"))).ToArray());
            // The row sets' accessors (host/gen/rows.g.luau), each a metatable a
            // row set answered takes.
            stack = lua.Stack;
            lua.Load(kind + "/rows", "return require \"@host/gen/rows.g\"");
            lua.Call(0, ResumeSeconds);
            C3Luau.PushNil(stack);
            while (C3Luau.Next(stack, 1) != 0)
            {
                if (C3Luau.Type(stack, -1) == C3Luau.Table && C3Luau.Text(stack, -2) is { } name) rows[name] = C3Luau.Reference(stack, -1);
                C3Luau.SetTop(stack, -2);
            }
            C3Luau.SetTop(stack, 0);
        }

        private static string Label(string package) => Path.GetFileName(package.TrimEnd('/', '\\'));

        // Points @pkg at the folder of the script that runs in a host made before it.
        public void Repackage(string package) => lua.Repackage(package, Label(package));

        // The caller must end this registration before disposing the host.
        public CancellationTokenRegistration CancelWith(CancellationToken token) =>
            token.Register(static state => ((C3LuaState)state!).Cancel(true), lua);

        // Collects what the scripts no longer hold: in full, or only past
        // three quarters of the cap. Between calls only.
        public void Collect(bool full)
        {
            if (full) lua.Collect();
            else lua.Reclaim();
        }

        // Calls the function a script handed over now (a reference a
        // registry took), on the calling thread and outside the slice: push
        // pushes its arguments and answers their count, read reads what it
        // returned at the top. It may run limitSeconds and cannot wait.
        public void Call(int function, Func<IntPtr, int> push, double limitSeconds, Action<IntPtr> read) =>
            Calling(limitSeconds, state =>
            {
                C3Luau.PushReference(state, function);
                Finish(state, C3Luau.Resume(state, push(state), limitSeconds), limitSeconds);
                read(state);
            });

        // Requires an addon's entry module now, as a call from C# runs: it
        // may register, and cannot wait or start a thread.
        public void Enter(string module, double limitSeconds) =>
            Calling(limitSeconds, state =>
            {
                C3Luau.GetGlobal(state, C3Luau.Key("require"));
                C3Luau.Push(state, module);
                Finish(state, C3Luau.Resume(state, 1, limitSeconds), limitSeconds);
            });

        // Requires module now and returns a registry reference to its result.
        public int RequireModule(string module, double limitSeconds)
        {
            int reference = 0;
            Calling(limitSeconds, state =>
            {
                C3Luau.GetGlobal(state, C3Luau.Key("require"));
                C3Luau.Push(state, module);
                Finish(state, C3Luau.Resume(state, 1, limitSeconds), limitSeconds);
                if (C3Luau.GetTop(state) < 1) throw new C3LuaException($"{module} returned no value.");
                reference = C3Luau.Reference(state, -1);
            });
            return reference;
        }

        // Compiles a Luau source chunk for host-internal execution (never exposed
        // to scripts) and returns a registry reference to the compiled function.
        public int CompileChunk(string name, string source)
        {
            if (disposed) throw new C3LuaException(Stopped);
            IntPtr stack = lua.Stack;
            byte[] chunk = System.Text.Encoding.UTF8.GetBytes("=" + name + "\0");
            byte[] bytes = System.Text.Encoding.UTF8.GetBytes(source);
            int status = C3Luau.Load(stack, chunk, bytes, bytes.Length);
            if (status != 0)
            {
                string why = C3Luau.Text(stack, -1) ?? "failed to compile chunk";
                C3Luau.SetTop(stack, 0);
                throw new C3LuaException($"{name}: {why}");
            }
            int reference = C3Luau.Reference(stack, -1);
            C3Luau.SetTop(stack, 0);
            return reference;
        }

        public void Release(int reference)
        {
            if (!disposed && reference != 0) C3Luau.Release(lua.Stack, reference);
        }

        // Hands read the runtime's own stack between calls, emptied after.
        public void Read(Action<IntPtr> read)
        {
            if (disposed) throw new C3LuaException(Stopped);
            IntPtr stack = lua.Stack;
            try
            {
                read(stack);
            }
            finally
            {
                C3Luau.SetTop(stack, 0);
            }
        }

        private void Calling(double limitSeconds, Action<IntPtr> run)
        {
            if (disposed) throw new C3LuaException(Stopped);
            IntPtr stack = lua.Stack;
            IntPtr state = C3Luau.NewThread(stack);
            int reference = C3Luau.Reference(stack, -1);
            C3Luau.SetTop(stack, -2);
            calls++;
            try
            {
                C3Luau.Limit(state, limitSeconds);
                C3Luau.LimitSteps(state, 0);
                run(state);
            }
            finally
            {
                calls--;
                C3Luau.SetTop(state, 0);
                C3Luau.Release(stack, reference);
            }
        }

        private static void Finish(IntPtr state, int status, double limitSeconds)
        {
            while (status == C3Luau.Sliced) status = C3Luau.Resume(state, 0, limitSeconds);
            if (status == C3Luau.Done) return;
            throw new C3LuaException(status switch
            {
                C3Luau.Over => "the script ran past its time budget",
                C3Luau.Yielded => "the script waits where it cannot",
                _ => (C3Luau.Text(state, -1) ?? "error") + "\n" + C3Luau.Trace(state).TrimEnd()
            });
        }

        private static void Place(SortedDictionary<string, object> tree, string path, object value)
        {
            string[] parts = path.Split('.');
            SortedDictionary<string, object> at = tree;
            for (int index = 0; index < parts.Length - 1; index++)
            {
                if (!at.TryGetValue(parts[index], out object? next))
                    at[parts[index]] = next = new SortedDictionary<string, object>(StringComparer.Ordinal);
                at = next as SortedDictionary<string, object> ?? throw new InvalidOperationException($"{path}: its group is a function.");
            }
            if (!at.TryAdd(parts[^1], value)) throw new InvalidOperationException($"{path} is bound twice.");
        }

        private void Push(IntPtr stack, object entry)
        {
            switch (entry)
            {
                case Func<IntPtr, int> call:
                    PushFunction(stack, call);
                    return;
                case Type type:
                    C3Luau.CreateTable(stack, 0, 16);
                    foreach (string name in System.Enum.GetNames(type))
                    {
                        C3Luau.PushNumber(stack, Convert.ToInt64(System.Enum.Parse(type, name)));
                        C3Luau.SetField(stack, -2, C3Luau.Key(name));
                    }
                    C3Luau.SetReadOnly(stack, -1, 1);
                    return;
                case SortedDictionary<string, object> group:
                    C3Luau.CreateTable(stack, 0, group.Count);
                    foreach ((string name, object inner) in group)
                    {
                        if (name == Callable) continue;
                        Push(stack, inner);
                        C3Luau.SetField(stack, -2, C3Luau.Key(name));
                    }
                    // A group with __call is called as a function (test("name", fn)).
                    if (group.TryGetValue(Callable, out object? called))
                    {
                        C3Luau.CreateTable(stack, 0, 1);
                        Push(stack, called);
                        C3Luau.SetField(stack, -2, C3Luau.Key(Callable));
                        C3Luau.SetMetatable(stack, -2);
                    }
                    C3Luau.SetReadOnly(stack, -1, 1);
                    return;
            }
        }

        // The function a group is called as; its bindings read their arguments from 2, after the group.
        internal const string Callable = "__call";

        private void PushFunction(IntPtr stack, Func<IntPtr, int> call)
        {
            C3Luau.PushHost(stack, handle, functions.Count);
            functions.Add(call);
        }

        // What every host has: task.wait, task.spawn and the global print.
        private void Own(Binder binder)
        {
            binder.Function("task.wait", stack =>
            {
                ScriptThread thread = Current(stack, "task.wait");
                double seconds = C3Luau.Type(stack, 1) == C3Luau.Number ? Math.Max(0, C3Luau.ToNumber(stack, 1)) : 0;
                thread.WakeAt = clock() + seconds;
                return C3Luau.HostYield;
            });
            binder.Function("task.spawn", stack =>
            {
                if (C3Luau.Type(stack, 1) != C3Luau.Function) throw new C3LuaException("task.spawn takes a function.");
                // A thread a generator or an entry started would outlive its call and run in the match that takes the runtime on.
                if (calls > 0) throw new C3LuaException("task.spawn: a generator or an addon's entry starts no thread.");
                int count = C3Luau.GetTop(stack);
                var values = new int[count];
                for (int index = 0; index < count; index++) values[index] = C3Luau.Reference(stack, index + 1);
                bool trusted = byState.TryGetValue(stack, out ScriptThread? spawner) && spawner.Trusted;
                Start("task.spawn", trusted, state =>
                {
                    foreach (int value in values)
                    {
                        C3Luau.PushReference(state, value);
                        C3Luau.Release(state, value);
                    }
                    return count - 1;
                }, null, null);
                return 0;
            });
            // No stack trace: a development player's would allocate on every line.
            binder.Function("print", stack =>
            {
                var text = new System.Text.StringBuilder();
                for (int index = 1; index <= C3Luau.GetTop(stack); index++)
                {
                    if (index > 1) text.Append(' ');
                    text.Append(C3Luau.Type(stack, index) switch
                    {
                        C3Luau.Nil => "nil",
                        C3Luau.Boolean => C3Luau.ToBoolean(stack, index) != 0 ? "true" : "false",
                        C3Luau.Number => C3Luau.ToNumber(stack, index).ToString(System.Globalization.CultureInfo.InvariantCulture),
                        C3Luau.String => C3Luau.Text(stack, index),
                        _ => "<value>"
                    });
                }
                Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null, "A {0} script: {1}", kind, text);
                return 0;
            });
        }

        // A thread the host started: what it waits for, and what its end is told to.
        private sealed class ScriptThread
        {
            public IntPtr State;
            public int Reference;
            public string Name = string.Empty;
            // Pushes what the first resume starts with: a function and its
            // arguments, whose count it answers.
            public Func<IntPtr, int>? Begin;
            public ScriptWait? Waiting;
            public double? WakeAt;
            public Action<IntPtr, int>? Finished;
            public Action<string>? Failed;
            public bool Ended;
            // Whether the launch's script or a line typed to the runtime runs
            // it, or a thread one of them spawned: what may reach the files
            // and the process (Trusted). A generator's call never is.
            public bool Trusted;
        }

        private sealed class ScriptWait
        {
            public readonly Task Task;
            public readonly Func<IntPtr, Task, int> Answer;
            public readonly CancellationTokenSource? Cancellation;

            public ScriptWait(Task task, Func<IntPtr, Task, int> answer, CancellationTokenSource? cancellation)
            {
                Task = task;
                Answer = answer;
                Cancellation = cancellation;
            }
        }

        // Starts name as a thread at the next slice: begin pushes the
        // function and its arguments and answers their count; finished
        // reads what it returned, failed hears why it failed.
        public void Start(string name, bool trusted, Func<IntPtr, int> begin, Action<IntPtr, int>? finished, Action<string>? failed)
        {
            if (disposed)
            {
                failed?.Invoke(Stopped);
                return;
            }
            IntPtr stack = lua.Stack;
            IntPtr state = C3Luau.NewThread(stack);
            var thread = new ScriptThread
            {
                State = state, Reference = C3Luau.Reference(stack, -1), Name = name, Begin = begin, Finished = finished,
                Failed = failed, WakeAt = double.NegativeInfinity, Trusted = trusted
            };
            C3Luau.SetTop(stack, -2);
            threads.Add(thread);
            byState[state] = thread;
        }

        // Starts module(argument) as a thread at the next slice, the module
        // as a script requires it; it loads now, and a module that cannot
        // load fails at once.
        public void Run(string module, Action<IntPtr> argument, Action<IntPtr, int>? finished, Action<string>? failed)
        {
            if (disposed)
            {
                failed?.Invoke(Stopped);
                return;
            }
            IntPtr stack = lua.Stack;
            IntPtr state = C3Luau.NewThread(stack);
            int reference = C3Luau.Reference(stack, -1);
            C3Luau.SetTop(stack, -2);
            C3Luau.GetGlobal(state, C3Luau.Key("require"));
            C3Luau.Push(state, module);
            C3Luau.Limit(state, ResumeSeconds);
            C3Luau.LimitSteps(state, 0);
            int status = C3Luau.Resume(state, 1, ResumeSeconds);
            string? why = status != C3Luau.Done ? C3Luau.Text(state, -1) ?? "it did not load"
                : C3Luau.GetTop(state) != 1 || C3Luau.Type(state, 1) != C3Luau.Function ? "it returns no function" : null;
            if (why != null)
            {
                C3Luau.Release(stack, reference);
                Debug.LogError($"A {kind} script failed: {module}: {why}");
                failed?.Invoke($"{module}: {why}");
                return;
            }

            try
            {
                argument(state);
            }
            catch (Exception exception)
            {
                C3Luau.Release(stack, reference);
                Debug.LogError($"A {kind} script's run of {module} took no argument: {exception.Message}");
                failed?.Invoke($"{module}: its argument did not cross: {exception.Message}");
                return;
            }

            var thread = new ScriptThread
            {
                State = state, Reference = reference, Name = module, Begin = begun => C3Luau.GetTop(begun) - 1,
                Finished = finished, Failed = failed, WakeAt = double.NegativeInfinity, Trusted = true
            };
            threads.Add(thread);
            byState[state] = thread;
        }

        // Requires module now, as a script requires it; a module that
        // cannot load raises.
        public void Require(string module)
        {
            IntPtr stack = lua.Stack;
            IntPtr state = C3Luau.NewThread(stack);
            int reference = C3Luau.Reference(stack, -1);
            C3Luau.SetTop(stack, -2);
            try
            {
                C3Luau.GetGlobal(state, C3Luau.Key("require"));
                C3Luau.Push(state, module);
                C3Luau.Limit(state, ResumeSeconds);
                C3Luau.LimitSteps(state, 0);
                if (C3Luau.Resume(state, 1, ResumeSeconds) != C3Luau.Done)
                    throw new C3LuaException($"{module}: {C3Luau.Text(state, -1) ?? "it did not load"}");
            }
            finally
            {
                C3Luau.Release(stack, reference);
            }
        }

        // Runs a line typed to the runtime (exec) in a
        // thread of its own, from the next slice: a script file under
        // scripts (a path ending .luau), a module by name (@alias/path), or
        // else code: an expression's values, or a block's return. A file or
        // module that returns a function has it called. answer hears what
        // came back as text, fail why it did not load or failed; either may
        // come slices later, once the line waited.
        public void Execute(string name, string line, string scripts, Action<string> answer, Action<string> fail)
        {
            if (disposed)
            {
                fail(Stopped);
                return;
            }
            string text = line.Trim();
            bool word = text.Length > 0 && !text.Any(char.IsWhiteSpace);
            bool named = word && text.EndsWith(".luau", StringComparison.OrdinalIgnoreCase);
            string? file = named ? C3Runtime.C3FileResolver.Resolve(scripts, text) : null;
            if (named && file == null)
            {
                fail($"{text} is outside the scripts folder {scripts}.");
                return;
            }
            if (file != null && !File.Exists(file))
            {
                fail($"No script {text} in {scripts}.");
                return;
            }
            Mount(Path.GetDirectoryName(file) ?? scripts, scripts);

            IntPtr stack = lua.Stack;
            IntPtr state = C3Luau.NewThread(stack);
            int reference = C3Luau.Reference(stack, -1);
            C3Luau.SetTop(stack, -2);
            byte[] chunk = System.Text.Encoding.UTF8.GetBytes("=" + name + "\0");
            int Compile(string code)
            {
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(code);
                return C3Luau.Load(state, chunk, bytes, bytes.Length);
            }

            const string Called = "local value = ... if type(value) == 'function' then return value() end return value";
            int failed;
            if (file != null)
            {
                failed = Compile("return (function(load) " + Called.Replace("...", "load()") + " end)(...)");
                if (failed == 0)
                    failed = C3Luau.LoadFile(state, System.Text.Encoding.UTF8.GetBytes("=" + Path.ChangeExtension(text, null) + "\0"), file);
            }
            else if (word && System.Text.RegularExpressions.Regex.IsMatch(text, @"^@[\w\-]+/[\w\-./]+$"))
                failed = Compile($"{Called.Replace("...", $"require(\"{text}\")")}");
            else if ((failed = Compile("return " + text)) != 0)
            {
                C3Luau.SetTop(state, 0);
                failed = Compile(text);
            }
            if (failed != 0)
            {
                string why = C3Luau.Text(state, -1) ?? "the line did not load";
                C3Luau.Release(stack, reference);
                fail(why);
                return;
            }

            var thread = new ScriptThread
            {
                State = state, Reference = reference, Name = name, Begin = begun => C3Luau.GetTop(begun) - 1,
                WakeAt = double.NegativeInfinity, Trusted = true,
                Finished = (values, count) =>
                {
                    var shown = new System.Text.StringBuilder();
                    for (int index = 1; index <= count; index++)
                    {
                        if (index > 1) shown.Append(", ");
                        Show(shown, values, index, 1);
                    }
                    answer(shown.ToString());
                },
                Failed = fail
            };
            threads.Add(thread);
            byState[state] = thread;
        }

        // Mounts the aliases of the .luaurc nearest folder, up to scripts,
        // as the checker resolves them: only ones within the scripts folder,
        // so a script reaches no file outside it; engine stays the runtime's.
        private void Mount(string folder, string scripts)
        {
            string top = Path.GetFullPath(scripts);
            for (string? at = Path.GetFullPath(folder); at != null; at = Path.GetDirectoryName(at))
            {
                string config = Path.Combine(at, ".luaurc");
                if (File.Exists(config))
                {
                    var aliases = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(config))["aliases"] as Newtonsoft.Json.Linq.JObject;
                    foreach ((string alias, Newtonsoft.Json.Linq.JToken? target) in aliases ?? new Newtonsoft.Json.Linq.JObject())
                        if (alias != "engine" && target?.Type == Newtonsoft.Json.Linq.JTokenType.String &&
                            C3Runtime.C3FileResolver.Inside(new[] { top }, Path.Combine(at, C3Runtime.C3FileResolver.Normalise((string)target!))) is { } aliased)
                            lua.Mount(alias, aliased);
                    return;
                }
                if (string.Equals(at, top, StringComparison.OrdinalIgnoreCase)) return;
            }
        }

        // A value as print shows it; a table with its entries, a level deep.
        private static void Show(System.Text.StringBuilder text, IntPtr stack, int index, int depth)
        {
            switch (C3Luau.Type(stack, index))
            {
                case C3Luau.Nil:
                    text.Append("nil");
                    return;
                case C3Luau.Boolean:
                    text.Append(C3Luau.ToBoolean(stack, index) != 0 ? "true" : "false");
                    return;
                case C3Luau.Number:
                    text.Append(C3Luau.ToNumber(stack, index).ToString(System.Globalization.CultureInfo.InvariantCulture));
                    return;
                case C3Luau.String:
                    text.Append(C3Luau.Text(stack, index));
                    return;
                case C3Luau.Table when depth > 0:
                {
                    int table = index < 0 ? C3Luau.GetTop(stack) + 1 + index : index;
                    C3Luau.CheckStack(stack, 4);
                    text.Append('{');
                    int shown = 0;
                    C3Luau.PushNil(stack);
                    while (C3Luau.Next(stack, table) != 0)
                    {
                        if (shown++ > 0) text.Append(", ");
                        if (shown > 16)
                        {
                            text.Append("...");
                            C3Luau.SetTop(stack, -3);
                            break;
                        }
                        Show(text, stack, -2, 0);
                        text.Append(" = ");
                        Show(text, stack, -1, depth - 1);
                        C3Luau.SetTop(stack, -2);
                    }
                    text.Append('}');
                    return;
                }
                default:
                    text.Append(C3Luau.ToVector(stack, index) is { } vector
                        ? FormattableString.Invariant($"vector({vector.x}, {vector.y}, {vector.z})")
                        : C3Luau.Type(stack, index) == C3Luau.Table ? "{...}" : "<value>");
                    return;
            }
        }

        // A function that waits for task: suspends the calling thread, and
        // answer pushes what resumes it once the task ended well.
#if UNITY_EDITOR
        public int Await<T>(IntPtr stack, Task<T> task, Action<IntPtr, T> answer, string call)
        {
            ScriptThread thread = Current(stack, call);
            thread.Waiting = new ScriptWait(task, ReadAnswer(answer), null);
            return C3Luau.HostYield;
        }
#endif

        public int Await<T>(IntPtr stack, Func<CancellationToken, Task<T>> start, Action<IntPtr, T> answer, string call) =>
            Await(stack, start, ReadAnswer(answer), call);

        public int Await(IntPtr stack, Func<CancellationToken, Task> start, string call) =>
            Await(stack, start, (_, _) => 0, call);

        private int Await(IntPtr stack, Func<CancellationToken, Task> start, Func<IntPtr, Task, int> answer, string call)
        {
            ScriptThread thread = Current(stack, call);
            var cancellation = new CancellationTokenSource();
            try
            {
                thread.Waiting = new ScriptWait(start(cancellation.Token), answer, cancellation);
            }
            catch
            {
                cancellation.Dispose();
                throw;
            }
            return C3Luau.HostYield;
        }

        private static Func<IntPtr, Task, int> ReadAnswer<T>(Action<IntPtr, T> answer) => (state, done) =>
        {
            answer(state, ((Task<T>)done).Result);
            return 1;
        };

        private ScriptThread Current(IntPtr stack, string call) =>
            byState.TryGetValue(stack, out ScriptThread? thread)
                ? C3Luau.IsYieldable(stack) != 0
                    ? thread
                    : throw new C3LuaException($"{call} waits: it cannot inside a callback of native code (a metamethod, gsub).")
                : throw new C3LuaException($"{call} waits: call it in a thread the host started, not while a module loads or in a coroutine of the script's.");

#if UNITY_EDITOR
        // A handwritten binding can check before it starts a task of its own.
        public void CanWait(IntPtr stack, string call) => Current(stack, call);
#endif

        // The host's slice, once a frame: every thread whose wait is over
        // resumes, once; then what the scripts dropped is released.
        public void Tick()
        {
            if (disposed) return;
            double now = clock();
            foreach (ScriptThread thread in threads.ToArray())
            {
                if (disposed) return;
                if (thread.Ended) continue;
                try
                {
                    Turn(thread, now);
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception);
                    if (!disposed && byState.ContainsKey(thread.State)) Fail(thread, "the engine failed it: " + exception.Message);
                }
            }
            ReleaseCollected();
        }

        // One thread's turn in a slice: it resumes if its wait is over.
        private void Turn(ScriptThread thread, double now)
        {
            if (thread.Waiting is { Task: { IsCompleted: true } task } wait)
            {
                thread.Waiting = null;
                wait.Cancellation?.Dispose();
                if (task.IsFaulted || task.IsCanceled)
                {
                    string error = task.Exception?.GetBaseException().Message ?? "the call was cancelled";
                    C3Luau.Push(thread.State, error);
                    Resume(thread, 0, true);
                }
                else
                {
                    int count;
                    try
                    {
                        count = wait.Answer(thread.State, task);
                    }
                    catch (Exception exception)
                    {
                        C3Luau.SetTop(thread.State, 0);
                        C3Luau.Push(thread.State, exception.Message);
                        Resume(thread, 0, true);
                        return;
                    }
                    Resume(thread, count, false);
                }
            }
            else if (thread.WakeAt is { } at && at <= now)
            {
                thread.WakeAt = null;
                int count = 0;
                if (thread.Begin is { } begin)
                {
                    thread.Begin = null;
                    count = begin(thread.State);
                }
                Resume(thread, count, false);
            }
        }

        private void Resume(ScriptThread thread, int arguments, bool error)
        {
            C3Luau.Limit(thread.State, ResumeSeconds);
            C3Luau.LimitSteps(thread.State, 0);
            int status = error ? C3Luau.ResumeError(thread.State, ResumeSeconds) : C3Luau.Resume(thread.State, arguments, ResumeSeconds);
            if (disposed) return;
            switch (status)
            {
                case C3Luau.Done:
                {
                    Action<IntPtr, int>? finished = thread.Finished;
                    thread.Finished = null;
                    try
                    {
                        finished?.Invoke(thread.State, C3Luau.GetTop(thread.State));
                    }
                    catch (Exception exception)
                    {
                        Fail(thread, exception.Message);
                        return;
                    }
                    End(thread);
                    return;
                }
                case C3Luau.Yielded:
                    // A plain coroutine.yield at the thread's top: it goes on next slice.
                    if (thread.Waiting == null && thread.WakeAt == null) thread.WakeAt = clock();
                    return;
                case C3Luau.Sliced:
                case C3Luau.Over:
                    Fail(thread, "the script ran past its time budget");
                    return;
                default:
                    Fail(thread, (C3Luau.Text(thread.State, -1) ?? "error") + "\n" + C3Luau.Trace(thread.State).TrimEnd());
                    return;
            }
        }

        private void Fail(ScriptThread thread, string message)
        {
            Debug.LogError($"A {kind} script failed in {thread.Name}: {message}");
            Action<string>? failed = thread.Failed;
            End(thread);
            failed?.Invoke(message);
        }

        private void End(ScriptThread thread)
        {
            if (!threads.Remove(thread)) return;
            byState.Remove(thread.State);
            ReleaseThread(thread);
            CancelWait(thread);
        }

        private ScriptThread[] EndThreads()
        {
            ScriptThread[] ending = threads.ToArray();
            threads.Clear();
            byState.Clear();
            // Cancel can run callbacks inline, including code that ticks the host.
            foreach (ScriptThread thread in ending) ReleaseThread(thread);
            foreach (ScriptThread thread in ending) CancelWait(thread);
            return ending;
        }

        private void ReleaseThread(ScriptThread thread)
        {
            thread.Ended = true;
            if (!disposed) C3Luau.Release(lua.Stack, thread.Reference);
        }

        private static void CancelWait(ScriptThread thread)
        {
            if (thread.Waiting is not { } wait) return;
            thread.Waiting = null;
            CancellationTokenSource? cancellation = wait.Cancellation;

            try
            {
                if (!wait.Task.IsCompleted) cancellation?.Cancel();
            }
            catch (AggregateException failure)
            {
                foreach (Exception exception in failure.Flatten().InnerExceptions)
                    if (exception is not OperationCanceledException) Debug.LogException(exception);
            }
            finally
            {
                // The worker can still use its token while unwinding. Arm
                // disposal after Cancel returns, even if it settled inline.
                _ = wait.Task.ContinueWith(task =>
                {
                    _ = task.Exception;
                    cancellation?.Dispose();
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

#if UNITY_EDITOR
        // Ends every thread it runs, untold, spawned ones too: what a test
        // left running goes before the next (C3ScriptScenario).
        public void Stop() => EndThreads();
#endif

        // Pushes an object: a userdata of its handle, with its kind's methods.
        public void PushObject(IntPtr stack, C3ScriptObject value)
        {
            if (!kinds.TryGetValue(value.Kind, out (int Metatable, int Number) kind)) throw new InvalidOperationException($"No object kind is named {value.Kind}.");
            C3Luau.CheckStack(stack, 2);
            C3Luau.PushObject(stack, kind.Number, value.Handle);
            C3Luau.PushReference(stack, kind.Metatable);
            C3Luau.SetMetatable(stack, -2);
        }

        // The handle of the object of kind at index: a method's self, or an
        // object passed along.
        public long Handle(IntPtr stack, int index, string kind, string call)
        {
            long handle = kinds.TryGetValue(kind, out (int Metatable, int Number) known) ? C3Luau.ToObject(stack, index, known.Number) : 0;
            return handle != 0 ? handle : throw new C3LuaException($"{call} takes a {kind} as its argument {index}.");
        }

        public long? NullableHandle(IntPtr stack, int index, string kind, string call) =>
            C3Luau.Type(stack, index) == C3Luau.Nil ? null : Handle(stack, index, kind, call);

        // What frees an object of kind once its scripts have dropped it.
        public void Releases(string kind, Action<long> release)
        {
            if (!kinds.TryGetValue(kind, out (int Metatable, int Number) known)) throw new InvalidOperationException($"No object kind is named {kind}.");
            releases[known.Number] = release;
        }

        // Runs the collector as far as bytes of Luau memory would: what an
        // object holds outside the state, which the collector cannot see.
        public void Owe(long bytes)
        {
            if (!disposed) C3Luau.Step(lua.Stack, (int)Math.Min(bytes >> 10, int.MaxValue));
        }

        // Releases the objects the collector freed since the last time. The
        // collector only notes them, as it runs inside any allocation; this
        // runs where the releases may touch what they hold.
        public void ReleaseCollected()
        {
            if (disposed) return;
            int count;
            do
            {
                count = C3Luau.Collected(lua.Stack, collected);
                for (int index = 0; index < count; index++)
                    if (collected[index].Kind >= 0 && collected[index].Kind < releases.Count)
                        releases[collected[index].Kind]?.Invoke(collected[index].Key);
            } while (count == collected.Length);
        }

        // Pushes a row set with its accessors (host/gen/rows.g.luau).
        public void PushRows(IntPtr stack, IC3ScriptRows value, string name)
        {
            value.Push(stack);
            if (rows.TryGetValue(name, out int metatable))
            {
                C3Luau.PushReference(stack, metatable);
                C3Luau.SetMetatable(stack, -2);
            }
        }

        // @engine/task as Luau types it (engine/task.luau).
        internal static (string Name, string Type)[] Declared => new[]
        {
            ("wait", "(seconds: number?) -> ()"),
            ("spawn", "<A...>(fn: (A...) -> ...any, A...) -> ()")
        };

        // The thread whose engine function runs now.
        private IntPtr calling;
        // How many calls from C# (Call, Enter) run now: a generator's or an entry's.
        private int calls;

        // Whether the engine function running now was called by a thread of
        // the launch's script or a typed line (ScriptThread.Trusted), not by
        // a generator or a coroutine of a script's own.
        public bool CallerTrusted => byState.TryGetValue(calling, out ScriptThread? thread) && thread.Trusted;

        int IC3LuaHost.Call(IntPtr stack, int function)
        {
            if (function < 0 || function >= functions.Count) throw new C3LuaException("The host has no such call.");
            IntPtr outer = calling;
            calling = stack;
            try
            {
                return functions[function](stack);
            }
            finally
            {
                calling = outer;
            }
        }

        void IC3LuaHost.Faulted(Exception error) => Debug.LogException(error);

        public bool IsDisposed => disposed;

        private const string Stopped = "the script host has stopped";

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            // Each thread still running hears it will not go on.
            foreach (ScriptThread thread in EndThreads())
            {
                try
                {
                    thread.Failed?.Invoke(Stopped);
                }
                catch (Exception exception)
                {
                    Debug.LogException(exception);
                }
            }
            lua.Dispose();
            if (handle.IsAllocated) handle.Free();
        }
    }
}
