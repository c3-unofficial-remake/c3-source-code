// SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
// Copyright (C) C3 contributors

#include "c3luau.h"

#include "lua.h"
#include "luacode.h"
#include "lualib.h"

#include <algorithm>
#include <atomic>
#include <chrono>
#include <clocale>
#include <cstdlib>
#include <initializer_list>
#include <vector>

namespace
{
struct Budget
{
    long long used = 0;
    long long limit = 0;
    // Only a running script is capped: an allocation that fails outside a
    // protected call aborts the process.
    bool enforced = false;
    // Nanoseconds of script time the call has left.
    long long remaining = 0;
    long long slice_end = 0;
    long long limit_end = 0;
    unsigned checks = 0;
    // Interrupt checks the call has run (calls and loop back-edges), and the
    // most it may (0: no step cap).
    long long steps = 0;
    long long step_limit = 0;
    // The slice has ended: every check from here ends it or raises.
    bool ended = false;
    std::atomic<bool> cancelled{false};
    // The host objects the collector has freed, oldest first.
    std::vector<c3luau_object> collected;
    // How many of collected the host has taken.
    size_t taken = 0;
};

long long now()
{
    return std::chrono::duration_cast<std::chrono::nanoseconds>(
        std::chrono::steady_clock::now().time_since_epoch()).count();
}

Budget* budget_of(lua_State* L)
{
    return static_cast<Budget*>(lua_callbacks(L)->userdata);
}

void* allocate(void* data, void* block, size_t old_size, size_t new_size)
{
    Budget* budget = static_cast<Budget*>(data);
    long long grown = static_cast<long long>(new_size) - static_cast<long long>(old_size);
    if (new_size == 0)
    {
        std::free(block);
        budget->used += grown;
        return nullptr;
    }

    if (budget->enforced && budget->limit != 0 && grown > 0 && budget->used + grown > budget->limit)
        return nullptr;
    void* result = std::realloc(block, new_size);
    if (result)
        budget->used += grown;
    return result;
}

// Runs at loop back-edges and calls. A break cannot be caught and leaves the
// thread resumable, so the slice ends there. Where the VM cannot break (a
// metamethod or a callback under a C function) the slice runs on and the
// limit raises instead, which unwinds to where the next check can break.
void interrupt(lua_State* L, int gc)
{
    if (gc >= 0)
        return;
    Budget* budget = budget_of(L);
    if (budget->slice_end == 0)
        return;
    if (budget->cancelled.load(std::memory_order_relaxed))
        luaL_error(L, "the call was cancelled");
    // Past its steps the call ends as it does past its time: a break where
    // it can, else an error at every check from here.
    if (++budget->steps > budget->step_limit && budget->step_limit != 0)
    {
        if (lua_isyieldable(L))
            lua_break(L);
        else
            luaL_error(L, "the script ran past its step budget");
        return;
    }
    long long time = 0;
    if (!budget->ended)
    {
        if ((++budget->checks & 63) != 0)
            return;
        time = now();
        if (time < budget->slice_end)
            return;
        // A script that catches the limit's error where it cannot break must
        // not then run on between two sampled checks.
        budget->ended = true;
    }
    else
        time = now();
    if (lua_isyieldable(L))
        lua_break(L);
    else if (time >= budget->limit_end)
        luaL_error(L, "the script ran past its time budget");
}

int type_of(int type)
{
    switch (type)
    {
    case LUA_TNONE:
    case LUA_TNIL:
        return C3LUAU_NIL;
    case LUA_TBOOLEAN:
        return C3LUAU_BOOLEAN;
    case LUA_TNUMBER:
        return C3LUAU_NUMBER;
    case LUA_TSTRING:
        return C3LUAU_STRING;
    case LUA_TTABLE:
        return C3LUAU_TABLE;
    case LUA_TFUNCTION:
        return C3LUAU_FUNCTION;
    case LUA_TBUFFER:
        return C3LUAU_BUFFER;
    case LUA_TVECTOR:
        return C3LUAU_VECTOR;
    default:
        return C3LUAU_OTHER;
    }
}

const char* const thread_key = "c3luau.thread";

// The tag of a host object's userdata, whose payload is a c3luau_object.
constexpr int object_tag = 1;

// Runs inside a collection step or lua_close, where no Lua call may run: it
// only notes the object for the host to release later.
void collect(lua_State* L, void* object)
{
    try
    {
        budget_of(L)->collected.push_back(*static_cast<c3luau_object*>(object));
    }
    catch (...)
    {
        // Out of memory: the object stays held until the state closes.
    }
}

// The upvalues: the host, its context and the function's number. The cap is
// lifted while the host runs, as it is between resumes, and what the host
// left past it raises here, on Lua's side, once the host has returned.
int call_host(lua_State* L)
{
    c3luau_host host = reinterpret_cast<c3luau_host>(lua_tolightuserdata(L, lua_upvalueindex(1)));
    void* context = lua_tolightuserdata(L, lua_upvalueindex(2));
    int function = static_cast<int>(lua_tointeger(L, lua_upvalueindex(3)));
    Budget* budget = budget_of(L);
    bool enforced = budget->enforced;
    budget->enforced = false;
    int results = host(L, context, function);
    budget->enforced = enforced;
    if (results == C3LUAU_HOST_YIELD)
    {
        if (!lua_isyieldable(L))
            luaL_error(L, "this call waits: it runs only in a thread the host started");
        return lua_yield(L, 0);
    }
    if (results < 0)
        lua_error(L);
    if (enforced && budget->limit != 0 && budget->used > budget->limit)
        luaL_error(L, "not enough memory");
    return results;
}
}

#if !defined(_WIN32)
void c3luau_c_numbers()
{
    std::setlocale(LC_NUMERIC, "C");
}
#endif

lua_State* c3luau_open(long long memory_limit)
{
    Budget* budget = new Budget();
    budget->limit = memory_limit;
    lua_State* L = lua_newstate(allocate, budget);
    if (!L)
    {
        delete budget;
        return nullptr;
    }

    lua_callbacks(L)->userdata = budget;
    lua_callbacks(L)->interrupt = interrupt;
    lua_setuserdatadtor(L, object_tag, collect);
    static const luaL_Reg libraries[] = {
        {"", luaopen_base},
        {LUA_COLIBNAME, luaopen_coroutine},
        {LUA_TABLIBNAME, luaopen_table},
        {LUA_STRLIBNAME, luaopen_string},
        {LUA_MATHLIBNAME, luaopen_math},
        {LUA_UTF8LIBNAME, luaopen_utf8},
        {LUA_BITLIBNAME, luaopen_bit32},
        {LUA_BUFFERLIBNAME, luaopen_buffer},
        {LUA_VECLIBNAME, luaopen_vector},
    };
    for (const luaL_Reg& library : libraries)
    {
        lua_pushcfunction(L, library.func, nullptr);
        lua_pushstring(L, library.name);
        lua_call(L, 1, 0);
    }

    // The environment functions reach a caller's globals and turn the VM's
    // global caches off.
    for (const char* name : {"getfenv", "setfenv"})
    {
        lua_pushnil(L);
        lua_setglobal(L, name);
    }

    return L;
}

void c3luau_close(lua_State* state)
{
    Budget* budget = budget_of(state);
    lua_close(state);
    delete budget;
}

long long c3luau_memory(lua_State* state)
{
    return budget_of(state)->used;
}

void c3luau_sandbox(lua_State* state)
{
    luaL_sandbox(state);
}

lua_State* c3luau_thread(lua_State* state, int sandboxed)
{
    lua_State* thread = lua_newthread(state);
    if (sandboxed)
        luaL_sandboxthread(thread);
    lua_setfield(state, LUA_REGISTRYINDEX, thread_key);
    return thread;
}

int c3luau_load(lua_State* thread, const char* name, const char* source, int size)
{
    size_t bytecode_size = 0;
    char* bytecode = luau_compile(source, static_cast<size_t>(size), nullptr, &bytecode_size);
    int failed = luau_load(thread, name, bytecode, bytecode_size, 0);
    std::free(bytecode);
    return failed;
}

char* c3luau_compile(const char* source, int size, int* bytecode_size)
{
    size_t compiled = 0;
    char* bytecode = luau_compile(source, static_cast<size_t>(size), nullptr, &compiled);
    *bytecode_size = static_cast<int>(compiled);
    return bytecode;
}

void c3luau_free(char* bytecode)
{
    std::free(bytecode);
}

int c3luau_load_bytecode(lua_State* thread, const char* name, const char* bytecode, int size)
{
    return luau_load(thread, name, bytecode, static_cast<size_t>(size), 0);
}

void c3luau_limit(lua_State* thread, double seconds)
{
    budget_of(thread)->remaining = static_cast<long long>(seconds * 1e9);
}

void c3luau_limit_steps(lua_State* thread, long long steps)
{
    Budget* budget = budget_of(thread);
    budget->step_limit = steps;
    budget->steps = 0;
}

long long c3luau_steps(lua_State* state)
{
    return budget_of(state)->steps;
}

void c3luau_cancel(lua_State* state, int cancelled)
{
    budget_of(state)->cancelled.store(cancelled != 0, std::memory_order_relaxed);
}

namespace
{
int resume(lua_State* thread, int arguments, double slice, bool error)
{
    Budget* budget = budget_of(thread);
    long long started = now();
    long long slice_time = static_cast<long long>(slice * 1e9);
    budget->limit_end = started + budget->remaining;
    budget->slice_end = started + (slice_time < budget->remaining ? slice_time : budget->remaining);
    budget->checks = 0;
    budget->ended = false;
    if (budget->cancelled.load(std::memory_order_relaxed))
    {
        lua_pushstring(thread, "the call was cancelled");
        return C3LUAU_FAILED;
    }
    budget->enforced = true;
    int status = error ? lua_resumeerror(thread, nullptr) : lua_resume(thread, nullptr, arguments);
    budget->enforced = false;
    budget->slice_end = 0;
    budget->remaining -= now() - started;
    switch (status)
    {
    case LUA_OK:
        return C3LUAU_DONE;
    case LUA_YIELD:
        return C3LUAU_YIELDED;
    case LUA_BREAK:
        return budget->remaining > 0 && (budget->step_limit == 0 || budget->steps <= budget->step_limit)
            ? C3LUAU_SLICED : C3LUAU_OVER;
    default:
        return C3LUAU_FAILED;
    }
}
}

int c3luau_resume(lua_State* thread, int arguments, double slice)
{
    return resume(thread, arguments, slice, false);
}

int c3luau_resume_error(lua_State* thread, double slice)
{
    return resume(thread, 0, slice, true);
}

lua_State* c3luau_newthread(lua_State* thread)
{
    return lua_newthread(thread);
}

int c3luau_isyieldable(lua_State* thread)
{
    return lua_isyieldable(thread);
}

void c3luau_setmetatable(lua_State* thread, int index)
{
    lua_setmetatable(thread, index);
}

const char* c3luau_trace(lua_State* thread)
{
    return lua_debugtrace(thread);
}

void c3luau_reset(lua_State* thread)
{
    lua_resetthread(thread);
    lua_gc(thread, LUA_GCCOLLECT, 0);
}

int c3luau_gettop(lua_State* thread) { return lua_gettop(thread); }
void c3luau_settop(lua_State* thread, int index) { lua_settop(thread, index); }
int c3luau_checkstack(lua_State* thread, int extra) { return lua_checkstack(thread, extra); }
void c3luau_pushvalue(lua_State* thread, int index) { lua_pushvalue(thread, index); }
int c3luau_type(lua_State* thread, int index) { return type_of(lua_type(thread, index)); }
int c3luau_toboolean(lua_State* thread, int index) { return lua_toboolean(thread, index); }
double c3luau_tonumber(lua_State* thread, int index) { return lua_tonumber(thread, index); }

const char* c3luau_tostring(lua_State* thread, int index, int* length)
{
    // lua_tolstring would turn a number into a string in place.
    if (lua_type(thread, index) != LUA_TSTRING)
        return nullptr;
    size_t size = 0;
    const char* bytes = lua_tolstring(thread, index, &size);
    *length = static_cast<int>(size);
    return bytes;
}

int c3luau_length(lua_State* thread, int index) { return lua_objlen(thread, index); }
int c3luau_next(lua_State* thread, int index) { return lua_next(thread, index); }

void c3luau_pushnil(lua_State* thread) { lua_pushnil(thread); }
void c3luau_pushboolean(lua_State* thread, int value) { lua_pushboolean(thread, value); }
void c3luau_pushnumber(lua_State* thread, double value) { lua_pushnumber(thread, value); }
void c3luau_pushstring(lua_State* thread, const char* bytes, int length)
{
    lua_pushlstring(thread, bytes, static_cast<size_t>(length));
}
void c3luau_createtable(lua_State* thread, int array, int fields) { lua_createtable(thread, array, fields); }
void c3luau_setreadonly(lua_State* thread, int index, int readonly) { lua_setreadonly(thread, index, readonly); }

void c3luau_pushhost(lua_State* thread, c3luau_host host, void* context, int function)
{
    lua_pushlightuserdata(thread, reinterpret_cast<void*>(host));
    lua_pushlightuserdata(thread, context);
    lua_pushinteger(thread, function);
    lua_pushcclosure(thread, call_host, "c3", 3);
}

void* c3luau_newbuffer(lua_State* thread, int size)
{
    return lua_newbuffer(thread, static_cast<size_t>(size < 0 ? 0 : size));
}

void* c3luau_tobuffer(lua_State* thread, int index, int* size)
{
    size_t length = 0;
    void* bytes = lua_tobuffer(thread, index, &length);
    *size = bytes ? static_cast<int>(length) : 0;
    return bytes;
}

void c3luau_pushobject(lua_State* thread, int kind, long long key)
{
    *static_cast<c3luau_object*>(lua_newuserdatatagged(thread, sizeof(c3luau_object), object_tag)) = {key, kind};
}

long long c3luau_toobject(lua_State* thread, int index, int kind)
{
    auto* object = static_cast<c3luau_object*>(lua_touserdatatagged(thread, index, object_tag));
    return object && object->kind == kind ? object->key : 0;
}

int c3luau_collected(lua_State* state, c3luau_object* objects, int capacity)
{
    Budget* budget = budget_of(state);
    size_t left = budget->collected.size() - budget->taken;
    int count = left < static_cast<size_t>(capacity < 0 ? 0 : capacity) ? static_cast<int>(left) : capacity;
    std::copy_n(budget->collected.begin() + static_cast<ptrdiff_t>(budget->taken), count, objects);
    budget->taken += static_cast<size_t>(count);
    if (budget->taken == budget->collected.size())
    {
        budget->collected.clear();
        budget->taken = 0;
    }
    return count;
}

void c3luau_step(lua_State* thread, int kilobytes)
{
    if (kilobytes > 0)
        lua_gc(thread, LUA_GCSTEP, kilobytes);
}

void c3luau_pushvector(lua_State* thread, float x, float y, float z) { lua_pushvector(thread, x, y, z); }

int c3luau_tovector(lua_State* thread, int index, float* xyz)
{
    const float* vector = lua_tovector(thread, index);
    if (!vector)
        return 0;
    xyz[0] = vector[0];
    xyz[1] = vector[1];
    xyz[2] = vector[2];
    return 1;
}

void c3luau_getfield(lua_State* thread, int index, const char* name) { lua_rawgetfield(thread, index, name); }
void c3luau_setfield(lua_State* thread, int index, const char* name) { lua_rawsetfield(thread, index, name); }
void c3luau_geti(lua_State* thread, int index, int position) { lua_rawgeti(thread, index, position); }
void c3luau_seti(lua_State* thread, int index, int position) { lua_rawseti(thread, index, position); }
void c3luau_get(lua_State* thread, int index) { lua_rawget(thread, index); }
void c3luau_set(lua_State* thread, int index) { lua_rawset(thread, index); }
// Not raw: a sandboxed thread's globals fall back to the state's through an
// index table, which runs no script.
void c3luau_getglobal(lua_State* thread, const char* name) { lua_getglobal(thread, name); }
void c3luau_setglobal(lua_State* thread, const char* name) { lua_setglobal(thread, name); }

int c3luau_ref(lua_State* thread, int index) { return lua_ref(thread, index); }
void c3luau_unref(lua_State* thread, int reference) { lua_unref(thread, reference); }
void c3luau_pushref(lua_State* thread, int reference) { lua_getref(thread, reference); }
