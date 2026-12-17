--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- What a layer finds, derives and changes rows with. A
-- row is named by its id, or by another field where it has none; any
-- other change is plain table code on the row.
local M = {}

-- The row a list holds under an id, or nil; field names what the rows
-- are named by where it is not their id.
function M.find<T>(list: { T }, id: string, field: string?): T?
   local named = field or "id"
   for _, row: any in ipairs(list) do
      if row[named] == id then
         return row
      end
   end
   return nil
end

-- The row a list holds under an id, to change it or to build on.
function M.get<T>(list: { T }, id: string, field: string?): T
   return M.find(list, id, field) or error("no row '" .. id .. "'", 2)
end

-- Adds a row under an id no row of the list has.
function M.add<T>(list: { T }, row: T): T
   local id = (row :: any).id or error("a row needs an id", 2)
   if M.find(list, id) then
      error("row '" .. id .. "' is already defined", 2)
   end
   list[#list + 1] = row
   return row
end

-- Puts a row in the place of the one a list holds under its id.
function M.replace<T>(list: { T }, row: T): T
   local id = (row :: any).id or error("a row needs an id", 2)
   for index, other: any in ipairs(list) do
      if other.id == id then
         list[index] = row
         return row
      end
   end
   return error("no row '" .. id .. "' to replace", 2)
end

local function copy(value: any): any
   if type(value) ~= "table" then
      return value
   end
   local copied = {}
   for key, item in pairs(value) do
      copied[key] = copy(item)
   end
   return copied
end

-- A list, or an empty table, which says so of whatever it replaces.
local function listed(value: { [any]: any }): boolean
   return value[1] ~= nil or next(value) == nil
end

local function extended(base: any, overrides: any): any
   local row = copy(base)
   for key, value in pairs(overrides) do
      local under = row[key]
      if
         type(value) == "table"
         and type(under) == "table"
         and not listed(value)
         and not listed(under)
      then
         row[key] = extended(under, value)
      else
         row[key] = copy(value)
      end
   end
   return row
end

-- extend(base) { fields }: a new row, the base with those fields over
-- it, block by block. A list is never merged: the fields' list replaces
-- the base's whole, and an empty table empties a list or a block. The
-- base is not changed.
function M.extend<T>(base: T): (T) -> T
   return function(overrides: T): T
      return extended(base, overrides)
   end
end

return M
