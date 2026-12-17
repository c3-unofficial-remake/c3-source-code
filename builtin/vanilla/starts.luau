--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- What a match starts with under each start option: the resources it
-- grants and, for the nations a layout names, the units it places around
-- the start, a letter of its mask each, by the legend.
local S = require "@original/sections"
local R = require "@original/rows"
local Resource = require("@lib/enums").ResourceKind
type Node = R.Node

local function grants(n: Node): { C3ResourceAmount }
   local amounts = {
      { resource = Resource.Food, value = R.int(n, "Food") },
      { resource = Resource.Wood, value = R.int(n, "Wood") },
      { resource = Resource.Stone, value = R.int(n, "Stone") },
      { resource = Resource.Gold, value = R.int(n, "Gold") },
      { resource = Resource.Iron, value = R.int(n, "Iron") },
      { resource = Resource.Coal, value = R.int(n, "Coal") },
   }
   local given = {}
   for _, amount in ipairs(amounts) do
      if amount.value ~= 0 then
         given[#given + 1] = amount
      end
   end
   return given
end

-- The starts of the file's entries the version of the original's data is
-- in the range of; nations gives a nation's id by its lowered name, and
-- start_option a start option's id by the original's startid.
return function(
   read: (string) -> string?,
   version: number,
   nations: { [string]: string },
   start_option: (number) -> string?
): { C3StartDefinition }
   local path = "data/game/var/startingsettings.cfg"
   local file = S.parse(path, read(path) or error("the game has no " .. path, 0))
   local reader = S.reader(function(): S.SectionFile
      return file
   end)

   local function legend(n: Node): C3StartLegend
      local nation = R.str(n, "countrysid")
      -- The original takes a role that is no number for none.
      return {
         key = R.str(n, "Key"),
         ai_role = tonumber(R.str(n, "Role")) or 0,
         object = R.str(n, "basename"),
         nation = if string.find(nation, "%S")
            then nations[string.lower(nation)] or error(
               "a start's legend names the unknown nation '" .. nation .. "'",
               0
            )
            else nil,
      }
   end

   local function layout(n: Node): C3StartLayout
      local allowed = {}
      for _, name in ipairs(R.opt_list(n, "allowedcountries", R.text) or {}) do
         local id = nations[string.lower(string.match(name, "^%s*(.-)%s*$") :: string)]
         if id then
            allowed[#allowed + 1] = id
         end
      end
      return {
         nations = allowed,
         legend = R.opt_list(n, "Legends", legend),
         mask = R.opt_list(n, "Mask", R.text),
      }
   end

   local starts: { C3StartDefinition } = {}
   for _, entry in
      ipairs(R.items(reader.first(path), "$", function(n: Node)
         return n
      end))
   do
      local from, to = R.int(entry, "dataversionmin", 0), R.int(entry, "dataversionmax", 0)
      local option = start_option(R.int(entry, "startid"))
      if option and ((from == 0 and to == 0) or (version >= from and version <= to)) then
         starts[#starts + 1] = {
            option = option,
            grants = R.opt_rec(entry, "addresources", grants),
            layouts = R.opt_list(entry, "Countries", layout),
         }
      end
   end
   return starts
end
