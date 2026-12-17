// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace C3Lua
{
    // A script's error, a call past its limit or a value of the wrong shape:
    // the message carries the Lua stack where there is one.
    internal sealed class C3LuaException : Exception
    {
        public C3LuaException(string message) : base(message)
        {
        }
    }

    internal enum C3LuaStatus
    {
        // The call returned; its results are the stack.
        Done,
        // The script asked the host: the yielded values are the stack.
        // Replace them with the answer and Step with its count.
        Yielded,
        // The slice ended; Step again.
        Sliced
    }

    // One Luau state (Native/c3luau/include/c3luau.h) and the thread its
    // scripts run on. Values cross through C3Luau on Stack; a call is a
    // coroutine the host steps, so a script reaches the host by yielding or
    // through a host function, and is bounded in time and memory. It
    // belongs to one OS thread at a time; Cancel alone is called from any.
    internal sealed class C3LuaState : IDisposable, IC3LuaHost
    {
        private IntPtr state;
        // What require's compile function calls back, once the state has a package.
        private GCHandle self;
        private int pending;
        // Every module a script may require, by its name, with what errors call it.
        private readonly Dictionary<string, (string File, string Label)> modules = new(StringComparer.Ordinal);
        // The folders Mount gave aliases: a file there is found when it is
        // first required, made after the mount or not. The sandbox's own
        // aliases are fixed when it sandboxes, and never change.
        private readonly Dictionary<string, (string Folder, string Label)> roots = new(StringComparer.Ordinal);
        private readonly HashSet<string> own = new(StringComparer.Ordinal);

        private readonly long limit;

        // memoryLimitBytes: what scripts may hold; 0 for no cap.
        public C3LuaState(long memoryLimitBytes)
        {
            limit = memoryLimitBytes;
            state = C3Luau.Open(memoryLimitBytes);
            if (state == IntPtr.Zero) throw new OutOfMemoryException("The Lua state could not be created.");
            Stack = C3Luau.Thread(state, 0);
        }

        public IntPtr Stack { get; private set; }

        public long MemoryBytes => C3Luau.Memory(state);

        // Set from any thread: the running call raises at its next check, and
        // every call fails at once until cleared.
        public void Cancel(bool cancelled)
        {
            if (state != IntPtr.Zero) C3Luau.Cancel(state, cancelled ? 1 : 0);
        }

        // Collects in full once the scripts hold more than three quarters of
        // the cap. Luau refuses an allocation at the cap without collecting
        // first, and its collector lets garbage grow as large as what is
        // live, so a state half full of live tables fails on its own
        // garbage. Between calls only: it empties the stack.
        public void Reclaim()
        {
            if (limit != 0 && C3Luau.Memory(state) > limit / 4 * 3) C3Luau.Reset(Stack);
        }

        // What gives a package's scripts require, handed
        // the host function that compiles a module. A module is compiled on
        // its first require, by the host: the state holds no compiler. The
        // host loads it in place on the requiring thread, which keeps
        // running: loading resolves a chunk's global reads and may run the
        // script's metamethods, which a suspended thread must not.
        private const string Require = @"
local compile = ...
local chunks, loaded, loading = {}, {}, {}
function require(name)
   name = type(name) == 'string' and string.match(name, '^@([%w_%-]+/.+)$')
   if not name then error('require takes a module as @pkg/ or a library alias and its path there', 2) end
   local value = loaded[name]
   if value ~= nil then return value end
   local chunk = chunks[name]
   if chunk == nil then
      local compiled, why = compile(name)
      if compiled == nil then error(why or 'the package has no module ' .. name, 2) end
      chunk = compiled
      chunks[name] = chunk
   end
   if loading[name] then error('module ' .. name .. ' requires itself', 2) end
   loading[name] = true
   local ran, result = pcall(chunk)
   loading[name] = nil
   if not ran then error(result, 0) end
   if result == nil then result = true end
   loaded[name] = result
   return result
end";

        // table.sort with a comparator, in Lua: the library's calls the
        // comparator from native code, where a slice cannot end, so a
        // comparator that loops would hold its host to the call's whole
        // limit. It keeps equal items in their order.
        private const string Sort = @"
local native = table.sort
function table.sort(list, before)
   if type(list) ~= 'table' or type(before) ~= 'function' then return native(list, before) end
   local count = #list
   local from, into, width = list, table.create(count), 1
   while width < count do
      for low = 1, count, width * 2 do
         local middle, high = math.min(low + width, count + 1), math.min(low + width * 2, count + 1)
         local left, right = low, middle
         for at = low, high - 1 do
            if left < middle and (right >= high or not before(from[right], from[left])) then
               into[at] = from[left]
               left += 1
            else
               into[at] = from[right]
               right += 1
            end
         end
      end
      from, into = into, from
      width *= 2
   end
   if from ~= list then table.move(from, 1, count, 1, list) end
end";

        // Freezes the globals and libraries as they are now. Chunks run
        // before this build the host's API; chunks run after it are scripts,
        // whose own globals live over the frozen ones. Values on the stack
        // are dropped; references stay.
        //
        // With a package, its folder, the scripts also get require: every
        // .luau file under the folder but main is a module, named @pkg/ and
        // its path there without the extension, and compiled when a script
        // first requires it. label is what errors call the package. A
        // library is a folder whose modules go by its alias in place of pkg.
        public void Sandbox(string? package = null, string? label = null, string? main = null,
            params (string Alias, string Folder)[] libraries)
        {
            Load("sort", Sort);
            Call(0, 1);
            if (package != null)
            {
                self = GCHandle.Alloc(this);
                Load("require", Require);
                C3Luau.PushHost(Stack, self, 0);
                Call(1, 1);
            }

            C3Luau.Sandbox(state);
            Stack = C3Luau.Thread(state, 1);
            if (package == null) return;
            foreach ((string alias, string folder, string? shown) in libraries.Select(library => (library.Alias, library.Folder, (string?)library.Alias))
                         .Prepend(("pkg", package, label)))
            {
                string root = Path.GetFullPath(folder);
                roots[alias] = (root, shown ?? alias);
                own.Add(alias);
                foreach (string path in C3Runtime.C3FileResolver.EnumerateFiles(root, ".luau"))
                {
                    if (main != null && path == Path.GetFullPath(main)) continue;
                    string name = Path.ChangeExtension(Path.GetRelativePath(root, path), null).Replace('\\', '/');
                    modules[alias + "/" + name] = (path, shown + "/" + name);
                }
            }
        }

        // Closes the scripts' own globals: a chunk run after this defines
        // none. A stage calls it once its own modules are loaded, so no
        // layer leaves a global for the next or for the stage.
        public void SealGlobals()
        {
            C3Luau.PushValue(Stack, C3Luau.Globals);
            C3Luau.SetReadOnly(Stack, -1, 1);
            C3Luau.SetTop(Stack, -2);
        }

        // Sandboxes a stage of the loader: its package under the builtin
        // folder, assets, with the common library, the original's seam, the
        // core packages and the packages of the addons whose layers it runs,
        // each by its id.
        // Returns the stage's main script.
        public string SandboxStage(string assets, string stage, C3Runtime.C3AddonSet? addons = null)
        {
            string package = Path.Combine(assets, "loader"), main = Path.Combine(package, stage, "main.luau");
            Sandbox(package, "loader", main, Packages(addons)
                .Prepend(("original", Path.Combine(assets, "original")))
                .Prepend(("lib", Path.Combine(assets, "lib"))).ToArray());
            return main;
        }

        // The base game's package: the package of a runtime that runs no
        // scripts of its own.
        public const string Vanilla = "vanilla";

        // The packages a load mounts (C3AddonSet.Layers), each by its id.
        public static IEnumerable<(string Id, string Folder)> Packages(C3Runtime.C3AddonSet? addons) =>
            (addons ?? C3Runtime.C3AddonSet.Empty).Layers.Select(addon => (addon.Id, addon.Directory));

        // Compiles a chunk and pushes its function; name is what errors show.
        public void Load(string name, string source) => Load(name, Encoding.UTF8.GetBytes(source));

        // The source as bytes: the original's scripts keep legacy codepages
        // in their string literals.
        public void Load(string name, byte[] bytes) => Load(Stack, name, bytes);

        private static void Load(IntPtr stack, string name, byte[] bytes) =>
            Loaded(stack, C3Luau.Load(stack, Encoding.UTF8.GetBytes("=" + name + "\0"), bytes, bytes.Length));

        private static void Loaded(IntPtr stack, int failed)
        {
            if (failed == 0) return;
            string message = C3Luau.Text(stack, -1) ?? "the chunk did not load";
            C3Luau.SetTop(stack, -2);
            throw new C3LuaException(message);
        }

        // Points @pkg at another folder: a runtime made before the script
        // that runs in it. Modules of the old folder already loaded stay.
        public void Repackage(string package, string label)
        {
            string root = Path.GetFullPath(package);
            roots["pkg"] = (root, label);
            foreach (string name in modules.Keys.Where(name => name.StartsWith("pkg/", StringComparison.Ordinal)).ToArray())
                modules.Remove(name);
            foreach (string path in C3Runtime.C3FileResolver.EnumerateFiles(root, ".luau"))
            {
                string name = Path.ChangeExtension(Path.GetRelativePath(root, path), null).Replace('\\', '/');
                modules["pkg/" + name] = (path, label + "/" + name);
            }
        }

        // Collects in full, whatever the state holds. Between calls only.
        public void Collect() => C3Luau.Reset(Stack);

        // Makes a folder's modules go by alias, as a script's .luaurc names
        // it; false for an alias of the sandbox's own, which stays.
        public bool Mount(string alias, string folder)
        {
            if (own.Contains(alias)) return false;
            roots[alias] = (Path.GetFullPath(folder), alias);
            return true;
        }

        // Modules the host serves itself, not files: a value it holds by
        // reference, under a name of the root it owns (engine/app). A name
        // of that root it does not serve is refused, naming it.
        private readonly Dictionary<string, int> served = new(StringComparer.Ordinal);
        private readonly List<int> servedValues = new();
        private string? servedRoot;

        public void Serve(string root, string name, int reference)
        {
            servedRoot = root;
            served[root + "/" + name] = servedValues.Count + 1;
            servedValues.Add(reference);
        }

        // require's compile(name): the module's chunk, or nil and why there
        // is none. A served module's chunk answers its value.
        int IC3LuaHost.Call(IntPtr stack, int function)
        {
            if (function > 0)
            {
                C3Luau.SetTop(stack, 0);
                C3Luau.PushReference(stack, servedValues[function - 1]);
                return 1;
            }

            string? name = C3Luau.Text(stack, 1);
            C3Luau.SetTop(stack, 0);
            if (name != null && served.TryGetValue(name, out int value))
            {
                C3Luau.PushHost(stack, self, value);
                return 1;
            }

            if (name != null && servedRoot != null && name.StartsWith(servedRoot + "/", StringComparison.Ordinal))
            {
                // Submodules of a served module (e.g. engine/client/entities when
                // engine/client is served) load from disk; init stubs and anything
                // under an unserved module are refused.
                string rest = name[(servedRoot.Length + 1)..];
                int split = rest.IndexOf('/');
                if (split <= 0 || !served.ContainsKey(servedRoot + "/" + rest[..split]) ||
                    rest.EndsWith("/init", StringComparison.Ordinal) || !modules.ContainsKey(name))
                {
                    C3Luau.PushNil(stack);
                    C3Luau.Push(stack, $"this script host offers no module @{name}");
                    return 2;
                }
            }

            if (name != null && !modules.ContainsKey(name) && name.IndexOf('/') is var slash and > 0 &&
                !own.Contains(name[..slash]) && roots.TryGetValue(name[..slash], out (string Folder, string Label) root) &&
                Array.TrueForAll(name[(slash + 1)..].Split('/'), part => part.Length > 0 && part != "." && part != ".." && part.IndexOf('\\') < 0) &&
                C3Runtime.C3FileResolver.Resolve(root.Folder, name[(slash + 1)..] + ".luau") is { } file && File.Exists(file))
                modules[name] = (file, root.Label + name[slash..]);
            if (name == null || !modules.TryGetValue(name, out (string File, string Label) module))
            {
                C3Luau.PushNil(stack);
                return 1;
            }

            try
            {
                // Compiled once a process: each state loads the bytecode.
                Loaded(stack, C3Luau.LoadFile(stack, Encoding.UTF8.GetBytes("=" + module.Label + "\0"), module.File));
                return 1;
            }
            catch (C3LuaException error)
            {
                C3Luau.PushNil(stack);
                C3Luau.Push(stack, error.Message);
                return 2;
            }
        }

        // A module file that cannot be read is the script's error already.
        void IC3LuaHost.Faulted(Exception error)
        {
        }

        // Starts the function under its arguments on the stack as a call
        // that may run limitSeconds of script time and limitSteps interrupt
        // checks (calls and loop back-edges; 0: no cap) in all; Step runs it.
        public void Begin(int arguments, double limitSeconds, long limitSteps = 0)
        {
            C3Luau.Limit(Stack, limitSeconds);
            C3Luau.LimitSteps(Stack, limitSteps);
            stepLimit = limitSteps;
            pending = arguments;
        }

        private long stepLimit;

        // The interrupt checks the current or last call ran: the machine's
        // speed does not change them.
        public long Steps => C3Luau.Steps(Stack);

        // Runs the call for about sliceSeconds. A script error, or a call
        // past its limit, throws and leaves the state ready for the next
        // call. A slice cannot end inside native code that called the script
        // back (a metamethod or a callback under a library function): it
        // runs on there, to the limit at most.
        public C3LuaStatus Step(double sliceSeconds, int answers = 0)
        {
            int arguments = pending + answers;
            pending = 0;
            return Status(C3Luau.Resume(Stack, arguments, sliceSeconds));
        }

        private C3LuaStatus Status(int status)
        {
            switch (status)
            {
                case C3Luau.Done: return C3LuaStatus.Done;
                case C3Luau.Yielded: return C3LuaStatus.Yielded;
                case C3Luau.Sliced: return C3LuaStatus.Sliced;
                case C3Luau.Over:
                    throw Drop(stepLimit != 0 && Steps > stepLimit
                        ? "the script ran past its step budget" : "the script ran past its time budget");
                default: throw Drop(C3Luau.Text(Stack, -1) ?? "error");
            }
        }

        // Runs the function under its arguments to its end and returns the
        // count of its results; a host call from it is an error.
        public int Call(int arguments, double limitSeconds)
        {
            Begin(arguments, limitSeconds);
            if (Step(limitSeconds) != C3LuaStatus.Done) throw Drop("the script called the host where it cannot");
            return C3Luau.GetTop(Stack);
        }

        // Ends the current call with what Lua says of it; also how the host
        // abandons a call it will not finish.
        public C3LuaException Drop(string message)
        {
            string trace = C3Luau.Trace(Stack).TrimEnd();
            C3Luau.Reset(Stack);
            pending = 0;
            return new C3LuaException(trace.Length == 0 ? message : message + "\n" + trace);
        }

        public void Dispose()
        {
            if (state != IntPtr.Zero) C3Luau.Close(state);
            if (self.IsAllocated) self.Free();
            state = IntPtr.Zero;
            Stack = IntPtr.Zero;
        }
    }
}
