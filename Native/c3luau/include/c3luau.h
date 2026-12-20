// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

// c3luau: Luau states for host-driven scripts.
//
// A state runs its scripts on one thread, as a coroutine the host resumes. A
// script reaches the host by yielding, and the next resume carries the answer,
// or through a host function: a native closure that calls a host callback in
// place (c3luau_pushhost). Two bounds live here because only the VM can hold
// them: a byte cap in the allocator, enforced while a script runs (host calls
// between resumes and host functions allocate freely, and a host function's
// excess raises once it returns), and a time budget in the interrupt, which
// ends a resume at its slice and the call at its limit.
//
// Scripts get base, coroutine, table, string, math, utf8, bit32, buffer and
// vector: no io, os, debug, loading of code, or environment access.
//
// The stack functions are Lua's own, minus metamethods: they never run script
// code. A host that breaks their contract (a write to a read-only table, an
// index past the stack) aborts the process, as in Lua. A state belongs to one
// OS thread at a time.
#ifndef C3LUAU_H
#define C3LUAU_H

#if defined(_WIN32)
#define C3LUAU_API __declspec(dllexport)
#else
#define C3LUAU_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct lua_State lua_State;

enum c3luau_status
{
    // The call returned; its results are the stack.
    C3LUAU_DONE = 0,
    // The script yielded; the yielded values are the stack. Replace them with
    // the answer and resume with its count.
    C3LUAU_YIELDED = 1,
    // The slice ended; resume with no arguments to continue.
    C3LUAU_SLICED = 2,
    // The call ran past its limit and is over.
    C3LUAU_OVER = 3,
    // The call raised; the message is on top of the stack.
    C3LUAU_FAILED = 4
};

enum c3luau_type
{
    C3LUAU_NIL = 0,
    C3LUAU_BOOLEAN = 1,
    C3LUAU_NUMBER = 2,
    C3LUAU_STRING = 3,
    C3LUAU_TABLE = 4,
    C3LUAU_FUNCTION = 5,
    C3LUAU_OTHER = 6,
    C3LUAU_BUFFER = 7,
    C3LUAU_VECTOR = 8
};

// What a host function returns when it failed: its message is on top of the
// stack, and the closure raises it as a Lua error once the host has returned.
#define C3LUAU_HOST_FAILED (-1)

// What a host function returns to suspend the thread that called it: the
// resume that started the thread returns C3LUAU_YIELDED, and the host later
// resumes it with the call's results (c3luau_resume) or raises its failure
// at the call (c3luau_resume_error). A thread that cannot yield raises.
#define C3LUAU_HOST_YIELD (-2)

// A host function: called with the thread the script runs on, the context
// and the number it was pushed with. Returns the count of its results, on
// top of the stack, or C3LUAU_HOST_FAILED. It must not raise: no Lua error
// or host exception may unwind through it.
typedef int (*c3luau_host)(lua_State* thread, void* context, int function);

#if !defined(_WIN32)
// Luau reads and prints numbers through strtod and printf, which follow the C
// numeric locale, and a host runtime may set that from the environment (IL2CPP
// does): under a comma-decimal locale 0.1 is malformed. Sets the process's
// numeric locale to C; call once from the main thread, before any state. On
// Windows the library's static CRT keeps a C locale of its own.
C3LUAU_API void c3luau_c_numbers(void);
#endif

// A state whose scripts hold at most memory_limit bytes (0: no cap), or null.
C3LUAU_API lua_State* c3luau_open(long long memory_limit);
C3LUAU_API void c3luau_close(lua_State* state);
// Bytes the state holds now.
C3LUAU_API long long c3luau_memory(lua_State* state);
// Makes the globals and libraries read-only. Threads made afterwards with
// sandboxed set keep a script's own globals in a table over them.
C3LUAU_API void c3luau_sandbox(lua_State* state);
// The state's thread, replacing the previous one: every function below takes
// it. Values the host holds by reference survive the replacement.
C3LUAU_API lua_State* c3luau_thread(lua_State* state, int sandboxed);

// Compiles a chunk and pushes its function; on failure returns nonzero and
// pushes the message. The name is what errors and stacks show.
C3LUAU_API int c3luau_load(lua_State* thread, const char* name, const char* source, int size);
// Compiles a chunk to bytecode, which c3luau_load_bytecode loads into any
// state; a chunk that does not compile gives bytecode that fails to load
// with its message. Free it with c3luau_free.
C3LUAU_API char* c3luau_compile(const char* source, int size, int* bytecode_size);
C3LUAU_API void c3luau_free(char* bytecode);
// Loads compiled bytecode as c3luau_load loads a chunk.
C3LUAU_API int c3luau_load_bytecode(lua_State* thread, const char* name, const char* bytecode, int size);
// Seconds of script time the next call may take across all its resumes.
C3LUAU_API void c3luau_limit(lua_State* thread, double seconds);
// Interrupt checks (calls and loop back-edges) the next call may run across
// all its resumes, 0 for no cap; restarts the count c3luau_steps reads.
C3LUAU_API void c3luau_limit_steps(lua_State* thread, long long steps);
// The checks the current or last call ran.
C3LUAU_API long long c3luau_steps(lua_State* state);
// Set from any thread: the running call raises at its next interrupt check,
// and every call raises at once until it is cleared.
C3LUAU_API void c3luau_cancel(lua_State* state, int cancelled);
// Starts the function under its arguments on the stack, or continues the
// call, for at most slice seconds. Returns a c3luau_status.
C3LUAU_API int c3luau_resume(lua_State* thread, int arguments, double slice);
// Resumes a suspended thread by raising the message on top of its stack at
// the call that suspended it; returns as c3luau_resume does.
C3LUAU_API int c3luau_resume_error(lua_State* thread, double slice);
// A new thread of the thread's state, pushed onto the thread's stack: the
// caller keeps it alive by a reference.
C3LUAU_API lua_State* c3luau_newthread(lua_State* thread);
// Whether the running thread may yield here: not inside native code that
// called the script back (a library callback, a metamethod).
C3LUAU_API int c3luau_isyieldable(lua_State* thread);
// Pops a table and sets it as the metatable of the value at index.
C3LUAU_API void c3luau_setmetatable(lua_State* thread, int index);
// The Lua stack of the call that just failed or ran over; valid until reset.
C3LUAU_API const char* c3luau_trace(lua_State* thread);
// Drops a failed, over or unfinished call and collects what it held. The
// thread's globals stay.
C3LUAU_API void c3luau_reset(lua_State* thread);

C3LUAU_API int c3luau_gettop(lua_State* thread);
C3LUAU_API void c3luau_settop(lua_State* thread, int index);
C3LUAU_API int c3luau_checkstack(lua_State* thread, int extra);
C3LUAU_API void c3luau_pushvalue(lua_State* thread, int index);
// A c3luau_type.
C3LUAU_API int c3luau_type(lua_State* thread, int index);
C3LUAU_API int c3luau_toboolean(lua_State* thread, int index);
C3LUAU_API double c3luau_tonumber(lua_State* thread, int index);
// The bytes of a string, valid while it stays on the stack; null for any
// other type.
C3LUAU_API const char* c3luau_tostring(lua_State* thread, int index, int* length);
C3LUAU_API int c3luau_length(lua_State* thread, int index);
C3LUAU_API int c3luau_next(lua_State* thread, int index);

C3LUAU_API void c3luau_pushnil(lua_State* thread);
C3LUAU_API void c3luau_pushboolean(lua_State* thread, int value);
C3LUAU_API void c3luau_pushnumber(lua_State* thread, double value);
C3LUAU_API void c3luau_pushstring(lua_State* thread, const char* bytes, int length);
C3LUAU_API void c3luau_createtable(lua_State* thread, int array, int fields);
C3LUAU_API void c3luau_setreadonly(lua_State* thread, int index, int readonly);
// Pushes a function that calls host(thread, context, function) without
// yielding, from any coroutine of the state.
C3LUAU_API void c3luau_pushhost(lua_State* thread, c3luau_host host, void* context, int function);
// Pushes a zeroed buffer of size bytes and returns its bytes, valid while the
// buffer lives.
C3LUAU_API void* c3luau_newbuffer(lua_State* thread, int size);
// The bytes of a buffer, valid while it stays on the stack; null for any
// other type.
C3LUAU_API void* c3luau_tobuffer(lua_State* thread, int index, int* size);
// A host object as a script holds it: a userdata of the host's kind and key.
typedef struct c3luau_object
{
    long long key;
    int kind;
} c3luau_object;

// Pushes a host object, which c3luau_setmetatable may give methods. Once the
// collector frees it, or the state closes, it waits in c3luau_collected for
// the host to release what it named: the collector never calls the host.
C3LUAU_API void c3luau_pushobject(lua_State* thread, int kind, long long key);
// The key of the host object of kind at index; 0 for any other value.
C3LUAU_API long long c3luau_toobject(lua_State* thread, int index, int kind);
// Moves at most capacity collected host objects into objects, oldest first,
// and returns how many it moved.
C3LUAU_API int c3luau_collected(lua_State* state, c3luau_object* objects, int capacity);
// Runs the collector as far as allocating kilobytes would: what a host
// object holds outside the state, which the collector cannot see, paces it.
// The collector may free host objects, which only queue for
// c3luau_collected; it runs no script code.
C3LUAU_API void c3luau_step(lua_State* thread, int kilobytes);
C3LUAU_API void c3luau_pushvector(lua_State* thread, float x, float y, float z);
// Writes a vector's three components to xyz and returns 1; 0 for any other
// type.
C3LUAU_API int c3luau_tovector(lua_State* thread, int index, float* xyz);

C3LUAU_API void c3luau_getfield(lua_State* thread, int index, const char* name);
C3LUAU_API void c3luau_setfield(lua_State* thread, int index, const char* name);
C3LUAU_API void c3luau_geti(lua_State* thread, int index, int position);
C3LUAU_API void c3luau_seti(lua_State* thread, int index, int position);
C3LUAU_API void c3luau_get(lua_State* thread, int index);
C3LUAU_API void c3luau_set(lua_State* thread, int index);
// A global as the thread's scripts see it.
C3LUAU_API void c3luau_getglobal(lua_State* thread, const char* name);
C3LUAU_API void c3luau_setglobal(lua_State* thread, const char* name);

// Keeps a value alive for the host until unref; pushref pushes it.
C3LUAU_API int c3luau_ref(lua_State* thread, int index);
C3LUAU_API void c3luau_unref(lua_State* thread, int reference);
C3LUAU_API void c3luau_pushref(lua_State* thread, int reference);

#ifdef __cplusplus
}
#endif

#endif
