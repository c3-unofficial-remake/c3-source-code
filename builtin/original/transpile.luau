--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Runs the original's scripts: transpiles them to Lua and runs the startup
-- bodies in the script project file's order, as the original editor does.
-- Their state is then the runtime's G (globals) and T (types), which
-- definitions.luau reads.
local C3 = require "@lib/shared"
-- The parser's tokens and trees and the emitter's compiler are plain
-- tables of many shapes (parse.luau, emit.luau).
local parse: any, emit: any, RT =
   require "@original/parse", require "@original/emit", require "@original/runtime"

local SCRIPTS = "data/scripts/"

-- A startup unit: a script by its name, read from its path unless its
-- source is at hand, and the state machine state it is, if one.
type Unit = {
   name: string,
   src: string?,
   path: string?,
   state: string?,
   lines: number?,
   items: any,
   lua: string?,
}

-- The code lines of a section-format script (a state machine's .inc and
-- the Code block of the script project file): "[*] = ;<code>".
local function code(source: string): string
   local lines, inside = {}, false
   for line in string.gmatch(source, "[^\r\n]*") do
      if string.match(line, "^%s*Code%s*:%s*struct%.begin") then
         inside = true
      elseif inside then
         local text = string.match(line, "^%s*%[%*%]%s*=%s?;(.*)$")
         if text then
            lines[#lines + 1] = text
         elseif string.match(line, "^%s*struct%.end") then
            break
         end
      end
   end
   return table.concat(lines, "\n")
end

local function op(token: any, value: string): boolean
   return token.t == "op" and token.v == value
end

local function expression(tokens: { any }, line: number): any
   tokens[#tokens + 1] = { t = "eof", v = "<eof>", line = line }
   return parse.parseTokens(tokens, "dmscript.global")
end

-- The script constants file's first section: "name = expr;" in order. A constant may
-- name a later one, so evaluation repeats until nothing more resolves, and
-- a name declared twice keeps its last value.
local function constants(comp: any, section: string)
   local tokens: { any } = parse.lex(section, "dmscript.global")
   local pending: { { l: string, name: string, e: any, done: boolean? } } = {}
   local at = 1
   while tokens[at].t ~= "eof" do
      local name = tokens[at]
      if name.t ~= "id" or not op(tokens[at + 1], "=") then
         error("dmscript.global:" .. name.line .. ": expected a constant", 0)
      end
      -- A constant ends at ';' or, as the original tolerates (one of its
      -- constants has none), at the end of its line.
      local stop = at + 2
      while
         not op(tokens[stop], ";")
         and tokens[stop].t ~= "eof"
         and tokens[stop].line == name.line
      do
         stop = stop + 1
      end
      pending[#pending + 1] = {
         l = name.l,
         name = name.v,
         e = expression(table.move(tokens, at + 2, stop - 1, 1, {}), name.line),
      }
      at = op(tokens[stop], ";") and stop + 1 or stop
   end
   for _ = 1, 3 do
      for _, constant in ipairs(pending) do
         if not constant.done then
            local value, kind = comp:constEval(constant.e, nil)
            if value ~= nil then
               comp.consts[constant.l] = { v = value, t = kind, name = constant.name }
               constant.done = true
            end
         end
      end
   end
   for _, constant in ipairs(pending) do
      if not constant.done then
         error("dmscript.global: constant " .. constant.name .. " has no value", 0)
      end
   end
end

-- The script constants file's second section: record types "TName :
-- struct.begin" and globals "gName = Type[n][m]", an array [0..n-1] of
-- array [0..m-1].
local function registers(comp: any, section: string)
   local function typeOf(spec: string, line: number): any
      local tokens: { any } = parse.lex(spec, "dmscript.global")
      local sizes: { any } = {}
      local at = 2
      while op(tokens[at], "[") do
         local stop, depth = at + 1, 1
         while true do
            if op(tokens[stop], "[") then
               depth = depth + 1
            elseif op(tokens[stop], "]") then
               depth = depth - 1
            end
            if depth == 0 then
               break
            end
            stop = stop + 1
         end
         sizes[#sizes + 1] = expression(table.move(tokens, at + 1, stop - 1, 1, {}), line)
         at = stop + 1
      end
      local result: any = { k = "named", name = tokens[1].v, l = tokens[1].l }
      for index = #sizes, 1, -1 do
         result = {
            k = "array",
            lo = { k = "num", v = 0 },
            hi = { k = "bin", op = "-", a = sizes[index], b = { k = "num", v = 1 } },
            el = result,
         }
      end
      return result
   end
   local record: { name: string, fields: { any } }?
   local number = 0
   for raw in string.gmatch(section .. "\n", "([^\n]*)\n") do
      number = number + 1
      local line = (string.gsub(string.gsub(raw, "\r$", ""), "//.*$", ""))
      local name = string.match(line, "^%s*([%w_]+)%s*:%s*struct%.begin")
      if name then
         record = { name = name, fields = {} }
      elseif string.match(line, "^%s*struct%.end") then
         local open = record
            or error("dmscript.global:" .. number .. ": struct.end without struct.begin", 0)
         comp:declareRegister(open.name, open.fields)
         record = nil
      else
         local key, spec = string.match(line, "^%s*([%w_]+)%s*=%s*(.-)%s*$")
         if key and spec and record then
            record.fields[#record.fields + 1] =
               { name = key, l = string.lower(key), tast = typeOf(spec, number) }
         elseif key and spec then
            comp.globals[string.lower(key)] = { tast = typeOf(spec, number), name = key }
         end
      end
   end
end

-- The startup units: the script project file's own Code block, then its
-- Files.
local function units(): { Unit }
   local source: string = C3.read(SCRIPTS .. "dmscript.source")
      or error("the original's data/scripts/dmscript.source is missing", 0)
   local list: { Unit } = { { name = "dmscript.source", src = code(source) } }
   local inside = false
   for line in string.gmatch(source, "[^\r\n]+") do
      if string.match(line, "^%s*Files%s*:%s*struct%.begin") then
         inside = true
      elseif inside and string.match(line, "^%s*struct%.end") then
         inside = false
      elseif inside then
         local path = string.match(line, "=%s*(.-)%s*$")
         if path then
            path = (string.gsub(string.gsub(path, "\\", "/"), "^%./", ""))
            list[#list + 1] = { name = (string.gsub(path, "^" .. SCRIPTS, "")), path = path }
         end
      end
   end
   return list
end

return function()
   local comp = emit.new(RT.SIGS)
   local global: string = C3.read(SCRIPTS .. "dmscript.global")
      or error("the original's data/scripts/dmscript.global is missing", 0)
   local sections: { string } = {}
   for body in string.gmatch(global, "section%.begin(.-)section%.end") do
      sections[#sections + 1] = body
   end
   constants(comp, sections[1])
   registers(comp, sections[2])

   local list = units()
   -- The state the engine runs when it creates a unit: reading the ships
   -- needs it.
   local initial = "units/unit.inc/initial.inc"
   list[#list + 1] = { name = initial, path = SCRIPTS .. initial, state = "sm_unit_initial" }
   -- The state the engine runs when it creates a scenery object: it decides
   -- what the object yields.
   local scenery = "env/env.inc/initial.inc"
   list[#list + 1] = { name = scenery, path = SCRIPTS .. scenery, state = "sm_env_initial" }

   for _, unit in ipairs(list) do
      local source: string = unit.src
         or C3.read(unit.path)
         or error("the original's " .. tostring(unit.path) .. " is missing", 0)
      if unit.state then
         source = code(source)
      end
      unit.src = source
      unit.lines = select(2, string.gsub(source, "\n", "")) + 1
      local items, errors = parse.parse(source, unit.name, { args = unit.state ~= nil })
      unit.items = items
      if errors[1] then
         error(errors[1].msg, 0)
      end
   end

   for _, unit in ipairs(list) do
      comp:declareUnit(unit)
   end
   for _, kind in pairs(comp.types) do
      if kind.k == "rec" and kind.ast then
         comp:fillClass(kind)
      end
   end
   for _, unit in ipairs(list) do
      comp:declareUnit2(unit)
   end
   for _, unit in ipairs(list) do
      unit.lua = unit.state and comp:emitStateMachine(unit, unit.state) or comp:emitUnit(unit)
   end
   local globals: { string } = {}
   for name in pairs(comp.globals) do
      globals[#globals + 1] = name
   end
   table.sort(globals)

   -- Method bodies are defined when a unit runs; classes.script is first, so
   -- constructors exist before any instance is created. Globals need the
   -- constructors, so their defaults follow the types and methods.
   local G, T, A = {}, {}, {}
   RT.G, RT.T = G, T
   local function run(name: string, source: string)
      C3.load(name, source)(G, RT.B, T, A, RT)
   end
   -- The globals' defaults intern array descriptors the types chunk declares.
   local defaults = comp:emitGlobals(globals)
   run("types", comp:emitTypes())
   run("methods", comp:methodsText())
   RT.lists(T)
   run("globals", defaults)
   for _, unit in ipairs(list) do
      run(unit.name, unit.lua :: string)
   end
   RT.setInitializers(SCRIPTS .. initial, SCRIPTS .. scenery)
end
