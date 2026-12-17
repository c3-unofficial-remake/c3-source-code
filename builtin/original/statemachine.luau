--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Runs one state of a scenery object's own state machine, transpiled as
-- the original's scripts are (transpile.luau), on a new object, as the
-- engine runs it when it creates the object; returns what the state set
-- up on it (runtime.luau RT.asObject). Random returns the value given, so
-- a caller learns how far a state's randomness reaches by running it at
-- both ends.
local parse: any, emit: any, RT =
   require "@original/parse", require "@original/emit", require "@original/runtime"

local M = {}

-- A compiled state by its source, so each runs as many times as asked
-- and is transpiled once.
local compiled: { [string]: () -> () } = {}

local function compile(name: string, source: string): () -> ()
   local known = compiled[source]
   if known then
      return known
   end
   local comp = emit.new(RT.SIGS)
   local unit: any = { name = name, src = source, state = "sm_scenery_state" }
   unit.lines = select(2, string.gsub(source, "\n", "")) + 1
   local items, errors = parse.parse(source, name, { args = true })
   if errors[1] then
      error(errors[1].msg, 0)
   end
   unit.items = items
   comp:declareUnit(unit)
   comp:declareUnit2(unit)
   local lua: string = comp:emitStateMachine(unit, unit.state)
   local G: { [string]: any } = {}
   local chunk: (...any) -> () = coroutine.yield("load", name, lua)
   chunk(G, RT.B, {}, {}, RT)
   local state: () -> () = G.sm_scenery_state
   compiled[source] = state
   return state
end

-- The object a state's code (its lines, as a state's Code block holds
-- them) leaves behind, Random returning random.
function M.run(name: string, base: string, code: string, random: number): any
   local state = compile(name, code)
   local previous = RT.random
   RT.random = random
   local ran, result = pcall(RT.asObject, base, state)
   RT.random = previous
   if not ran then
      error(result, 0)
   end
   return result
end

return M
