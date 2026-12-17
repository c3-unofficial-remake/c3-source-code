--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The gameplay data stage's entry: the data packages build and change the
-- data as layers, the base game's first. The host takes the table this
-- returns and calls C3.run on the main coroutine, which reaches the host
-- only by yielding: "read" a file of the original game, "load" a chunk.
local C3 = require "@lib/shared"
local pack = require "@lib/pack"

local files: { [string]: string }, missing: { [string]: boolean } = {}, {}

-- A file of the game's data folder by the path the original's scripts
-- spell (".\data\cameras\camera.cfg"), or nil. Nothing else is readable:
-- the scripts also probe for the store's libraries beside the executable,
-- and the data must not depend on where the game was bought. An address,
-- "@game/data/..." or "@<Workshop item's addon id>/data/...", reads that
-- root's file alone, whatever is laid over it.
function C3.read(raw: string): string?
   local path = (string.gsub(string.gsub(raw, "\\", "/"), "^%./", ""))
   local inside = (string.gsub(path, "^@[%w%-]+/", ""))
   if not string.find(string.lower(inside), "^data/") or string.find(path, "..", 1, true) then
      return nil
   end
   local known: string? = files[path]
   if known ~= nil or missing[path] then
      return known
   end
   local content: string? = coroutine.yield("read", path)
   if content then
      files[path] = content
   else
      missing[path] = true
   end
   return content
end

function C3.load(name: string, source: string): (...any) -> ...any
   return coroutine.yield("load", name, source)
end

-- What the data leaves out or reads past, for the host to log once the
-- data is built: a metamethod cannot yield.
local warnings: { string } = {}
function C3.warn(message: string)
   warnings[#warnings + 1] = message
end

local function empty(): C3GameplayData
   return {
      objects = {},
      nations = {},
      weapons = {},
      projectiles = {},
      formations = {},
      sound_cues = {},
      starts = {},
   }
end

-- layers: Lua sources in order, each { id, source }; record: the type C#
-- reads the result as.
function C3.run(layers: { { id: string, source: string } }, record: string): (string, string)
   local data = empty()
   for _, entry in ipairs(layers) do
      local before: { [any]: boolean } = {}
      for _, row in ipairs(data.objects :: { C3ObjectDefinition }) do
         before[row] = true
      end
      for _, row in ipairs(data.nations :: { C3NationDefinition }) do
         before[row] = true
      end
      local ok, message: any = pcall(C3.load(entry.id, entry.source), data)
      if not ok then
         error(entry.id .. ": " .. tostring(message), 0)
      end
      -- An object and a nation name the package that defined them, whatever
      -- they were derived from.
      for _, row in ipairs(data.objects :: { C3ObjectDefinition }) do
         if not before[row] then
            row.package = entry.id
         end
      end
      for _, row in ipairs(data.nations :: { C3NationDefinition }) do
         if not before[row] then
            row.package = entry.id
         end
      end
   end
   for _, message in ipairs(warnings) do
      coroutine.yield("warn", message)
   end
   return pack(record, data), pack("C3MapImportData", C3.map_import or {})
end

return C3
