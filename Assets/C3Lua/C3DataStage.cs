// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using C3Runtime;

namespace C3Lua
{
    // The one runner of a data stage of the loader: the
    // stage's package sandboxed with the packages of the addon set it
    // lays, its main loaded, the record schema bound to the table main
    // returns and the globals sealed. Then each call of an entry of that
    // table runs to its end, answering the stage's host calls from the
    // table the stage gives. A failed call is dropped and leaves the
    // stage ready for the next.
    internal sealed class C3DataStage : IDisposable
    {
        // A host call by its name: it reads what it was asked, the name the
        // call passed, pushes its answers and returns their count.
        public delegate int HostCall(IntPtr stack, string name);

        private static readonly IReadOnlyDictionary<string, HostCall> NoCalls = new Dictionary<string, HostCall>();

        private readonly C3LuaState state;
        private readonly string stage;
        private readonly double limitSeconds;
        private readonly int shared;
        private readonly Func<Exception, string, Exception>? hostFailure;

        // memoryBytes: what the stage may hold, 0 for no cap; limitSeconds,
        // the script time each call may take; schema, the record schema the
        // stage packs its results with, if it packs any; hostFailure, what a
        // host call that threw becomes, given its exception and Lua's
        // account of the call, else the exception itself.
        public C3DataStage(string stage, C3AddonSet? addons, long memoryBytes, double limitSeconds, string? schema = null,
            Func<Exception, string, Exception>? hostFailure = null)
        {
            this.stage = stage;
            this.hostFailure = hostFailure;
            this.limitSeconds = limitSeconds;
            Addons = addons ?? C3AddonSet.Empty;
            state = new C3LuaState(memoryBytes);
            try
            {
                string main = state.SandboxStage(C3GameInstallation.Builtin, stage, Addons);
                IntPtr stack = state.Stack;
                state.Load($"loader/{stage}/main", File.ReadAllBytes(main));
                if (state.Call(0, limitSeconds) != 1 || C3Luau.Type(stack, 1) != C3Luau.Table)
                    throw new C3LuaException($"loader/{stage}/main.luau returns no table.");
                shared = C3Luau.Reference(stack, 1);
                C3Luau.SetTop(stack, 0);
                if (schema != null)
                {
                    state.Load("schema", schema);
                    C3Luau.PushReference(stack, shared);
                    state.Call(1, limitSeconds);
                    C3Luau.SetTop(stack, 0);
                }
                state.SealGlobals();
            }
            catch
            {
                state.Dispose();
                throw;
            }
        }

        public C3AddonSet Addons { get; }

        // Calls an entry of the stage's table with the arguments push leaves
        // on the stack and reads its results, on top of the stack, with
        // read; the stack is cleared after. Every stage answers "load",
        // name, source by compiling the chunk for it; any other host call is
        // answered from hostCalls. A host call that throws drops the call
        // and its exception goes on to the caller, as hostFailure makes it.
        public T Call<T>(string entry, Func<IntPtr, int> push, Func<IntPtr, T> read,
            IReadOnlyDictionary<string, HostCall>? hostCalls = null)
        {
            hostCalls ??= NoCalls;
            IntPtr stack = state.Stack;
            C3Luau.PushReference(stack, shared);
            C3Luau.GetField(stack, -1, C3Luau.Key(entry));
            int arguments;
            try
            {
                arguments = push(stack);
            }
            catch
            {
                C3Luau.SetTop(stack, 0);
                throw;
            }
            state.Begin(arguments, limitSeconds);
            int answers = 0;
            while (true)
            {
                C3LuaStatus status = state.Step(limitSeconds, answers);
                if (status == C3LuaStatus.Done) break;
                answers = 0;
                if (status == C3LuaStatus.Sliced) continue;
                string? call = C3Luau.Text(stack, 1);
                string name = C3Luau.Text(stack, 2) ?? string.Empty;
                if (call == "load")
                {
                    byte[] source = C3Luau.Bytes(stack, 3) ?? Array.Empty<byte>();
                    C3Luau.SetTop(stack, 0);
                    try
                    {
                        state.Load(name, source);
                    }
                    catch (C3LuaException exception)
                    {
                        throw state.Drop(exception.Message);
                    }
                    answers = 1;
                    continue;
                }
                if (call == null || !hostCalls.TryGetValue(call, out HostCall? answer))
                    throw state.Drop($"the {stage} stage asked its host for '{call}'");
                C3Luau.SetTop(stack, 0);
                try
                {
                    answers = answer(stack, name);
                }
                catch (Exception exception)
                {
                    string account = state.Drop(exception.Message).Message;
                    if (hostFailure == null) throw;
                    throw hostFailure(exception, account);
                }
            }

            try
            {
                return read(stack);
            }
            finally
            {
                C3Luau.SetTop(stack, 0);
            }
        }

        // Pushes the layers of the stage as a table of { id, source }: the
        // file of each package that has it, the core packages' first, then
        // the set's in load order. Returns 1, the count pushed.
        public int PushLayers(IntPtr stack, string file)
        {
            C3Addon[] layers = Addons.Layers.Where(addon => File.Exists(Path.Combine(addon.Directory, file))).ToArray();
            C3Luau.CreateTable(stack, layers.Length, 0);
            for (int index = 0; index < layers.Length; index++)
            {
                C3Luau.CreateTable(stack, 0, 2);
                C3Luau.Push(stack, layers[index].Id);
                C3Luau.SetField(stack, -2, C3Luau.Key("id"));
                C3Luau.Push(stack, File.ReadAllBytes(Path.Combine(layers[index].Directory, file)));
                C3Luau.SetField(stack, -2, C3Luau.Key("source"));
                C3Luau.SetIndex(stack, -2, index + 1);
            }
            return 1;
        }

        // Ends a call that read showed failed, with Lua's trace of it.
        public C3LuaException Drop(string message) => state.Drop(message);

        public void Dispose() => state.Dispose();
    }
}
