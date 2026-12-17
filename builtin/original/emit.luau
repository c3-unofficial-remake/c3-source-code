--!nonstrict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Emits Lua from the original's script language, with a light static type
-- pass.
--
-- Runtime model (runtime.luau):
--   Integer/Float/Boolean/String/Pointer -> Lua number/number/boolean/string/number
--   records and classes                  -> tables with a per-type metatable (lazy fields)
--   static arrays                         -> tables with a per-descriptor metatable (lazy elements)
--   scalar var parameters                 -> returned after Result and written back by the caller
--   Float                                 -> rounded to IEEE single after each float operation and store
local RT = require "@original/runtime"
local f32 = RT.f32

local M = {}

local INT = { k = "int" }
local FLOAT = { k = "float" }
local BOOL = { k = "bool" }
local STR = { k = "str" }
local PTR = { k = "ptr" }
local UNK = { k = "unk" }

local SCALAR_NAMES = {
   integer = INT,
   byte = INT,
   word = INT,
   cardinal = INT,
   int64 = INT,
   longint = INT,
   shortint = INT,
   smallint = INT,
   longword = INT,
   dword = INT,
   float = FLOAT,
   double = FLOAT,
   single = FLOAT,
   real = FLOAT,
   extended = FLOAT,
   boolean = BOOL,
   string = STR,
   char = STR,
   ansistring = STR,
   widestring = STR,
   ansichar = STR,
   pointer = PTR,
   variant = UNK,
}

local LUA_KW = {}
for w in
   ("and break do else elseif end false for function if in local nil not or repeat return then true until while"):gmatch "%S+"
do
   LUA_KW[w] = true
end

-- A name as Lua spells it: the declaration's own casing, clear of Lua's
-- keywords and of the names the emitted code uses itself.
local function luaname(name)
   if LUA_KW[name] or name:sub(1, 2) == "__" or name == "Result" or name:lower() == "self" then
      return name .. "_"
   end
   return name
end
local function fieldkey(name)
   if LUA_KW[name] then
      return '["' .. name .. '"]'
   end
   return "." .. name
end

local function isnum(t)
   return t.k == "int" or t.k == "float"
end
local function isagg(t)
   return t.k == "rec" or t.k == "arr"
end

-- A negative number is parenthesized: "-" before it would start a comment.
local function lualit(v)
   local tv = type(v)
   if tv == "string" then
      return (string.format("%q", v):gsub("\\\n", "\\n"))
   end
   if tv == "boolean" then
      return tostring(v)
   end
   if v ~= v then
      return "(0/0)"
   end
   if v == math.huge then
      return "math.huge"
   end
   if v == -math.huge then
      return "(-math.huge)"
   end
   local s = string.format("%.17g", v)
   if v < 0 then
      return "(" .. s .. ")"
   end
   return s
end

-- Compiler ------------------------------------------------------------
local Comp = {}
local rtlCall, assignsVar
Comp.__index = Comp

function M.new(builtins)
   local c = setmetatable({}, Comp)
   c.consts = {} -- l -> {v, t}
   c.types = {} -- l -> type
   c.globals = {} -- l -> {t}
   c.routines = {} -- l -> sig
   c.builtins = builtins or {}
   c.arrdescs = {} -- interned array descriptors
   c.arrdesckey = {}
   c.tmp = 0
   c.loops = {} -- the loops around the statement being emitted
   return c
end

-- Constants -----------------------------------------------------------
function Comp:constLookup(l, scope)
   local s = scope
   while s do
      local v = s.vars[l]
      if v then
         if v.kind == "const" and v.v ~= nil then
            return v.v, v.t
         end
         return nil
      end
      s = s.parent
   end
   if scope and scope.cls then
      local cc = scope.cls.consts[l]
      if cc then
         return cc.v, cc.t
      end
   end
   local g = self.consts[l]
   if g then
      return g.v, g.t
   end
   if l == "true" then
      return true, BOOL
   end
   if l == "false" then
      return false, BOOL
   end
   return nil
end

function Comp:constEval(e, scope)
   local k = e.k
   if k == "num" then
      if e.float then
         return f32(e.v), FLOAT
      end
      return e.v, INT
   elseif k == "str" then
      return e.v, STR
   elseif k == "paren" then
      return self:constEval(e.e, scope)
   elseif k == "id" then
      return self:constLookup(e.l, scope)
   elseif k == "un" then
      local v, t = self:constEval(e.a, scope)
      if v == nil then
         return nil
      end
      if e.op == "-" then
         return -v, t
      end
      if e.op == "not" then
         if t == BOOL then
            return not v, BOOL
         else
            return -1 - v, INT
         end
      end
   elseif k == "bin" then
      local a, ta = self:constEval(e.a, scope)
      if a == nil then
         return nil
      end
      local b, tb = self:constEval(e.b, scope)
      if b == nil then
         return nil
      end
      local op = e.op
      local fl = ta == FLOAT or tb == FLOAT
      if op == "+" then
         if ta == STR or tb == STR then
            return RT.tostr(a) .. RT.tostr(b), STR
         end
         if fl then
            return f32(a + b), FLOAT
         end
         return a + b, INT
      elseif op == "-" then
         if fl then
            return f32(a - b), FLOAT
         end
         return a - b, INT
      elseif op == "*" then
         if fl then
            return f32(a * b), FLOAT
         end
         return a * b, INT
      elseif op == "/" then
         return f32(a / b), FLOAT
      elseif op == "div" then
         return RT.idiv(a, b), INT
      elseif op == "mod" then
         return math.fmod(a, b), INT
      elseif op == "shl" then
         return RT.shl(a, b), INT
      elseif op == "shr" then
         return RT.shr(a, b), INT
      elseif op == "and" then
         if ta == BOOL then
            return a and b, BOOL
         end
         return RT.band(a, b), INT
      elseif op == "or" then
         if ta == BOOL then
            return a or b, BOOL
         end
         return RT.bor(a, b), INT
      elseif op == "xor" then
         if ta == BOOL then
            return a ~= b, BOOL
         end
         return RT.bxor(a, b), INT
      elseif op == "=" then
         return a == b, BOOL
      elseif op == "<>" then
         return a ~= b, BOOL
      elseif op == "<" then
         return a < b, BOOL
      elseif op == ">" then
         return a > b, BOOL
      elseif op == "<=" then
         return a <= b, BOOL
      elseif op == ">=" then
         return a >= b, BOOL
      end
   elseif k == "call" and e.fn.k == "id" then
      local l = e.fn.l
      if l == "sizeof" then
         return 4, INT
      end
      local args = {}
      for i, a in ipairs(e.args) do
         local v = self:constEval(a, scope)
         if v == nil then
            return nil
         end
         args[i] = v
      end
      if l == "round" and #args == 1 then
         return math.floor(args[1] + 0.5), INT
      end
      if l == "trunc" and #args == 1 then
         return RT.toint(args[1]), INT
      end
      if l == "integer" and #args == 1 then
         return args[1], INT
      end
      if l == "chr" and #args == 1 then
         return string.char(args[1]), STR
      end
      if l == "ord" and #args == 1 then
         return string.byte(args[1]), INT
      end
   end
   return nil
end

-- Types ---------------------------------------------------------------
function Comp:resolveType(ta, scope)
   if ta == nil then
      return UNK
   end
   if ta.k == "named" then
      local s = SCALAR_NAMES[ta.l]
      if s then
         return s
      end
      local t = self.types[ta.l]
      if t then
         if t.k == "alias" then
            if not t.resolved then
               t.resolved = UNK
               t.resolved = self:resolveType(t.ast, nil)
            end
            return t.resolved
         end
         return t
      end
      return UNK
   elseif ta.k == "array" then
      if ta.dynamic then
         return { k = "arr", lo = 0, hi = -1, el = self:resolveType(ta.el, scope), dynamic = true }
      end
      local lo = self:constEval(ta.lo, scope)
      local hi = self:constEval(ta.hi, scope)
      if lo == nil or hi == nil then
         lo, hi = lo or 0, hi or -1
      end
      return { k = "arr", lo = lo, hi = hi, el = self:resolveType(ta.el, scope) }
   end
   return UNK
end

function Comp:fieldType(rec, l)
   local f = rec.fields[l]
   if not f then
      return nil
   end
   if not f.t then
      f.t = UNK
      f.t = self:resolveType(f.ast, rec.scope)
   end
   return f.t
end

-- Lua expression for a runtime descriptor of a type.
function Comp:desc(t)
   local k = t.k
   if k == "int" then
      return '"i"'
   elseif k == "float" then
      return '"f"'
   elseif k == "bool" then
      return '"b"'
   elseif k == "str" then
      return '"s"'
   elseif k == "ptr" then
      return '"p"'
   elseif k == "unk" then
      return '"u"'
   elseif k == "rec" then
      return "__T." .. luaname(t.name)
   elseif k == "arr" then
      local eld = self:desc(t.el)
      local key = t.lo .. ":" .. t.hi .. ":" .. eld
      local idx = self.arrdesckey[key]
      if not idx then
         idx = #self.arrdescs + 1
         self.arrdescs[idx] = { lo = t.lo, hi = t.hi, el = eld }
         self.arrdesckey[key] = idx
      end
      return "__A[" .. idx .. "]"
   end
   return '"u"'
end

function Comp:defaultValue(t)
   local k = t.k
   if k == "int" or k == "ptr" then
      return "0"
   elseif k == "float" then
      return "0"
   elseif k == "bool" then
      return "false"
   elseif k == "str" then
      return '""'
   elseif k == "unk" then
      return "0"
   end
   return "__RT.new(" .. self:desc(t) .. ")"
end

-- Declarations pass ------------------------------------------------------
function Comp:sigFrom(r, cls, scope)
   local sig = { name = r.name, l = r.l, params = {}, cls = cls, ast = r }
   for _, p in ipairs(r.params) do
      sig.params[#sig.params + 1] =
         { name = p.name, l = p.l, mode = p.mode, tast = p.type, default = p.default }
   end
   sig.retast = r.ret
   sig.isfunc = r.kind == "function"
   sig.scope = scope
   return sig
end

function Comp:sigResolve(sig)
   if sig.resolved then
      return sig
   end
   sig.resolved = true
   sig.retvars = {}
   for i, p in ipairs(sig.params) do
      p.t = self:resolveType(p.tast, sig.scope)
      if p.mode == "var" and not isagg(p.t) then
         sig.retvars[#sig.retvars + 1] = i
      end
   end
   sig.ret = sig.isfunc and self:resolveType(sig.retast, sig.scope) or nil
   return sig
end

function Comp:declareClass(item)
   local rec = {
      k = "rec",
      name = item.name,
      l = item.l,
      fields = {},
      order = {},
      methods = {},
      consts = {},
      ast = item,
      defaults = {},
   }
   self.types[item.l] = rec
   return rec
end

function Comp:fillClass(rec)
   local item = rec.ast
   local cscope = { vars = {}, cls = rec }
   rec.scope = cscope
   for _, c in ipairs(item.consts) do
      local v, t = self:constEval(c.e, cscope)
      rec.consts[c.l] = { v = v, t = t or UNK, ast = c }
   end
   for _, f in ipairs(item.fields) do
      for _, nm in ipairs(f.names) do
         rec.fields[nm.l] = { ast = f.type, name = nm.name, init = f.init }
         rec.order[#rec.order + 1] = nm.l
      end
   end
   for _, m in ipairs(item.methods) do
      local sig = self:sigFrom(m, rec, cscope)
      sig.kind = m.method
      if m.method == "constructor" then
         rec.ctor = sig
      elseif m.method == "destructor" then
         rec.dtor = sig
      else
         rec.methods[m.l] = sig
      end
   end
end

-- Register types from the script constants file ("Name : struct.begin
-- field = Type[n]").
function Comp:declareRegister(name, fields)
   local l = name:lower()
   local rec = {
      k = "rec",
      name = name,
      l = l,
      fields = {},
      order = {},
      methods = {},
      consts = {},
      defaults = {},
      scope = { vars = {} },
   }
   for _, f in ipairs(fields) do
      rec.fields[f.l] = { ast = f.tast, name = f.name }
      rec.order[#rec.order + 1] = f.l
   end
   self.types[l] = rec
end

-- Renames a type a routine declares, and every use of it in the routine.
local function renameType(routine, l, name)
   local function walk(n)
      if type(n) ~= "table" then
         return
      end
      if (n.k == "named" or n.k == "id" or n.k == "class") and n.l == l then
         n.l = string.lower(name)
         n.name = name
      end
      for k, v in pairs(n) do
         if type(v) == "table" and k ~= "line" then
            walk(v)
         end
      end
   end
   walk(routine)
end

-- Types are declared globally, including the ones declared inside routine
-- bodies, as TUpgStruct is. Two routines may declare a type of one name
-- each, so a later one is renamed in its routine.
function Comp:declareUnit(unit)
   unit.nestedClasses = {}
   local function walk(n, routine)
      if type(n) ~= "table" then
         return
      end
      if n.k == "class" then
         if routine and self.types[n.l] then
            local name, at = n.name, 2
            while self.types[string.lower(name .. "_" .. at)] do
               at = at + 1
            end
            renameType(routine, n.l, name .. "_" .. at)
         end
         self:declareClass(n)
         if routine then
            unit.nestedClasses[#unit.nestedClasses + 1] = n
         end
         return
      elseif n.k == "typealias" then
         self.types[n.l] = { k = "alias", ast = n.type }
         return
      end
      for k, v in pairs(n) do
         if type(v) == "table" and k ~= "line" then
            walk(v, n.k == "routine" and n or routine)
         end
      end
   end
   for _, it in ipairs(unit.items) do
      walk(it, nil)
   end
end

function Comp:declareUnit2(unit)
   for _, it in ipairs(unit.items) do
      local k = it.k
      if k == "routine" then
         if not it.forward or not self.routines[it.l] then
            local sig = self:sigFrom(it, nil, nil)
            sig.unit = unit.name
            self.routines[it.l] = sig
         end
      elseif k == "global" or (k == "var" and it.top) then
         for _, nm in ipairs(it.names) do
            self.globals[nm.l] = { tast = it.type, name = nm.name, init = it.init }
         end
      elseif k == "const" and it.top then
         local v, t = self:constEval(it.e, nil)
         self.consts[it.l] = { v = v, t = t or UNK, rt = v == nil, name = it.name }
      end
   end
end

-- The script language's names are case-insensitive: a name is looked up by its lowered
-- key and emitted as its declaration spells it.
function Comp:gname(l)
   local d = self.globals[l] or self.routines[l] or self.consts[l]
   return "__G." .. luaname(d and d.name or l)
end
local function fieldof(rec, l)
   local f = rec.fields[l]
   return fieldkey(f and f.name or l)
end
local function methodof(rec, l)
   local m = rec.methods[l]
   -- An operator method has a key of the parser's, not a name.
   local name = l:sub(1, 2) ~= "__" and m and m.name or l
   return "__T." .. luaname(rec.name) .. ".m." .. luaname(name)
end

function Comp:globalType(l)
   local g = self.globals[l]
   if not g then
      return nil
   end
   if not g.t then
      g.t = UNK
      g.t = self:resolveType(g.tast, nil)
   end
   return g.t
end

-- Emission ---------------------------------------------------------------
local Buf = {}
Buf.__index = Buf
local function newbuf()
   return setmetatable({ lines = {}, ind = 0 }, Buf)
end
function Buf:add(s)
   self.lines[#self.lines + 1] = string.rep("  ", self.ind) .. s
end
function Buf:indent()
   self.ind = self.ind + 1
end
function Buf:dedent()
   self.ind = self.ind - 1
end
function Buf:text()
   return table.concat(self.lines, "\n")
end

local EmitError = {}
local function eerr(e, msg)
   error(setmetatable({ msg = msg, line = e and e.line }, EmitError), 0)
end

function Comp:newtmp()
   self.tmp = self.tmp + 1
   return "__t" .. self.tmp
end

function Comp:lookup(l, scope)
   local s = scope
   while s do
      local v = s.vars[l]
      if v then
         return v, s
      end
      s = s.parent
   end
   return nil
end

-- Find the class context (method) visible from scope.
local function clsOf(scope)
   local s = scope
   while s do
      if s.cls then
         return s.cls
      end
      s = s.parent
   end
   return nil
end
local function fnOf(scope)
   local s = scope
   while s do
      if s.fn then
         return s.fn
      end
      s = s.parent
   end
   return nil
end

-- Resolve an identifier to a descriptor:
-- {kind = 'local'|'const'|'routine'|'field'|'method'|'global'|'gconst'|'type'|'builtin'|'result'|'bool'}
function Comp:resolve(l, scope)
   local v = self:lookup(l, scope)
   if v then
      return v
   end
   local fn = fnOf(scope)
   if l == "result" and fn and fn.isfunc then
      return { kind = "result", t = fn.ret, lua = fn.resultLua }
   end
   -- function name used as its result variable
   local f = fn
   while f do
      if f.isfunc and f.l == l then
         return { kind = "result", t = f.ret, lua = f.resultLua, fnname = true }
      end
      f = f.parentfn
   end
   local cls = clsOf(scope)
   if cls then
      if l == "self" then
         return { kind = "local", lua = "self", t = cls }
      end
      if cls.fields[l] then
         return { kind = "field", t = self:fieldType(cls, l), lua = "self" .. fieldof(cls, l) }
      end
      if cls.methods[l] then
         return { kind = "method", sig = cls.methods[l], cls = cls }
      end
      if cls.consts[l] then
         local cc = cls.consts[l]
         if cc.v ~= nil then
            return { kind = "const", v = cc.v, t = cc.t }
         end
      end
   end
   if l == "true" then
      return { kind = "const", v = true, t = BOOL }
   end
   if l == "false" then
      return { kind = "const", v = false, t = BOOL }
   end
   local gc = self.consts[l]
   if gc then
      if gc.v ~= nil then
         return { kind = "const", v = gc.v, t = gc.t }
      end
      return { kind = "global", lua = self:gname(l), t = gc.t }
   end
   if self.globals[l] then
      return { kind = "global", lua = self:gname(l), t = self:globalType(l) }
   end
   if self.routines[l] then
      return { kind = "routine", sig = self.routines[l], lua = self:gname(l) }
   end
   if SCALAR_NAMES[l] or self.types[l] then
      return { kind = "type", l = l }
   end
   local b = self.builtins[l]
   return { kind = "builtin", l = l, b = b }
end

local function btype(name)
   if name == "int" then
      return INT
   elseif name == "float" then
      return FLOAT
   elseif name == "bool" then
      return BOOL
   elseif name == "str" then
      return STR
   elseif name == "ptr" then
      return PTR
   end
   return UNK
end

-- Expressions return code, type.
function Comp:expr(e, scope)
   local k = e.k
   if k == "num" then
      if e.float then
         return lualit(f32(e.v)), FLOAT
      end
      return lualit(e.v), INT
   elseif k == "str" then
      return lualit(e.v), STR
   elseif k == "nil" then
      return "0", PTR
   elseif k == "paren" then
      local c, t = self:expr(e.e, scope)
      return "(" .. c .. ")", t
   elseif k == "assignexpr" then
      self:newtmp()
      local b = newbuf()
      self:assign(b, e.lhs, e.rhs, scope)
      local lv, t = self:expr(e.lhs, scope)
      return "(function() " .. table.concat(b.lines, " ") .. " return " .. lv .. " end)()", t
   elseif k == "id" then
      local r = self:resolve(e.l, scope)
      local kind = r.kind
      if kind == "local" and r.sig then
         return self:call(e, e, {}, scope)
      end
      if kind == "local" or kind == "field" or kind == "global" or kind == "result" then
         return r.lua, r.t or UNK
      elseif kind == "const" then
         return lualit(r.v), r.t
      elseif kind == "routine" or kind == "method" or kind == "builtin" then
         return self:call(e, e, {}, scope)
      elseif kind == "type" then
         eerr(e, "type used as value: " .. e.name)
      end
      eerr(e, "unhandled id kind " .. tostring(kind))
   elseif k == "field" then
      local oc, ot = self:expr(e.obj, scope)
      if ot.k == "rec" then
         local ft = self:fieldType(ot, e.l)
         if ft then
            return oc .. fieldof(ot, e.l), ft
         end
         if ot.methods[e.l] then
            return self:call(e, e, {}, scope)
         end
         eerr(e, "no field " .. e.name .. " in " .. ot.name)
      end
      return "__RT.dfield(" .. oc .. ", " .. lualit(e.l) .. ")", UNK
   elseif k == "index" then
      local oc, ot = self:expr(e.obj, scope)
      local ic = self:expr(e.idx, scope)
      if ot.k == "arr" then
         return oc .. "[" .. ic .. "]", ot.el
      end
      if ot.k == "str" then
         return "__RT.sidx(" .. oc .. ", " .. ic .. ")", STR
      end
      return "__RT.idx(" .. oc .. ", " .. ic .. ")", UNK
   elseif k == "call" then
      return self:call(e, e.fn, e.args, scope)
   elseif k == "un" then
      local c, t = self:expr(e.a, scope)
      if e.op == "-" then
         return "(-" .. c .. ")", t
      end
      if e.op == "not" then
         if t.k == "bool" then
            return "(not " .. c .. ")", BOOL
         end
         if t.k == "int" then
            return "(-1 - " .. c .. ")", INT
         end
         return "__RT.lnot(" .. c .. ")", UNK
      end
      if e.op == "@" then
         return c, PTR
      end
   elseif k == "bin" then
      return self:binop(e, scope)
   elseif k == "set" then
      local items = {}
      for i, it in ipairs(e.items) do
         items[i] = (self:expr(it, scope))
      end
      return "{" .. table.concat(items, ", ") .. "}", UNK
   elseif k == "deref" then
      eerr(e, "pointer dereference")
   end
   eerr(e, "unhandled expression " .. tostring(k))
   return nil
end

local CMP = { ["="] = "==", ["<>"] = "~=", ["<"] = "<", [">"] = ">", ["<="] = "<=", [">="] = ">=" }

function Comp:binop(e, scope)
   local op = e.op
   local a, ta = self:expr(e.a, scope)
   if op == "in" then
      local b = self:expr(e.b, scope)
      return "__RT.inset(" .. a .. ", " .. b .. ")", BOOL
   end
   local b, tb = self:expr(e.b, scope)
   if CMP[op] then
      return "(" .. a .. " " .. CMP[op] .. " " .. b .. ")", BOOL
   end
   if op == "+" then
      if ta.k == "str" and tb.k == "str" then
         return "(" .. a .. " .. " .. b .. ")", STR
      end
      if ta.k == "str" or tb.k == "str" then
         return "__RT.add(" .. a .. ", " .. b .. ")", STR
      end
      if ta.k == "int" and tb.k == "int" then
         return "(" .. a .. " + " .. b .. ")", INT
      end
      if isnum(ta) and isnum(tb) then
         return "__RT.f32(" .. a .. " + " .. b .. ")", FLOAT
      end
      return "__RT.add(" .. a .. ", " .. b .. ")", (ta.k == "unk" and tb or ta)
   elseif op == "-" or op == "*" then
      if ta.k == "int" and tb.k == "int" then
         return "(" .. a .. " " .. op .. " " .. b .. ")", INT
      end
      if isnum(ta) and isnum(tb) then
         return "__RT.f32(" .. a .. " " .. op .. " " .. b .. ")", FLOAT
      end
      return (op == "-" and "__RT.sub(" or "__RT.mul(") .. a .. ", " .. b .. ")",
         (ta.k == "unk" and tb or ta)
   elseif op == "/" then
      return "__RT.f32(" .. a .. " / " .. b .. ")", FLOAT
   elseif op == "div" then
      return "__RT.idiv(" .. a .. ", " .. b .. ")", INT
   elseif op == "mod" then
      return "__RT.imod(" .. a .. ", " .. b .. ")", INT
   elseif op == "shl" then
      return "__RT.shl(" .. a .. ", " .. b .. ")", INT
   elseif op == "shr" then
      return "__RT.shr(" .. a .. ", " .. b .. ")", INT
   elseif op == "and" or op == "or" then
      if ta.k == "bool" or tb.k == "bool" then
         return "(" .. a .. " " .. op .. " " .. b .. ")", BOOL
      end
      if ta.k == "int" or tb.k == "int" then
         return (op == "and" and "__RT.band(" or "__RT.bor(") .. a .. ", " .. b .. ")", INT
      end
      return "__RT.d" .. op .. "(" .. a .. ", " .. b .. ")", UNK
   elseif op == "xor" then
      if ta.k == "bool" or tb.k == "bool" then
         return "(" .. a .. " ~= " .. b .. ")", BOOL
      end
      return "__RT.bxor(" .. a .. ", " .. b .. ")", INT
   end
   eerr(e, "unhandled binop " .. op)
   return nil
end

-- Is e an lvalue we can assign to? returns lua code, type
function Comp:lvalue(e, scope)
   local k = e.k
   if k == "id" then
      local r = self:resolve(e.l, scope)
      if r.kind == "local" or r.kind == "field" or r.kind == "global" or r.kind == "result" then
         return r.lua, r.t or UNK
      end
      if r.kind == "builtin" then
         return self:gname(e.l), UNK
      end
      return nil
   elseif k == "field" or k == "index" then
      local c, t = self:expr(e, scope)
      if c:sub(-1) == ")" then
         return nil
      end
      return c, t
   elseif k == "paren" then
      return self:lvalue(e.e, scope)
   end
   return nil
end

local CASTS = {
   integer = "__RT.toint",
   float = "__RT.tofloat",
   boolean = "__RT.tobool",
   string = "__RT.tostr",
   pointer = "",
   byte = "__RT.tobyte",
   double = "__RT.tofloat",
   single = "__RT.tofloat",
   cardinal = "__RT.toint",
   word = "__RT.toint",
}

-- Emit a call. node is the whole expression (for line info), fn the callee
-- expression, args the argument ASTs. Returns code, type. When `stmt` is set
-- returns a statement string instead.
function Comp:call(node, fn, args, scope, stmt)
   local sig, callee, selfarg, builtin
   if fn.k == "id" then
      local r = self:resolve(fn.l, scope)
      if r.kind == "routine" then
         sig = self:sigResolve(r.sig)
         callee = r.lua
      elseif r.kind == "method" then
         sig = self:sigResolve(r.sig)
         callee = methodof(r.cls, fn.l)
         selfarg = "self"
      elseif r.kind == "type" then
         if #args ~= 1 then
            eerr(node, "cast with " .. #args .. " args")
         end
         local c = self:expr(args[1], scope)
         local cast = CASTS[fn.l]
         if cast then
            if cast == "" then
               return c, PTR
            end
            return cast .. "(" .. c .. ")", SCALAR_NAMES[fn.l]
         end
         local tt = self.types[fn.l]
         return "__RT.objcast(" .. c .. ")", tt or UNK
      elseif r.kind == "builtin" then
         builtin = r
         r.name = fn.name
      elseif r.kind == "local" and r.sig then
         sig = self:sigResolve(r.sig)
         callee = r.lua
      elseif r.kind == "result" and r.fnname and (#args > 0 or node.k == "call") then
         -- recursive call of the enclosing function
         local f = fnOf(scope)
         while f and f.l ~= fn.l do
            f = f.parentfn
         end
         sig = self:sigResolve(f.sig)
         callee = f.sig.calleeLua or self:gname(fn.l)
      elseif r.kind == "local" or r.kind == "global" or r.kind == "field" or r.kind == "result" then
         if #args == 0 then
            return r.lua, r.t
         end
         -- indexing written as call? unsupported
         eerr(node, "call of non-routine " .. fn.name)
      elseif r.kind == "const" then
         if #args == 0 then
            return lualit(r.v), r.t
         end
         eerr(node, "call of const")
      else
         eerr(node, "cannot call " .. tostring(r.kind))
      end
   elseif fn.k == "field" then
      local oc, ot = self:expr(fn.obj, scope)
      if ot.k == "rec" then
         local m = ot.methods[fn.l]
         if m then
            sig = self:sigResolve(m)
            callee = methodof(ot, fn.l)
            selfarg = oc
         elseif ot.fields[fn.l] and #args == 0 then
            return oc .. fieldof(ot, fn.l), self:fieldType(ot, fn.l)
         elseif fn.l == "create" or fn.l == "destroy" or fn.l == "free" then
            -- implicit default constructor/destructor
            local s = "__RT.noop(" .. oc .. ")"
            return s, UNK
         else
            eerr(node, "no method " .. fn.name .. " in " .. ot.name)
         end
      else
         local parts = { oc, lualit(fn.l) }
         for _, a in ipairs(args) do
            parts[#parts + 1] = (self:expr(a, scope))
         end
         return "__RT.callm(" .. table.concat(parts, ", ") .. ")", UNK
      end
   else
      eerr(node, "unsupported callee " .. fn.k)
   end

   if builtin then
      return self:builtinCall(node, builtin, args, scope, stmt)
   end

   -- script routine call
   local parts = {}
   if selfarg then
      parts[1] = selfarg
   end
   local writeback = {}
   for i, a in ipairs(args) do
      local p = sig.params[i]
      local c, t = self:expr(a, scope)
      if p and p.t and p.t.k == "float" and t.k ~= "float" and t.k ~= "int" then
         c = "__RT.f32(" .. c .. ")"
      end
      parts[#parts + 1] = c
      if p and p.mode == "var" and not isagg(p.t) then
         local lv = self:lvalue(a, scope)
         if lv then
            writeback[#writeback + 1] = { i = i, lv = lv }
         else
            writeback[#writeback + 1] = { i = i }
         end
      end
   end
   local callc = rtlCall(callee, parts, selfarg and 1 or 0)
   local rett = sig.ret or UNK
   if #sig.retvars == 0 then
      return callc, rett
   end
   -- var parameters: write back
   local lhs = {}
   if sig.isfunc then
      lhs[1] = "__r"
   end
   for wi, w in ipairs(writeback) do
      lhs[#lhs + 1] = w.lv or ("__d" .. wi)
   end
   -- missing (defaulted) var args never happen in practice
   if stmt then
      return "do local __r, __d1, __d2, __d3, __d4, __d5, __d6, __d7, __d8; " .. table.concat(
         lhs,
         ", "
      ) .. " = " .. callc .. " end",
         rett
   end
   if not sig.isfunc then
      eerr(node, "procedure used as value")
   end
   return "(function() local __r, __d1, __d2, __d3, __d4, __d5, __d6, __d7, __d8; " .. table.concat(
      lhs,
      ", "
   ) .. " = " .. callc .. "; return __r end)()",
      rett
end

-- The original evaluates call arguments right to left. When two or more
-- arguments contain calls, evaluate them into temporaries in that order.
rtlCall = function(callee, parts, skip)
   local effects = 0
   for i = skip + 1, #parts do
      if parts[i]:find("(", 1, true) then
         effects = effects + 1
      end
   end
   if effects < 2 then
      return callee .. "(" .. table.concat(parts, ", ") .. ")"
   end
   local pre, names = {}, {}
   for i = #parts, 1, -1 do
      if i > skip then
         pre[#pre + 1] = "local __a" .. i .. " = " .. parts[i]
         names[i] = "__a" .. i
      else
         names[i] = parts[i]
      end
   end
   return "(function() "
      .. table.concat(pre, "; ")
      .. "; return "
      .. callee
      .. "("
      .. table.concat(names, ", ")
      .. ") end)()"
end

-- Intrinsics compiled inline.
function Comp:builtinCall(node, r, args, scope, stmt)
   local l = r.l
   local function A(i)
      return (self:expr(args[i], scope))
   end
   if l == "inc" or l == "dec" then
      local lv = self:lvalue(args[1], scope)
      if not lv then
         eerr(node, "inc of non-lvalue")
      end
      local by = args[2] and A(2) or "1"
      local s = lv .. " = " .. lv .. (l == "inc" and " + " or " - ") .. by
      if stmt then
         return s, nil
      end
      eerr(node, "inc used as value")
   elseif l == "sizeof" then
      return "4", INT
   elseif l == "pointerof" and args[1] and args[1].k == "id" and self.types[args[1].l] then
      -- A type's pointer is its descriptor.
      return self:desc(self:resolveType({ k = "named", l = args[1].l }, scope)), PTR
   elseif l == "length" then
      local c = self:expr(args[1], scope)
      return "__RT.length(" .. c .. ")", INT
   elseif l == "high" or l == "low" then
      local c, t = self:expr(args[1], scope)
      if t.k == "arr" then
         return lualit(l == "high" and t.hi or t.lo), INT
      end
      return "__RT." .. l .. "(" .. c .. ")", INT
   elseif l == "exit" then
      eerr(node, "exit as call")
   end
   local b = r.b
   local parts = {}
   local writeback = {}
   local varidx = {}
   if b and b.var then
      for _, i in ipairs(b.var) do
         varidx[i] = true
      end
   end
   for i, a in ipairs(args) do
      parts[i] = (self:expr(a, scope))
      if varidx[i] then
         local lv = self:lvalue(a, scope)
         writeback[#writeback + 1] = lv or "__d" .. i
      end
   end
   local callc = rtlCall("__B." .. luaname(b and b.name or r.name or l), parts, 0)
   local rett = b and btype(b.ret) or UNK
   if #writeback == 0 then
      return callc, rett
   end
   local lhs = {}
   if b.ret then
      lhs[1] = "__r"
   end
   for _, w in ipairs(writeback) do
      lhs[#lhs + 1] = w
   end
   if stmt then
      return "do local __r, __d1, __d2, __d3, __d4, __d5, __d6; "
         .. table.concat(lhs, ", ")
         .. " = "
         .. callc
         .. " end",
         rett
   end
   return "(function() local __r, __d1, __d2, __d3, __d4, __d5, __d6; "
      .. table.concat(lhs, ", ")
      .. " = "
      .. callc
      .. "; return __r end)()",
      rett
end

-- Statements -----------------------------------------------------------
function Comp:assign(buf, lhs, rhs, scope)
   -- s[i] := c on strings
   if lhs.k == "index" then
      local _, bt = self:expr(lhs.obj, scope)
      if bt.k == "str" then
         local base = self:lvalue(lhs.obj, scope)
         buf:add(
            base
               .. " = __RT.sset("
               .. base
               .. ", "
               .. (self:expr(lhs.idx, scope))
               .. ", "
               .. (self:expr(rhs, scope))
               .. ")"
         )
         return
      end
   end
   local lv, lt = self:lvalue(lhs, scope)
   if not lv then
      if lhs.k == "call" and lhs.fn.k == "id" and CASTS[lhs.fn.l] then
         eerr(lhs, "raw memory write through a pointer cast")
      end
      eerr(lhs, "cannot assign")
   end
   local rc, rt = self:expr(rhs, scope)
   if isagg(lt) then
      buf:add("__RT.copyinto(" .. lv .. ", " .. rc .. ")")
   elseif lt.k == "float" and rt.k ~= "int" and not rc:match "^__RT%.f32%(" then
      buf:add(lv .. " = __RT.f32(" .. rc .. ")")
   else
      buf:add(lv .. " = " .. rc)
   end
end

function Comp:declVar(buf, d, scope, isGlobal)
   local t = self:resolveType(d.type, scope)
   local initc, initt
   if d.init then
      initc, initt = self:expr(d.init, scope)
      if d.type == nil then
         t = initt
      end
      if isagg(t) then
         initc = "__RT.copy(" .. initc .. ")"
      elseif t.k == "float" and initt.k ~= "int" then
         initc = "__RT.f32(" .. initc .. ")"
      end
   end
   if d.args then
      -- state-machine arguments are supplied by the engine when it runs the state
      initc = "__RT.smarg(" .. lualit(d.names[1].l) .. ", " .. self:defaultValue(t) .. ")"
   end
   for _, nm in ipairs(d.names) do
      local val = initc or self:defaultValue(t)
      if isGlobal and not initc then
      -- defaults come from the globals chunk
      elseif isGlobal then
         buf:add(self:gname(nm.l) .. " = " .. val)
      else
         local fn = fnOf(scope)
         local lua
         if fn and fn.tablelocals then
            lua = "__L." .. luaname(nm.name)
            buf:add(lua .. " = " .. val)
         else
            lua = luaname(nm.name)
            buf:add("local " .. lua .. " = " .. val)
         end
         scope.vars[nm.l] = { kind = "local", lua = lua, t = t }
      end
   end
end

assignsVar = function(body, var)
   if var.k ~= "id" then
      return false
   end
   local found = false
   local function walk(n)
      if found or type(n) ~= "table" then
         return
      end
      if n.k == "assign" and n.lhs.k == "id" and n.lhs.l == var.l then
         found = true
         return
      end
      if n.k == "routine" then
         return
      end
      for k, v in pairs(n) do
         if k ~= "line" and type(v) == "table" then
            walk(v)
         end
      end
   end
   walk(body)
   return found
end

local function countLocals(body)
   local n = 0
   local function walk(list)
      for _, s in ipairs(list) do
         if s.k == "var" then
            n = n + #s.names
         elseif s.k == "const" or s.k == "routine" then
            n = n + 1
         elseif s.k == "block" then
            walk(s.body)
         elseif s.k == "if" then
            walk { s.th }
            if s.el then
               walk { s.el }
            end
         elseif s.k == "for" or s.k == "while" then
            walk { s.body }
         elseif s.k == "repeat" then
            walk(s.body)
         elseif s.k == "case" then
            for _, a in ipairs(s.arms) do
               walk { a.body }
            end
            if s.el then
               walk(s.el)
            end
         end
      end
   end
   walk(body)
   return n
end

function Comp:stmts(buf, list, scope)
   for _, s in ipairs(list) do
      self:stmt(buf, s, scope)
   end
end

function Comp:block(buf, s, scope)
   local inner = { vars = {}, parent = scope }
   if s.k == "block" then
      self:stmts(buf, s.body, inner)
   else
      self:stmt(buf, s, inner)
   end
end

function Comp:loopBody(buf, s, scope, bodyList)
   local inner = { vars = {}, parent = scope }
   if bodyList then
      self:stmts(buf, bodyList, inner)
   else
      if s.body.k == "block" then
         self:stmts(buf, s.body.body, inner)
      else
         self:stmt(buf, s.body, inner)
      end
   end
end

-- Lua's break and continue reach only the innermost loop and Luau has no
-- goto, so a jump to an outer loop's label sets a flag the target loop
-- declares and breaks; each loop it crosses tests the flag after it ends,
-- breaking on, and the target breaks or continues there itself.
function Comp:loop(buf, s, emitLoop)
   local entry = { label = s.label, checks = {}, flags = {} }
   local loops = self.loops
   loops[#loops + 1] = entry
   local at = #buf.lines
   emitLoop()
   loops[#loops] = nil
   for i, flag in ipairs(entry.flags) do
      table.insert(buf.lines, at + i, string.rep("  ", buf.ind) .. "local " .. flag .. " = false")
   end
   for _, check in ipairs(entry.checks) do
      buf:add(check)
   end
end

function Comp:jump(buf, s)
   local loops = self.loops
   local target = #loops
   if s.label then
      while target > 0 and loops[target].label ~= s.label do
         target = target - 1
      end
      if target == 0 then
         eerr(s, s.k .. " to no enclosing loop " .. s.label)
      end
   end
   if target == #loops then
      buf:add("do " .. s.k .. " end")
      return
   end
   local entry = loops[target]
   local flag = entry[s.k]
   if not flag then
      flag = self:newtmp()
      entry[s.k] = flag
      entry.flags[#entry.flags + 1] = flag
   end
   local inner = loops[target + 1]
   local final = s.k == "break" and "if " .. flag .. " then break end"
      or "if " .. flag .. " then " .. flag .. " = false; continue end"
   if not inner[flag] then
      inner[flag] = true
      inner.checks[#inner.checks + 1] = final
   end
   for i = target + 2, #loops do
      if not loops[i][flag] then
         loops[i][flag] = true
         loops[i].checks[#loops[i].checks + 1] = "if " .. flag .. " then break end"
      end
   end
   buf:add(flag .. " = true")
   buf:add "do break end"
end

function Comp:retExpr(fn)
   local parts = {}
   if fn.isfunc then
      parts[1] = fn.resultLua
   end
   for _, rv in ipairs(fn.retvars) do
      parts[#parts + 1] = rv
   end
   if #parts == 0 then
      return "return"
   end
   return "return " .. table.concat(parts, ", ")
end

function Comp:stmt(buf, s, scope)
   local k = s.k
   if k == "block" then
      buf:add "do"
      buf:indent()
      self:block(buf, s, scope)
      buf:dedent()
      buf:add "end"
   elseif k == "var" or k == "global" then
      self:declVar(buf, s, scope, k == "global" or scope.toplevel)
      if k == "global" or scope.toplevel then
         for _, nm in ipairs(s.names) do
            if not self.globals[nm.l] then
               self.globals[nm.l] = { tast = s.type, name = nm.name }
            end
         end
      end
   elseif k == "const" then
      local v, t = self:constEval(s.e, scope)
      if scope.toplevel then
         -- Declared before it is emitted, so the name is the declaration's.
         if v == nil then
            self.consts[s.l] = { t = t or UNK, rt = true, name = s.name }
         end
         local target = self.consts[s.l] and self:gname(s.l) or "__G." .. luaname(s.name)
         if v ~= nil then
            buf:add(target .. " = " .. lualit(v))
         else
            buf:add(target .. " = " .. (self:expr(s.e, scope)))
         end
         return
      end
      if v ~= nil then
         scope.vars[s.l] = { kind = "const", v = v, t = t }
      else
         local c, ct = self:expr(s.e, scope)
         local fn = fnOf(scope)
         local lua = (fn and fn.tablelocals) and ("__L." .. luaname(s.name)) or luaname(s.name)
         buf:add(((fn and fn.tablelocals) and "" or "local ") .. lua .. " = " .. c)
         scope.vars[s.l] = { kind = "local", lua = lua, t = ct }
      end
   elseif k == "routine" then
      if s.forward or s.proto then
         return
      end
      if scope.toplevel then
         self:routine(buf, s, scope, self:gname(s.l) .. " = ", nil)
      else
         local fn = fnOf(scope)
         local sig = self:sigFrom(s, nil, scope)
         local lua
         if fn and fn.tablelocals then
            lua = "__L." .. luaname(s.name)
            scope.vars[s.l] = { kind = "local", lua = lua, sig = sig }
            sig.calleeLua = lua
            self:routine(buf, s, scope, lua .. " = ", sig)
         else
            lua = luaname(s.name)
            scope.vars[s.l] = { kind = "local", lua = lua, sig = sig }
            sig.calleeLua = lua
            buf:add("local " .. lua)
            self:routine(buf, s, scope, lua .. " = ", sig)
         end
      end
   elseif k == "class" or k == "typealias" then
   -- declared in the declaration pass
   elseif k == "assign" then
      self:assign(buf, s.lhs, s.rhs, scope)
   elseif k == "callstmt" then
      local e = s.e
      local c
      if e.k == "call" then
         c = self:call(e, e.fn, e.args, scope, true)
      elseif e.k == "id" or e.k == "field" then
         local isCall = true
         if e.k == "id" then
            local r = self:resolve(e.l, scope)
            isCall = r.kind == "routine"
               or r.kind == "method"
               or r.kind == "builtin"
               or (r.kind == "local" and r.sig)
         end
         if isCall then
            c = self:call(e, e, {}, scope, true)
         else
            c = nil
         end
      else
         c = (self:expr(e, scope))
      end
      if c then
         if c:match "^do " or c:match '^[%w_%.%[%]"]+%b()$' or c:match "^[%w_%.]+ = " then
            buf:add(c)
         else
            buf:add("local _ = " .. c)
         end
      end
   elseif k == "if" then
      local c = self:expr(s.cond, scope)
      buf:add("if " .. c .. " then")
      buf:indent()
      self:block(buf, s.th, scope)
      buf:dedent()
      local el = s.el
      while el and el.k == "if" do
         buf:add("elseif " .. self:expr(el.cond, scope) .. " then")
         buf:indent()
         self:block(buf, el.th, scope)
         buf:dedent()
         el = el.el
      end
      if el then
         buf:add "else"
         buf:indent()
         self:block(buf, el, scope)
         buf:dedent()
      end
      buf:add "end"
   elseif k == "for" then
      self:loop(buf, s, function()
         local lv = self:lvalue(s.var, scope)
         if not lv then
            eerr(s, "for variable")
         end
         local a = self:expr(s.a, scope)
         local b = self:expr(s.b, scope)
         if assignsVar(s.body, s.var) then
            -- the body assigns the loop variable: the original then continues
            -- from the assigned value, so loop on the variable itself. The step
            -- leads the body, where a continue cannot skip it.
            local hv = self:newtmp()
            buf:add "do"
            buf:indent()
            buf:add("local " .. hv .. " = " .. b)
            buf:add(lv .. " = " .. a .. (s.down and " + 1" or " - 1"))
            buf:add "while true do"
            buf:indent()
            buf:add(lv .. " = " .. lv .. (s.down and " - 1" or " + 1"))
            buf:add("if " .. lv .. (s.down and " < " or " > ") .. hv .. " then break end")
            self:loopBody(buf, s, scope)
            buf:dedent()
            buf:add "end"
            buf:dedent()
            buf:add "end"
            return
         end
         local iv = self:newtmp()
         buf:add("for " .. iv .. " = " .. a .. ", " .. b .. (s.down and ", -1" or "") .. " do")
         buf:indent()
         buf:add(lv .. " = " .. iv)
         self:loopBody(buf, s, scope)
         buf:dedent()
         buf:add "end"
      end)
   elseif k == "while" then
      self:loop(buf, s, function()
         buf:add("while " .. self:expr(s.cond, scope) .. " do")
         buf:indent()
         self:loopBody(buf, s, scope)
         buf:dedent()
         buf:add "end"
      end)
   elseif k == "repeat" then
      self:loop(buf, s, function()
         buf:add "repeat"
         buf:indent()
         self:loopBody(buf, s, scope, s.body)
         buf:dedent()
         buf:add("until " .. self:expr(s.cond, scope))
      end)
   elseif k == "case" then
      local c = self:expr(s.e, scope)
      local tv = self:newtmp()
      buf:add "do"
      buf:indent()
      buf:add("local " .. tv .. " = " .. c)
      local first = true
      for _, arm in ipairs(s.arms) do
         local conds = {}
         for _, lab in ipairs(arm.labels) do
            if lab.lo then
               conds[#conds + 1] = "("
                  .. tv
                  .. " >= "
                  .. (self:expr(lab.lo, scope))
                  .. " and "
                  .. tv
                  .. " <= "
                  .. (self:expr(lab.hi, scope))
                  .. ")"
            else
               conds[#conds + 1] = tv .. " == " .. (self:expr(lab.v, scope))
            end
         end
         buf:add((first and "if " or "elseif ") .. table.concat(conds, " or ") .. " then")
         buf:indent()
         self:block(buf, arm.body, scope)
         buf:dedent()
         first = false
      end
      if s.el then
         if first then
            buf:add "do"
         else
            buf:add "else"
         end
         buf:indent()
         self:stmts(buf, s.el, { vars = {}, parent = scope })
         buf:dedent()
         buf:add "end"
      elseif not first then
         buf:add "end"
      end
      buf:dedent()
      buf:add "end"
   elseif k == "exit" then
      local fn = fnOf(scope)
      if not fn or fn.toplevel then
         buf:add "do return end"
         return
      end
      if s.e then
         local c = self:expr(s.e, scope)
         buf:add(fn.resultLua .. " = " .. c)
      end
      buf:add("do " .. self:retExpr(fn) .. " end")
   elseif k == "break" or k == "continue" then
      self:jump(buf, s)
   elseif k == "parseerror" then
      buf:add("__RT.parseerror(" .. lualit(s.msg or "") .. ")")
   else
      eerr(s, "unhandled statement " .. tostring(k))
   end
end

-- Emit a routine definition; prefix is "name = " text.
function Comp:routine(buf, r, scope, prefix, sig, cls, track)
   sig = sig or (cls and cls.methods[r.l]) or self.routines[r.l] or self:sigFrom(r, cls, scope)
   sig.scope = sig.scope or scope
   self:sigResolve(sig)
   local parentfn = fnOf(scope)
   local fn = {
      fn = true,
      isfunc = sig.isfunc,
      ret = sig.ret,
      l = r.l,
      name = r.name,
      retvars = {},
      resultLua = "Result",
      parentfn = parentfn,
      sig = sig,
   }
   local fscope = { vars = {}, parent = scope, fn = fn, cls = cls }
   local params = {}
   if cls then
      params[1] = "self"
   end
   local pre = {}
   for i, p in ipairs(sig.params) do
      local lua = luaname(p.name)
      params[#params + 1] = lua
      fscope.vars[p.l] = { kind = "local", lua = lua, t = p.t, mode = p.mode }
      if p.default then
         pre[#pre + 1] = "if "
            .. lua
            .. " == nil then "
            .. lua
            .. " = "
            .. (self:expr(p.default, fscope))
            .. " end"
      end
      if p.mode == "val" and isagg(p.t) then
         pre[#pre + 1] = lua .. " = __RT.copy(" .. lua .. ")"
      end
   end
   for _, i in ipairs(sig.retvars) do
      fn.retvars[#fn.retvars + 1] = luaname(sig.params[i].name)
   end
   local body = r.body or {}
   fn.tablelocals = countLocals(body) > 150
   local inner = newbuf()
   inner.ind = buf.ind + 1
   local loops = self.loops
   self.loops = {}
   local ok, err = pcall(function()
      if fn.tablelocals then
         inner:add "local __L = {}"
      end
      for _, l in ipairs(pre) do
         inner:add(l)
      end
      if sig.isfunc then
         -- Result shadows nothing in Lua; a local named Result in a script is rare
         inner:add("local Result = " .. self:defaultValue(sig.ret or UNK))
         fscope.vars["result"] = { kind = "local", lua = "Result", t = sig.ret or UNK }
      end
      self:stmts(inner, body, { vars = {}, parent = fscope })
      local re = self:retExpr(fn)
      if re ~= "return" then
         inner:add(re)
      end
   end)
   self.loops = loops
   buf:add(prefix .. "function(" .. table.concat(params, ", ") .. ")")
   if ok then
      for _, l in ipairs(inner.lines) do
         buf.lines[#buf.lines + 1] = l
      end
   else
      if getmetatable(err) ~= EmitError then
         error(err, 0)
      end
      local msg = string.format("%s:%s: %s", self.curunit, tostring(err.line), err.msg)
      buf:add("  __RT.notranspiled(" .. lualit((track or r.name) .. ": " .. msg) .. ")")
   end
   buf:add "end"
end

function Comp:emitClassMethods(buf, rec)
   local cname = luaname(rec.name)
   for _, m in ipairs(rec.ast.methods) do
      if not m.proto then
         local target
         if m.method == "constructor" then
            target = "__T." .. cname .. ".ctor = "
         elseif m.method == "destructor" then
            target = "__T." .. cname .. ".dtor = "
         else
            target = methodof(rec, m.l) .. " = "
         end
         local sig = (m.method == "constructor" and rec.ctor)
            or (m.method == "destructor" and rec.dtor)
            or rec.methods[m.l]
         self:routine(buf, m, rec.scope, target, sig, rec, rec.name .. "." .. m.name)
      end
   end
end

-- A state-machine state (.inc Code block) becomes one global procedure the
-- runtime calls when an object enters that state.
function Comp:emitStateMachine(unit, fname)
   self.curunit = unit.name
   local buf = newbuf()
   buf:add "local __G, __B, __T, __A, __RT = ..."
   local body = {}
   for _, it in ipairs(unit.items) do
      it.top = nil
      body[#body + 1] = it
   end
   local r = {
      k = "routine",
      kind = "procedure",
      name = fname,
      l = fname:lower(),
      params = {},
      body = body,
      line = 1,
      endline = unit.lines,
   }
   local top = {
      vars = {},
      toplevel = true,
      fn = { fn = true, toplevel = true, retvars = {}, l = "__main" },
   }
   self:routine(
      buf,
      r,
      top,
      "__G." .. luaname(r.name) .. " = ",
      self:sigFrom(r, nil, top),
      nil,
      unit.name
   )
   return buf:text()
end

-- Emit one unit (a script file's items) to Lua source.
function Comp:emitUnit(unit)
   self.curunit = unit.name
   local buf = newbuf()
   buf:add "local __G, __B, __T, __A, __RT = ..."
   local top = {
      vars = {},
      toplevel = true,
      fn = { fn = true, toplevel = true, retvars = {}, l = "__main" },
   }
   self.methodsBuf = self.methodsBuf or newbuf()
   for _, cls in ipairs(unit.nestedClasses or {}) do
      self:emitClassMethods(self.methodsBuf, self.types[cls.l])
   end
   for _, it in ipairs(unit.items) do
      self.loops = {}
      local ok, err = pcall(function()
         if it.k == "routine" then
            if not it.forward and not it.proto then
               self:routine(
                  buf,
                  it,
                  top,
                  self:gname(it.l) .. " = ",
                  self.routines[it.l],
                  nil,
                  it.name
               )
            end
         elseif it.k == "class" then
            self.methodsBuf = self.methodsBuf or newbuf()
            self:emitClassMethods(self.methodsBuf, self.types[it.l])
         elseif it.k == "global" or it.k == "var" then
            self:stmt(buf, it, top)
         else
            local sub = newbuf()
            self:stmt(sub, it, top)
            -- each top-level statement is isolated so one failure does not stop the unit
            buf:add("__RT.top(" .. lualit(unit.name .. ":" .. (it.line or 0)) .. ", function()")
            for _, l in ipairs(sub.lines) do
               buf.lines[#buf.lines + 1] = "  " .. l
            end
            buf:add "end)"
         end
      end)
      if not ok then
         if getmetatable(err) ~= EmitError then
            error(err, 0)
         end
         local msg = string.format("%s:%s: %s", unit.name, tostring(err.line or it.line), err.msg)
         buf:add("__RT.notranspiled(" .. lualit(msg) .. ")")
      end
   end
   return buf:text()
end

function Comp:methodsText()
   return "local __G, __B, __T, __A, __RT = ...\n"
      .. (self.methodsBuf and self.methodsBuf:text() or "")
end

-- Types chunk: descriptors for every record and interned array.
function Comp:emitTypes()
   local buf = newbuf()
   buf:add "local __G, __B, __T, __A, __RT = ..."
   local names = {}
   for l, t in pairs(self.types) do
      if t.k == "rec" then
         names[#names + 1] = l
      end
   end
   table.sort(names)
   for _, l in ipairs(names) do
      buf:add(
         "__T."
            .. luaname(self.types[l].name)
            .. " = __RT.rec("
            .. lualit(self.types[l].name)
            .. ")"
      )
   end
   -- fields (may intern more array descriptors, so build the field lines first)
   local fieldLines = {}
   for _, l in ipairs(names) do
      local rec = self.types[l]
      local parts, defs = {}, {}
      for _, fl in ipairs(rec.order) do
         local ft = self:fieldType(rec, fl)
         local f = rec.fields[fl]
         parts[#parts + 1] = "[" .. lualit(f.name) .. "] = " .. self:desc(ft)
         if f.init then
            local v = self:constEval(f.init, rec.scope)
            if v ~= nil then
               defs[#defs + 1] = "[" .. lualit(f.name) .. "] = " .. lualit(v)
            end
         end
      end
      fieldLines[#fieldLines + 1] = "__RT.setfields(__T."
         .. luaname(rec.name)
         .. ", {"
         .. table.concat(parts, ", ")
         .. "}, {"
         .. table.concat(defs, ", ")
         .. "})"
   end
   for i, d in ipairs(self.arrdescs) do
      buf:add("__A[" .. i .. "] = __RT.arr(" .. d.lo .. ", " .. d.hi .. ")")
   end
   for i, d in ipairs(self.arrdescs) do
      buf:add("__A[" .. i .. "].el = " .. d.el)
   end
   for _, l in ipairs(fieldLines) do
      buf:add(l)
   end
   return buf:text()
end

-- Globals chunk: default values of every declared global and register.
function Comp:emitGlobals(order)
   local buf = newbuf()
   buf:add "local __G, __B, __T, __A, __RT = ..."
   for _, l in ipairs(order) do
      local t = self:globalType(l)
      buf:add(self:gname(l) .. " = " .. self:defaultValue(t))
   end
   local cn = {}
   for l, c in pairs(self.consts) do
      if c.v ~= nil then
         cn[#cn + 1] = l
      end
   end
   table.sort(cn)
   for _, l in ipairs(cn) do
      buf:add(self:gname(l) .. " = " .. lualit(self.consts[l].v))
   end
   return buf:text()
end

return M
