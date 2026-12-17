--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Where the original's text is and what its menus list: every locale's
-- text tables as files for the engine to read, and the battles and
-- campaigns with the tables their names come from.
local S = require "@original/sections"
local R = require "@original/rows"
type Node = R.Node

-- The codepage a locale's tables are written in.
local CODEPAGES = { cs = 1250, pl = 1250, ru = 1251, uk = 1251, tu = 1254 }

local function parent(path: string): string
   return (string.match(path, "^(.*)/[^/]*$")) or ""
end

local function name(path: string): string
   return (string.match(path, "[^/]*$")) :: string
end

-- The names in a folder of the game; a folder's own ends with a slash.
local function list(directory: string): { string }
   local names = {}
   for entry in string.gmatch(coroutine.yield("list", directory) or "", "[^\n]+") do
      names[#names + 1] = entry
   end
   return names
end

-- The file a path names under the stage's roots, or nil.
local function file(path: string): string?
   return coroutine.yield("file", path)
end

local function texts(reader: R.Reader, data: C3AssetData)
   -- The table the resources name sits in its locale's folder, among the
   -- other locales'.
   local default =
      parent(S.normalize(R.str(reader.first "data/resources/resource.lib", "LocaleTableFileName")))
   local root = parent(default)
   local english: { string } = {}
   for _, entry in ipairs(list(root .. "/en")) do
      local found = string.find(string.lower(entry), "%.txt$") and file(root .. "/en/" .. entry)
      if found then
         english[#english + 1] = found
      end
   end

   local locales: { C3LocaleRow } = {}
   for _, entry in ipairs(list(root)) do
      local locale = string.match(entry, "^(.*)/$")
      if locale then
         local tables: { C3TextTableRow } = {}
         -- A table of every layer that has it, the topmost first: a mod's
         -- table replaces the keys it has and leaves the others, as another
         -- mod's under it. A layer that ships the table compiled alone, as
         -- Mod 16 Players its upgrades, gives that.
         local function add(role: string, path: string)
            local before = #tables
            local compiled = (string.gsub(path, "%.txt$", ".lng"))
            for layer in
               string.gmatch(coroutine.yield("layers", path .. "\n" .. compiled) or "", "[^\n]+")
            do
               tables[#tables + 1] = { role = role, file = layer }
            end
            if #tables == before then
               tables[#tables + 1] = { role = role }
            end
         end
         local own = root .. "/" .. locale .. "/"
         for _, role in ipairs { "gui", "style", "tools", "new", "units", "misc", "upgrades" } do
            add(role, own .. role .. ".txt")
         end
         -- English ships its new and misc tables under needloc as well.
         add("needloc new", root .. "/needloc/new.txt")
         add("needloc misc", root .. "/needloc/misc.txt")
         locales[#locales + 1] = {
            locale = locale,
            code_page = CODEPAGES[string.lower(locale)] or 1252,
            tables = tables,
         }
      end
   end
   data.texts = { default_locale = name(default), locales = locales, english = english }
end

-- Missions -------------------------------------------------------------------
-- A battle's sides the room names: with one player a side, a position's
-- name names its map player, as `bat4.team2-p1.player5` names player4.
local function sides(n: Node): { C3MissionSideRow }
   local rows: { C3MissionSideRow } = {}
   for _, side in ipairs { "Team1", "Team2" } do
      for _, count in
         ipairs(R.opt_list(n, "Positions." .. side .. ".PlayersCounts", function(c: Node)
            return c
         end) or {})
      do
         if R.int(count, "Count") == 1 then
            for _, position in
               ipairs(R.opt_list(count, "PosList", function(p: Node)
                  return R.str(p, "LocaleName")
               end) or {})
            do
               local number = tonumber(string.match(position, "%.player(%d+)$"))
               if number then
                  rows[#rows + 1] = { player = "player" .. (number - 1), locale_name = position }
               end
            end
         end
      end
   end
   return rows
end

local function map_file(path: string): string?
   if not string.find(path, "%S") then
      return nil
   end
   local norm = S.normalize(path)
   local found = file(norm)
   if found then
      return found
   end
   for _, entry in ipairs(list "dlcs") do
      local dlc = string.match(entry, "^(.*)/$")
      if dlc then
         found = file("dlcs/" .. dlc .. "/" .. norm)
         if found then
            return found
         end
      end
   end
   return nil
end

local function mission(n: Node): C3MissionRow
   local map = R.str(n, "MapPath")
   return {
      name = R.str(n, "Name"),
      locale_name = R.str(n, "LocaleName"),
      locale_descr = R.str(n, "LocaleDescr"),
      locale_path = R.opt_str(n, "LocalePath"),
      map_path = map,
      map_file = map_file(map),
      locale_positions_path = R.str(n, "LocalePositionsPath", ""),
      sides = sides(n),
   }
end

-- A campaign as the original's menu lists it, or nil: one enabled and
-- visible, unlockable (locked by the mission it names) or requiring a
-- file that exists; its enabled
-- missions, each one the original unlocks by progress locked by the
-- mission it names; and none of a DLC whose maps are all missing, so a DLC
-- counts as owned when its maps are where the campaign names them.
local function campaign(n: Node): C3CampaignRow?
   local required = R.str(n, "RequireFile", "")
   local requires = string.find(required, "%S") ~= nil
   if not R.flag(n, "Enabled") then
      return nil
   end
   if
      not R.flag(n, "Visible")
      and not string.find(R.str(n, "RequireToVisible", ""), "%S")
      and not requires
   then
      return nil
   end
   if requires and file(S.normalize(required)) == nil then
      return nil
   end
   local shown, mapped = {}, false
   for _, entry in
      ipairs(R.list(n, "Missions", function(m: Node)
         return m
      end))
   do
      if R.flag(entry, "Enabled", true) then
         local row = mission(entry)
         if row.map_file then
            mapped = true
            if not R.flag(entry, "Visible", true) then
               row.locked_by = R.str(entry, "RequireToVisible", "")
            end
         end
         shown[#shown + 1] = row
      end
   end
   local dlc = string.match(R.str(n, "RequireDLC", ""), "^%s*(.-)%s*$") :: string
   if #shown == 0 or (dlc ~= "" and dlc ~= "0" or requires) and not mapped then
      return nil
   end
   local hidden = not R.flag(n, "Visible") and R.str(n, "RequireToVisible", "") or ""
   return {
      name = R.str(n, "Name"),
      locked_by = if string.find(hidden, "%S") then hidden else nil,
      locale_name = R.str(n, "LocaleName"),
      locale_descr = R.str(n, "LocaleDescr"),
      locale_path = R.str(n, "LocalePath"),
      missions = shown,
   }
end

local function missions(reader: R.Reader, data: C3AssetData)
   -- An install without a catalog lists nothing from it; one that does not
   -- map says why.
   local function catalog<T>(path: string, map: (Node, string) -> T): ({ T }?, string?)
      if not file(path) then
         return nil, nil
      end
      local read, result = pcall(function()
         return R.items(reader.first(path), "$", map)
      end)
      if read then
         return result, nil
      end
      return nil, tostring(result)
   end
   local battles, battles_error = catalog("data/game/var/battles.cfg", mission)
   local listed, campaigns_error = catalog(
      "data/game/var/campaigns.cfg",
      function(n: Node): { C3CampaignRow }
         local row = campaign(n)
         return if row then { row } else {}
      end
   )
   local campaigns: { C3CampaignRow }? = nil
   if listed then
      local shown: { C3CampaignRow } = {}
      for _, rows in ipairs(listed) do
         for _, row in ipairs(rows) do
            shown[#shown + 1] = row
         end
      end
      campaigns = shown
   end

   -- The text tables the catalogs name, with %lang% for the locale, and the
   -- tables beside each, which their texts may include: per locale, the
   -- text file beside the compiled table.
   local locales: { string } = {}
   for _, entry in ipairs((data.texts :: C3TextsRow).locales :: { C3LocaleRow }) do
      locales[#locales + 1] = entry.locale :: string
   end
   local tables, seen = {}, {}
   local function add(path: string?)
      if not path or not string.find(path, "%S") then
         return
      end
      local group = parent(S.normalize(path))
      if seen[string.lower(group)] then
         return
      end
      seen[string.lower(group)] = true
      local stems, known = {}, {}
      for _, locale in ipairs(locales) do
         for _, entry in ipairs(list((string.gsub(group, "%%lang%%", locale)))) do
            local stem = string.match(entry, "^(.*)%.[lL][nN][gG]$")
            if stem and not known[string.lower(stem)] then
               known[string.lower(stem)] = true
               stems[#stems + 1] = stem
            end
         end
      end
      for _, stem in ipairs(stems) do
         for _, locale in ipairs(locales) do
            local own = (string.gsub(group, "%%lang%%", locale)) .. "/" .. stem
            tables[#tables + 1] = {
               path = group .. "/" .. stem .. ".lng",
               group = group,
               table = stem,
               locale = locale,
               compiled = file(own .. ".lng") ~= nil,
               file = file(own .. ".txt"),
            }
         end
      end
   end
   for _, battle in ipairs(battles or {}) do
      add(battle.locale_path)
      add(battle.locale_positions_path)
   end
   for _, entry in ipairs(campaigns or {}) do
      add(entry.locale_path)
   end
   -- Per-mission dialog, objective and result text tables under missions/.
   add "data/locale/%lang%/missions/_"
   data.missions = {
      battles = battles,
      battles_error = battles_error,
      campaigns = campaigns,
      campaigns_error = campaigns_error,
      tables = tables,
   }
end

return { texts = texts, missions = missions }
