--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- A generator's settings form: its fields,
-- each with its values and default, the limits that hold, and the
-- settings, which transformers change in place in their order on every
-- change. The base form holds the fields the generator shows; the stock
-- "limits" transformer applies the values' and the generator's limits.
-- The result is the form's fields with the values the picks allow, the
-- corrected settings, and the start point counts some picks seat.
local M = {}

local START = "start-points"
-- How many passes of its transformers a form may take to settle.
local PASSES = 4

export type Value = { id: string, value: number?, limits: { any }? }
export type Field =
   { id: string, kind: number, random: boolean, default: string, values: { Value } }
export type Form = {
   fields: { Field },
   limits: { any },
   -- The setting the player just changed, and the most start points a map may have.
   changed: string?,
   most: number,
   field: (id: string) -> Field?,
   remove: (id: string) -> (),
   insert: (id: string, where: { after: string?, before: string? }) -> (),
}
export type Transformer = {
   id: string,
   before: { string }?,
   after: { string }?,
   -- The fields of the catalogue it may insert beyond the generator's own.
   fields: { string }?,
   run: (form: Form, settings: { [string]: any }) -> (),
}

local function allows(limit: any, number: number): boolean
   return not (limit.minimum and number < limit.minimum)
      and not (limit.maximum and number > limit.maximum)
end

local function value_of(field: Field, id: string?): Value?
   for _, value in ipairs(field.values) do
      if value.id == id then
         return value
      end
   end
   return nil
end

-- Whether the form's limits and the other fields' picks keep a field (or
-- the start points) from a number.
local function blocked(form: Form, settings: { [string]: any }, id: string, number: number): boolean
   for _, limit in ipairs(form.limits) do
      if limit.field == id and not allows(limit, number) then
         return true
      end
   end
   for _, field in ipairs(form.fields) do
      local picked = if field.id ~= id and field.kind == 0
         then value_of(field, settings[field.id])
         else nil
      for _, limit in ipairs(picked and picked.limits or {}) do
         if limit.field == id and not allows(limit, number) then
            return true
         end
      end
   end
   return false
end

local function seats(value: Value, count: number): boolean
   for _, limit in ipairs(value.limits or {}) do
      if limit.field == START and not allows(limit, count) then
         return false
      end
   end
   return true
end

local function nearest(field: Field, to: number, take: (Value) -> boolean): Value?
   local found: Value? = nil
   for _, value in ipairs(field.values) do
      if
         take(value)
         and (
            found == nil
            or math.abs((value.value or 0) - to) < math.abs(((found :: Value).value or 0) - to)
         )
      then
         found = value
      end
   end
   return found
end

-- The picks moved as little as needed to seat a count, or nil.
local function seat(form: Form, settings: { [string]: any }, count: number): { [string]: any }?
   for _, limit in ipairs(form.limits) do
      if limit.field == START and not allows(limit, count) then
         return nil
      end
   end
   local seated = table.clone(settings)
   for _, field in ipairs(form.fields) do
      local picked = if field.kind == 0 then value_of(field, seated[field.id]) else nil
      if picked and not seats(picked, count) then
         local moved = nearest(field, picked.value or 0, function(value)
            return seats(value, count)
         end)
         if not moved then
            return nil
         end
         seated[field.id] = moved.id
      end
   end
   return seated
end

-- The stock transformer: a pick its field does not offer is the default;
-- a pick the limits keep out moves to the nearest they allow; start
-- points the picks do not seat move the picks that keep them out where
-- the player just picked them, else move to the nearest the picks seat.
local function limits(form: Form, settings: { [string]: any })
   for _, field in ipairs(form.fields) do
      local text = settings[field.id]
      local valid = text ~= nil
         and (
            field.kind ~= 0
            or value_of(field, text) ~= nil
            or (text == "random" and field.random)
         )
      if not valid then
         settings[field.id] = if value_of(field, field.default)
               or field.kind ~= 0
               or (field.default == "random" and field.random)
            then field.default
            else field.values[1].id
      end
   end
   for _, field in ipairs(form.fields) do
      local picked = if field.kind == 0 then value_of(field, settings[field.id]) else nil
      if picked and blocked(form, settings, field.id, picked.value or 0) then
         local moved = nearest(field, picked.value or 0, function(value)
            return not blocked(form, settings, field.id, value.value or 0)
         end)
         if moved then
            settings[field.id] = moved.id
         end
      end
   end
   local players = settings[START] or 0
   if players > 0 and blocked(form, settings, START, players) then
      local seated = if form.changed == START then seat(form, settings, players) else nil
      if seated then
         for id, text in pairs(seated) do
            settings[id] = text
         end
      else
         local best = 0
         for count = 1, form.most do
            if
               not blocked(form, settings, START, count)
               and (best == 0 or math.abs(count - players) < math.abs(best - players))
            then
               best = count
            end
         end
         if best > 0 then
            settings[START] = best
         end
      end
   end
end

-- The transformers in the order their before and after name, the stock
-- one first among equals; an unknown id or a cycle fails the load.
local function order(generator: string, transformers: { Transformer }): { Transformer }
   local index: { [string]: number } = {}
   for at, transformer in ipairs(transformers) do
      if index[transformer.id] then
         error(`the generator '{generator}' has two transformers '{transformer.id}'`, 0)
      end
      index[transformer.id] = at
   end
   local after: { { number } } = {}
   for at in ipairs(transformers) do
      after[at] = {}
   end
   local function edge(first: string, second: string, named: string)
      local from, to = index[first], index[second]
      if not from or not to then
         error(
            `the generator '{generator}' orders its transformer '{named}' against '{if from
               then second
               else first}', which none has`,
            0
         )
      end
      table.insert(after[to], from)
   end
   for _, transformer in ipairs(transformers) do
      for _, other in ipairs(transformer.after or {}) do
         edge(other, transformer.id, transformer.id)
      end
      for _, other in ipairs(transformer.before or {}) do
         edge(transformer.id, other, transformer.id)
      end
   end
   local sorted, placed = {}, {} :: { [number]: boolean }
   while #sorted < #transformers do
      local next: number? = nil
      for at in ipairs(transformers) do
         if not placed[at] then
            local ready = true
            for _, from in ipairs(after[at]) do
               ready = ready and placed[from] == true
            end
            if ready then
               next = at
               break
            end
         end
      end
      if not next then
         local left = {}
         for at, transformer in ipairs(transformers) do
            if not placed[at] then
               left[#left + 1] = transformer.id
            end
         end
         error(
            `the generator '{generator}' orders its transformers in a cycle: {table.concat(
               left,
               ", "
            )}`,
            0
         )
      end
      placed[next :: number] = true
      sorted[#sorted + 1] = transformers[next :: number]
   end
   return sorted
end

-- catalogue: every field the generator or a transformer of it may show,
-- by id, its values those the generator offers; base: the ids the
-- generator shows. Returns the function that resolves a request:
-- settings as { key, value } pairs, players, changed and most.
function M.resolver(
   generator: string,
   catalogue: { [string]: Field },
   base: { string },
   declared: { any },
   added: { Transformer }
): (any) -> any
   local transformers =
      order(generator, { { id = "limits", run = limits } :: Transformer, table.unpack(added) })
   return function(request: any): any
      local form: Form
      local function copy(id: string): Field
         local field = catalogue[id]
            or error(`the generator '{generator}' has no field '{id}' to insert`, 0)
         return {
            id = field.id,
            kind = field.kind,
            random = field.random,
            default = field.default,
            values = table.clone(field.values),
         }
      end
      local function find(id: string): number?
         for at, field in ipairs(form.fields) do
            if field.id == id then
               return at
            end
         end
         return nil
      end
      form = {
         fields = {},
         limits = table.clone(declared),
         changed = request.changed,
         most = request.most,
         field = function(id)
            local at = find(id)
            return if at then form.fields[at] else nil
         end,
         remove = function(id)
            local at = find(id)
            if at then
               table.remove(form.fields, at)
            end
         end,
         insert = function(id, where)
            if find(id) then
               return
            end
            local at = if where.after
               then (find(where.after) or #form.fields) + 1
               elseif where.before then find(where.before) or #form.fields + 1
               else #form.fields + 1
            table.insert(form.fields, at, copy(id))
         end,
      }
      local settings: { [string]: any } = { [START] = request.players }
      for _, pair in ipairs(request.settings) do
         settings[pair.key] = pair.value
      end
      -- The form and settings as text, to tell whether a pass changed them.
      local function state(): string
         local parts = {}
         for _, field in ipairs(form.fields) do
            parts[#parts + 1] = field.id
         end
         local keys = {}
         for key in pairs(settings) do
            keys[#keys + 1] = key
         end
         table.sort(keys)
         for _, key in ipairs(keys) do
            parts[#parts + 1] = key .. "=" .. tostring(settings[key])
         end
         return table.concat(parts, "\n")
      end
      -- The chain runs on a fresh form until a pass changes neither the form
      -- nor the settings, so the form a change leads to is the one sent with
      -- it: the Map the 16-player shape shows comes in the same fit that
      -- moves the shape to it.
      local last: string? = nil
      for pass = 1, PASSES do
         form.fields, form.limits = {}, table.clone(declared)
         for _, id in ipairs(base) do
            form.fields[#form.fields + 1] = copy(id)
         end
         local changing = {}
         for _, transformer in ipairs(transformers) do
            local before = state()
            transformer.run(form, settings)
            if state() ~= before then
               changing[#changing + 1] = transformer.id
            end
         end
         local now = state()
         if now == last then
            break
         end
         if pass == PASSES then
            error(
               `the generator '{generator}' settles on no settings: {table.concat(changing, ", ")} keep changing them`,
               0
            )
         end
         last = now
      end

      local fields, out = {}, {}
      for _, field in ipairs(form.fields) do
         if settings[field.id] == nil then
            settings[field.id] = field.default
         end
         local allowed = {}
         for _, value in ipairs(field.values) do
            if not blocked(form, settings, field.id, value.value or 0) then
               allowed[#allowed + 1] = value.id
            end
         end
         fields[#fields + 1] = { id = field.id, values = allowed }
         out[#out + 1] = { key = field.id, value = tostring(settings[field.id]) }
      end
      local counts = {}
      for count = 1, request.most do
         if seat(form, settings, count) then
            counts[#counts + 1] = count
         end
      end
      return { settings = out, players = settings[START] or 0, fields = fields, counts = counts }
   end
end

return table.freeze(M)
