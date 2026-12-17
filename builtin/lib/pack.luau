--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Checks a value against a record type C# declares and packs it as
-- columns (C3LuaColumns reads them). C3.schema comes from the generated
-- records: per type, its fields in order as { name, kind, type, absent },
-- kind being b (boolean), n (number), i (integer), n? and i? (nil allowed),
-- s (string), a (an asset's key), e (an enum's number), r (record), r?
-- (nil allowed), l (a
-- list: type names its records, or as #kind its scalars; absent marks a
-- list that stays nil where an array would be empty), f (a reference:
-- type names the rows it points into) or fl (a list of references).
local C3 = require "@lib/shared"

local known: { [string]: { [string]: boolean } } = {}

-- Where the check is: field names and list positions from the root, joined
-- only when a record fails.
local path: { string | number }, depth = {}, 0
local function fail(message: string): never
   local where = tostring(path[1])
   for index = 2, depth do
      local step = path[index]
      where ..= if type(step) == "number" then "[" .. step .. "]" else "." .. step
   end
   error(where .. ": " .. message, 0)
end

-- Every asset key a checked record names.
local assets: { [string]: boolean } = {}

local function scalar(kind: string, value: any)
   if kind == "s" or kind == "a" then
      if type(value) ~= "string" then
         fail("expected a string, got " .. type(value))
      end
      if kind == "a" then
         assets[value] = true
      end
   elseif kind == "b" then
      if type(value) ~= "boolean" then
         fail("expected a boolean, got " .. type(value))
      end
   elseif type(value) ~= "number" or value ~= value then
      fail("expected a number, got " .. tostring(value))
   elseif string.byte(kind) == 105 and value % 1 ~= 0 then
      fail("expected an integer, got " .. value)
   end
end

-- References (kinds f and fl): a field holds the id of a row of the
-- nearest enclosing record's list of the type it names. scopes holds, per
-- row type, the id maps of the lists being checked, innermost last; found
-- holds each reference's position there, by its record and field or by
-- its list, for the encoder.
local scopes: { [string]: { { [string]: number } } } = {}
local found: { [any]: any } = {}

-- The row types some reference names: only their lists need ids.
local targets: { [string]: boolean }? = nil
local function referenced(): { [string]: boolean }
   if targets then
      return targets
   end
   local named: { [string]: boolean } = {}
   for _, fields: { { any } } in pairs(C3.schema) do
      for _, field in ipairs(fields) do
         if field[2] == "f" or field[2] == "fl" then
            named[field[3]] = true
         end
      end
   end
   targets = named
   return named
end

local function resolve(of: string, id: any): number
   if type(id) ~= "string" then
      fail("expected the id of a " .. of .. ", got " .. type(id))
   end
   local lists = scopes[of]
   local position = lists and lists[#lists] and lists[#lists][id]
   return position or fail("names no " .. of .. " '" .. id .. "'")
end

-- A nil field is its type's default, as for every record read from Lua.
local function check(name: string, record: any)
   if type(record) ~= "table" then
      fail("expected a record, got " .. type(record))
   end
   local fields: { { any } } = C3.schema[name]
   local names = known[name]
   if not names then
      local own: { [string]: boolean } = {}
      for _, field in ipairs(fields) do
         own[field[1]] = true
      end
      known[name] = own
      names = own
   end
   for key in pairs(record) do
      if not names[key] then
         fail("has no field '" .. tostring(key) .. "'")
      end
   end
   depth = depth + 1
   -- This record's lists of rows with an id are in scope for all it holds.
   local opened: { string } = {}
   for _, field in ipairs(fields) do
      local of, list = field[3], record[field[1]]
      if field[2] == "l" and type(list) == "table" and referenced()[of] then
         local ids: { [string]: number } = {}
         path[depth] = field[1]
         for index, row in ipairs(list) do
            local id = type(row) == "table" and row.id
            if type(id) ~= "string" or ids[id] then
               fail("[" .. index .. "] has no id of its own: '" .. tostring(id) .. "'")
            end
            ids[id] = index - 1
         end
         scopes[of] = scopes[of] or {}
         table.insert(scopes[of], ids)
         opened[#opened + 1] = of
      end
   end
   for _, field in ipairs(fields) do
      local key, kind = field[1], field[2]
      local value = record[key]
      path[depth] = key
      if kind == "f" then
         found[record] = found[record] or {}
         found[record][key] = if value == nil then -1 else resolve(field[3], value)
      elseif value == nil then
      elseif kind == "fl" then
         if type(value) ~= "table" then
            fail "expected a list"
         end
         local positions = table.create(#value)
         depth = depth + 1
         for index, id in ipairs(value) do
            path[depth] = index
            positions[index] = resolve(field[3], id)
         end
         depth = depth - 1
         found[value] = positions
      elseif kind == "r" or kind == "r?" then
         check(field[3], value)
      elseif kind == "l" then
         if type(value) ~= "table" or (value[1] == nil and next(value) ~= nil) then
            fail "expected a list"
         end
         local of = field[3]
         local item: string? = if string.byte(of) == 35 then string.sub(of, 2) else nil
         depth = depth + 1
         for index, entry in ipairs(value) do
            path[depth] = index
            if item then
               scalar(item, entry)
            else
               check(of, entry)
            end
         end
         depth = depth - 1
      else
         scalar(kind, value)
      end
   end
   for _, of in ipairs(opened) do
      table.remove(scopes[of])
   end
   depth = depth - 1
end

local EMPTY = {}

-- One column of scalars: values[index] for index 1..count.
local function column(out: { string }, kind: string, values: { any }, count: number)
   if kind == "s" or kind == "a" then
      -- Lengths, then the bytes; the largest length stands for nil.
      local lengths = buffer.create(count * 4)
      local texts = table.create(count)
      for index = 1, count do
         local value = values[index]
         buffer.writeu32(lengths, (index - 1) * 4, value and #value or 4294967295)
         texts[index] = value or ""
      end
      out[#out + 1] = buffer.tostring(lengths)
      out[#out + 1] = table.concat(texts)
   elseif kind == "b" then
      local flags = buffer.create(count)
      for index = 1, count do
         if values[index] then
            buffer.writeu8(flags, index - 1, 1)
         end
      end
      out[#out + 1] = buffer.tostring(flags)
   else
      -- A nil where the type allows one is not-a-number.
      local absent = #kind == 2 and 0 / 0 or 0
      local numbers = buffer.create(count * 8)
      for index = 1, count do
         buffer.writef64(numbers, (index - 1) * 8, values[index] or absent)
      end
      out[#out + 1] = buffer.tostring(numbers)
   end
end

local function encode(out: { string }, name: string, records: { any }, count: number)
   for _, field in ipairs(C3.schema[name]) do
      local key, kind = field[1], field[2]
      local values = table.create(count)
      for index = 1, count do
         values[index] = records[index][key]
      end
      if kind == "f" then
         for index = 1, count do
            values[index] = if found[records[index]] then found[records[index]][key] else -1
         end
         column(out, "n", values, count)
      elseif kind == "fl" then
         local counts = buffer.create(count * 4)
         local items: { any }, total = {}, 0
         for index = 1, count do
            local list = values[index] and found[values[index]]
            if list then
               buffer.writeu32(counts, (index - 1) * 4, #list)
               table.move(list, 1, #list, total + 1, items)
               total = total + #list
            elseif field[4] then
               buffer.writeu32(counts, (index - 1) * 4, 4294967295)
            end
         end
         out[#out + 1] = buffer.tostring(counts)
         column(out, "n", items, total)
      elseif kind == "r" or kind == "r?" then
         if kind == "r?" then
            column(out, "b", values, count)
         end
         for index = 1, count do
            values[index] = values[index] or EMPTY
         end
         encode(out, field[3], values, count)
      elseif kind == "l" then
         -- Every record's items in one table, behind each record's count; the
         -- largest count stands for a list that is absent.
         local counts = buffer.create(count * 4)
         local items: { any }, total = {}, 0
         for index = 1, count do
            local list = values[index]
            if list then
               buffer.writeu32(counts, (index - 1) * 4, #list)
               table.move(list, 1, #list, total + 1, items)
               total = total + #list
            elseif field[4] then
               buffer.writeu32(counts, (index - 1) * 4, 4294967295)
            end
         end
         out[#out + 1] = buffer.tostring(counts)
         local of = field[3]
         if string.byte(of) == 35 then
            column(out, string.sub(of, 2), items, total)
         else
            encode(out, of, items, total)
         end
      else
         column(out, kind, values, count)
      end
   end
end

-- checked, where given, is called between the check and the packing with
-- the asset keys the record names: it may still fill in what depends on
-- them.
return function(name: string, record: any, checked: (({ [string]: boolean }) -> ())?): string
   path[1], depth = name, 1
   table.clear(found)
   table.clear(assets)
   check(name, record)
   if checked then
      checked(assets)
   end
   local out: { string } = {}
   encode(out, name, { record }, 1)
   return table.concat(out)
end
