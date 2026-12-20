// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace C3Lua
{
    // P/Invoke into c3luau (Native/c3luau/include/c3luau.h): the Lua stack
    // of a C3LuaState, for marshalling code. Nothing here runs script code;
    // native code calls back only into a host function's IC3LuaHost.
    // What a host function calls (C3Luau.PushHost): on the thread the
    // script runs on, with the stack holding the call's arguments.
    internal interface IC3LuaHost
    {
        // Returns the count of the results it pushed, or C3Luau.HostFailed
        // with its message on top; a C3LuaException is the script's error.
        int Call(IntPtr stack, int function);

        // Another exception escaped Call; the script is told the server failed.
        void Faulted(Exception error);
    }

    // A host object the collector freed (c3luau_object).
    [StructLayout(LayoutKind.Sequential)]
    internal struct HostObject
    {
        public long Key;
        public int Kind;
    }

    internal static class C3Luau
    {
        private const string Library = "c3luau";

        public const int Done = 0, Yielded = 1, Sliced = 2, Over = 3, Failed = 4;
        public const int Nil = 0, Boolean = 1, Number = 2, String = 3, Table = 4, Function = 5, Other = 6, Buffer = 7, Vector = 8;
        // What a host function returns when it failed, its message on top.
        public const int HostFailed = -1;
        // What a host function returns to suspend its thread (C3LUAU_HOST_YIELD).
        public const int HostYield = -2;
        // The pseudo-index of a thread's globals (LUA_GLOBALSINDEX).
        public const int Globals = -10002;

        [DllImport(Library, EntryPoint = "c3luau_open")] private static extern IntPtr OpenState(long memoryLimit);
        [DllImport(Library, EntryPoint = "c3luau_close")] private static extern void CloseState(IntPtr state);

#if UNITY_EDITOR
        [C3ProcessShared("the number of live native allocations observed by editor tests")]
        private static int liveStates;

        internal static int LiveStates => System.Threading.Volatile.Read(ref liveStates);
#endif

        public static IntPtr Open(long memoryLimit)
        {
            IntPtr state = OpenState(memoryLimit);
#if UNITY_EDITOR
            if (state != IntPtr.Zero) System.Threading.Interlocked.Increment(ref liveStates);
#endif
            return state;
        }

        public static void Close(IntPtr state)
        {
            CloseState(state);
#if UNITY_EDITOR
            System.Threading.Interlocked.Decrement(ref liveStates);
#endif
        }

        [DllImport(Library, EntryPoint = "c3luau_memory")] public static extern long Memory(IntPtr state);
        [DllImport(Library, EntryPoint = "c3luau_sandbox")] public static extern void Sandbox(IntPtr state);
        [DllImport(Library, EntryPoint = "c3luau_thread")] public static extern IntPtr Thread(IntPtr state, int sandboxed);
        [DllImport(Library, EntryPoint = "c3luau_load")] public static extern int Load(IntPtr stack, byte[] name, byte[] source, int size);
        [DllImport(Library, EntryPoint = "c3luau_compile")] private static extern IntPtr Compile(byte[] source, int size, out int bytecodeSize);
        [DllImport(Library, EntryPoint = "c3luau_free")] private static extern void Free(IntPtr bytecode);
        [DllImport(Library, EntryPoint = "c3luau_load_bytecode")] private static extern int LoadBytecode(IntPtr stack, byte[] name, byte[] bytecode, int size);
        [DllImport(Library, EntryPoint = "c3luau_limit")] public static extern void Limit(IntPtr stack, double seconds);
        [DllImport(Library, EntryPoint = "c3luau_limit_steps")] public static extern void LimitSteps(IntPtr stack, long steps);
        [DllImport(Library, EntryPoint = "c3luau_steps")] public static extern long Steps(IntPtr state);
        [DllImport(Library, EntryPoint = "c3luau_resume")] public static extern int Resume(IntPtr stack, int arguments, double slice);
        [DllImport(Library, EntryPoint = "c3luau_resume_error")] public static extern int ResumeError(IntPtr stack, double slice);
        [DllImport(Library, EntryPoint = "c3luau_newthread")] public static extern IntPtr NewThread(IntPtr stack);
        [DllImport(Library, EntryPoint = "c3luau_setmetatable")] public static extern void SetMetatable(IntPtr stack, int index);
        [DllImport(Library, EntryPoint = "c3luau_isyieldable")] public static extern int IsYieldable(IntPtr stack);
        [DllImport(Library, EntryPoint = "c3luau_trace")] private static extern IntPtr TraceText(IntPtr stack);
        [DllImport(Library, EntryPoint = "c3luau_reset")] public static extern void Reset(IntPtr stack);
        [DllImport(Library, EntryPoint = "c3luau_cancel")] public static extern void Cancel(IntPtr state, int cancelled);

        [DllImport(Library, EntryPoint = "c3luau_gettop")] public static extern int GetTop(IntPtr stack);
        [DllImport(Library, EntryPoint = "c3luau_settop")] public static extern void SetTop(IntPtr stack, int index);
        [DllImport(Library, EntryPoint = "c3luau_checkstack")] public static extern int CheckStack(IntPtr stack, int extra);
        [DllImport(Library, EntryPoint = "c3luau_pushvalue")] public static extern void PushValue(IntPtr stack, int index);
        [DllImport(Library, EntryPoint = "c3luau_type")] public static extern int Type(IntPtr stack, int index);
        [DllImport(Library, EntryPoint = "c3luau_toboolean")] public static extern int ToBoolean(IntPtr stack, int index);
        [DllImport(Library, EntryPoint = "c3luau_tonumber")] public static extern double ToNumber(IntPtr stack, int index);
        [DllImport(Library, EntryPoint = "c3luau_tostring")] private static extern IntPtr ToString(IntPtr stack, int index, out int length);
        [DllImport(Library, EntryPoint = "c3luau_length")] public static extern int Length(IntPtr stack, int index);
        [DllImport(Library, EntryPoint = "c3luau_next")] public static extern int Next(IntPtr stack, int index);

        [DllImport(Library, EntryPoint = "c3luau_pushnil")] public static extern void PushNil(IntPtr stack);
        [DllImport(Library, EntryPoint = "c3luau_pushboolean")] public static extern void PushBoolean(IntPtr stack, int value);
        [DllImport(Library, EntryPoint = "c3luau_pushnumber")] public static extern void PushNumber(IntPtr stack, double value);
        [DllImport(Library, EntryPoint = "c3luau_pushstring")] private static extern void PushString(IntPtr stack, byte[] bytes, int length);
        [DllImport(Library, EntryPoint = "c3luau_createtable")] public static extern void CreateTable(IntPtr stack, int array, int fields);
        [DllImport(Library, EntryPoint = "c3luau_setreadonly")] public static extern void SetReadOnly(IntPtr stack, int index, int readOnly);
        [DllImport(Library, EntryPoint = "c3luau_pushhost")] private static extern void PushHost(IntPtr stack, IntPtr host, IntPtr context, int function);
        [DllImport(Library, EntryPoint = "c3luau_newbuffer")] public static extern IntPtr NewBuffer(IntPtr stack, int size);
        [DllImport(Library, EntryPoint = "c3luau_tobuffer")] public static extern IntPtr ToBuffer(IntPtr stack, int index, out int size);
        [DllImport(Library, EntryPoint = "c3luau_pushvector")] private static extern void PushVector(IntPtr stack, float x, float y, float z);
        [DllImport(Library, EntryPoint = "c3luau_tovector")] private static extern unsafe int ToVector(IntPtr stack, int index, float* xyz);
        [DllImport(Library, EntryPoint = "c3luau_pushobject")] public static extern void PushObject(IntPtr stack, int kind, long key);
        // 0 for a value that is no host object of kind.
        [DllImport(Library, EntryPoint = "c3luau_toobject")] public static extern long ToObject(IntPtr stack, int index, int kind);
        [DllImport(Library, EntryPoint = "c3luau_step")] public static extern void Step(IntPtr stack, int kilobytes);
        [DllImport(Library, EntryPoint = "c3luau_collected")] private static extern unsafe int Collected(IntPtr stack, HostObject* objects, int capacity);

        // Field and global names are Key(name).
        [DllImport(Library, EntryPoint = "c3luau_getfield")] public static extern void GetField(IntPtr stack, int index, IntPtr name);
        [DllImport(Library, EntryPoint = "c3luau_setfield")] public static extern void SetField(IntPtr stack, int index, IntPtr name);
        [DllImport(Library, EntryPoint = "c3luau_geti")] public static extern void GetIndex(IntPtr stack, int index, int position);
        [DllImport(Library, EntryPoint = "c3luau_seti")] public static extern void SetIndex(IntPtr stack, int index, int position);
        [DllImport(Library, EntryPoint = "c3luau_set")] public static extern void Set(IntPtr stack, int index);
        [DllImport(Library, EntryPoint = "c3luau_getglobal")] public static extern void GetGlobal(IntPtr stack, IntPtr name);
        [DllImport(Library, EntryPoint = "c3luau_setglobal")] public static extern void SetGlobal(IntPtr stack, IntPtr name);

        [DllImport(Library, EntryPoint = "c3luau_ref")] public static extern int Reference(IntPtr stack, int index);
        [DllImport(Library, EntryPoint = "c3luau_unref")] public static extern void Release(IntPtr stack, int reference);
        [DllImport(Library, EntryPoint = "c3luau_pushref")] public static extern void PushReference(IntPtr stack, int reference);
        [DllImport(Library, EntryPoint = "c3luau_c_numbers")] private static extern void CNumbers();

        // The first managed hook, on the main thread: the runtime has set the C
        // locale by now, and no Lua state exists yet.
        [UnityEngine.RuntimeInitializeOnLoadMethod(UnityEngine.RuntimeInitializeLoadType.SubsystemRegistration)]
        [C3ProcessShared("the process's C numeric locale, set once")]
        private static void UseCNumbers()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) CNumbers();
        }

        // Each module file's bytecode with the source it was compiled from:
        // every state that requires it loads it, and compiles it only anew.
        [C3ProcessShared("compiled modules, each kept with the source it was compiled from")]
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (byte[] Source, byte[] Bytecode)> compiled = new();

        // Loads a module file's chunk as Load loads a chunk, compiling it
        // only when its source differs from what was compiled last.
        public static int LoadFile(IntPtr stack, byte[] name, string file)
        {
            byte[] source = System.IO.File.ReadAllBytes(file);
            if (!compiled.TryGetValue(file, out var held) || !held.Source.AsSpan().SequenceEqual(source))
            {
                IntPtr bytecode = Compile(source, source.Length, out int size);
                try
                {
                    held = (source, new byte[size]);
                    Marshal.Copy(bytecode, held.Bytecode, 0, size);
                }
                finally
                {
                    Free(bytecode);
                }
                compiled[file] = held;
            }
            return LoadBytecode(stack, name, held.Bytecode, held.Bytecode.Length);
        }

        [C3ProcessShared("interned C strings for names the host spells, independent of any Lua state")]
        private static readonly Dictionary<string, IntPtr> keys = new();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int HostCall(IntPtr thread, IntPtr context, int function);

        // Kept alive for the process: native code holds its pointer.
        [C3ProcessShared("the one native entry of every host function, immutable")]
        private static readonly HostCall host = Call;

        [C3ProcessShared("the pointer of the entry above")]
        private static readonly IntPtr hostPointer = Marshal.GetFunctionPointerForDelegate(host);

        // Pushes a function that calls target.Call(thread, function) in
        // place, without yielding; context is a GCHandle of the target the
        // caller keeps alive while the state may call it.
        public static void PushHost(IntPtr stack, GCHandle context, int function) =>
            PushHost(stack, hostPointer, GCHandle.ToIntPtr(context), function);

        // No exception may unwind into native code: a script error becomes
        // the failure the closure raises, anything else is the host's own
        // fault and the target hears of it first.
        [AOT.MonoPInvokeCallback(typeof(HostCall))]
        private static int Call(IntPtr thread, IntPtr context, int function)
        {
            IC3LuaHost? target = null;
            try
            {
                target = (IC3LuaHost)GCHandle.FromIntPtr(context).Target!;
                return target.Call(thread, function);
            }
            catch (C3LuaException error)
            {
                Push(thread, error.Message);
                return HostFailed;
            }
            catch (Exception error)
            {
                try
                {
                    target?.Faulted(error);
                }
                catch
                {
                    // The fault is already the answer.
                }

                Push(thread, "the server failed its call: " + error.Message);
                return HostFailed;
            }
        }

        // C3Runtime.C3ProcessSharedAttribute, which this assembly cannot see;
        // C3StaticStateTests matches it by name. Nested: Assembly-CSharp sees
        // this assembly's internals and imports both namespaces.
        [AttributeUsage(AttributeTargets.Field | AttributeTargets.Method)]
        private sealed class C3ProcessSharedAttribute : Attribute
        {
            public C3ProcessSharedAttribute(string reason) => Reason = reason;

            public string Reason { get; }
        }

        // A name as the C string the library takes, kept for the process:
        // only for names the host's own code spells, never for script text.
        public static IntPtr Key(string name)
        {
            lock (keys)
            {
                if (keys.TryGetValue(name, out IntPtr key)) return key;
                byte[] bytes = Encoding.UTF8.GetBytes(name);
                key = Marshal.AllocHGlobal(bytes.Length + 1);
                Marshal.Copy(bytes, 0, key, bytes.Length);
                Marshal.WriteByte(key, bytes.Length, 0);
                keys.Add(name, key);
                return key;
            }
        }

        public static void Push(IntPtr stack, string text) => Push(stack, Encoding.UTF8.GetBytes(text));

        public static void Push(IntPtr stack, byte[] bytes) => PushString(stack, bytes, bytes.Length);

        // Null for anything but a string; a number is never converted.
        public static byte[]? Bytes(IntPtr stack, int index)
        {
            IntPtr text = ToString(stack, index, out int length);
            if (text == IntPtr.Zero) return null;
            byte[] bytes = new byte[length];
            Marshal.Copy(text, bytes, 0, length);
            return bytes;
        }

        public static string? Text(IntPtr stack, int index) =>
            Bytes(stack, index) is { } bytes ? Encoding.UTF8.GetString(bytes) : null;

        // The bytes of a buffer while it stays on the stack, or an empty span
        // for any other value.
        public static unsafe Span<byte> BufferBytes(IntPtr stack, int index)
        {
            IntPtr bytes = ToBuffer(stack, index, out int size);
            return bytes == IntPtr.Zero ? Span<byte>.Empty : new Span<byte>((void*)bytes, size);
        }

        // Pushes a buffer holding these bytes.
        public static unsafe void PushBuffer(IntPtr stack, ReadOnlySpan<byte> bytes)
        {
            IntPtr target = NewBuffer(stack, bytes.Length);
            bytes.CopyTo(new Span<byte>((void*)target, bytes.Length));
        }

        // Moves the host objects the collector freed into objects, oldest
        // first, and returns how many it moved.
        public static unsafe int Collected(IntPtr stack, HostObject[] objects)
        {
            fixed (HostObject* into = objects) return Collected(stack, into, objects.Length);
        }

        // A point on the ground, x and z, as a vector with y 0.
        public static void PushPoint(IntPtr stack, Unity.Mathematics.float2 point) => PushVector(stack, point.x, 0, point.y);

        public static void PushVector(IntPtr stack, Unity.Mathematics.float3 vector) => PushVector(stack, vector.x, vector.y, vector.z);

        // A vector's three components, or null for any other value.
        public static unsafe Unity.Mathematics.float3? ToVector(IntPtr stack, int index)
        {
            float* xyz = stackalloc float[3];
            return ToVector(stack, index, xyz) != 0 ? new Unity.Mathematics.float3(xyz[0], xyz[1], xyz[2]) : null;
        }

        // A vector's x and z, or null for any other value.
        public static unsafe Unity.Mathematics.float2? Point(IntPtr stack, int index)
        {
            float* xyz = stackalloc float[3];
            return ToVector(stack, index, xyz) != 0 ? new Unity.Mathematics.float2(xyz[0], xyz[2]) : null;
        }

        public static string Trace(IntPtr stack) => Marshal.PtrToStringAnsi(TraceText(stack)) ?? string.Empty;

        // The value on top as a field the generated readers expect: nil reads
        // as the default, another type than asked is the script's error.
        public static double ReadNumber(IntPtr stack, string field) => Type(stack, -1) switch
        {
            Nil => 0,
            Number => ToNumber(stack, -1),
            _ => throw new C3LuaException($"{field} must be a number.")
        };

        public static Unity.Mathematics.float2 ReadPoint(IntPtr stack, string field) => Type(stack, -1) switch
        {
            Nil => default,
            Vector => Point(stack, -1)!.Value,
            _ => throw new C3LuaException($"{field} must be a vector.")
        };

        public static bool ReadFlag(IntPtr stack, string field) => Type(stack, -1) switch
        {
            Nil => false,
            Boolean => ToBoolean(stack, -1) != 0,
            _ => throw new C3LuaException($"{field} must be a boolean.")
        };

        public static string? ReadText(IntPtr stack, string field) => Type(stack, -1) switch
        {
            Nil => null,
            String => Text(stack, -1),
            _ => throw new C3LuaException($"{field} must be a string.")
        };

        // Refuses a key of the table at index that is none of the known
        // fields, as the script's error naming the owner (a call or a
        // record): a misspelt field must never read as left out.
        public static unsafe void CheckFields(IntPtr stack, int index, string owner, IReadOnlyList<string> known)
        {
            if (Type(stack, index) != Table) return;
            if (index < 0) index = GetTop(stack) + index + 1;
            CheckStack(stack, 2);
            PushNil(stack);
            while (Next(stack, index) != 0)
            {
                IntPtr text = ToString(stack, -2, out int length);
                ReadOnlySpan<byte> bytes = text == IntPtr.Zero ? default : new(text.ToPointer(), length);
                if (text == IntPtr.Zero || !Known(known, bytes))
                {
                    string key = text != IntPtr.Zero ? Encoding.UTF8.GetString(bytes) : "[" + (Type(stack, -2) == Number
                        ? ToNumber(stack, -2).ToString(System.Globalization.CultureInfo.InvariantCulture)
                        : "?") + "]";
                    throw new C3LuaException(UnknownField(owner, key, known));
                }
                SetTop(stack, -2);
            }
        }

        // The known field nearest a misspelt one: one that holds it or that
        // it holds, else one a few edits away.
        private static string UnknownField(string owner, string key, IReadOnlyList<string> known)
        {
            string? near = null;
            int best = int.MaxValue;
            foreach (string name in known)
            {
                int score = Math.Min(name.Length, key.Length) >= 3 && (name.Contains(key) || key.Contains(name))
                    ? Math.Abs(name.Length - key.Length)
                    : Edits(key, name) is var edits && edits <= Math.Max(1, key.Length / 3) ? edits : int.MaxValue;
                if (score >= best) continue;
                best = score;
                near = name;
            }

            return near == null ? $"{owner}: unknown field '{key}'" : $"{owner}: unknown field '{key}' (did you mean {near}?)";
        }

        private static bool Known(IReadOnlyList<string> known, ReadOnlySpan<byte> key)
        {
            foreach (byte value in key)
                if (value >= 0x80) return KnownUnicode(known, key);

            for (int index = 0; index < known.Count; index++)
            {
                string name = known[index];
                if (name.Length != key.Length) continue;
                int at = 0;
                while (at < key.Length && name[at] == key[at]) at++;
                if (at == key.Length) return true;
            }

            return false;
        }

        private static bool KnownUnicode(IReadOnlyList<string> known, ReadOnlySpan<byte> key)
        {
            int length = Encoding.UTF8.GetCharCount(key);
            for (int index = 0; index < known.Count; index++)
                if (known[index].Length == length)
                {
                    Span<char> decoded = length <= 256 ? stackalloc char[length] : new char[length];
                    Encoding.UTF8.GetChars(key, decoded);
                    for (; index < known.Count; index++)
                        if (decoded.SequenceEqual(known[index].AsSpan())) return true;
                    break;
                }

            return false;
        }

        private static int Edits(string first, string second)
        {
            int[] row = new int[second.Length + 1];
            for (int column = 0; column <= second.Length; column++) row[column] = column;
            for (int line = 1; line <= first.Length; line++)
            {
                int diagonal = row[0];
                row[0] = line;
                for (int column = 1; column <= second.Length; column++)
                {
                    int above = row[column];
                    row[column] = Math.Min(Math.Min(above, row[column - 1]) + 1, diagonal + (first[line - 1] == second[column - 1] ? 0 : 1));
                    diagonal = above;
                }
            }

            return row[second.Length];
        }
    }
}
