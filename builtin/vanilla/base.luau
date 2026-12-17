--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- What a data package builds on from the original's section files: a section of the game as a value, a new value from it
-- with a package's fields over it, and the functions the base game's own
-- rows are mapped from such values with. A value is never changed: one
-- file is read once, and what an extension leaves alone it shares.
local S = require "@original/sections"
local Materials = require "@vanilla/assets/materials"
local Objects = require "@vanilla/assets/objects"
local reader = require "@vanilla/assets/reader"
local M = {}

export type Section = S.Node

local sections: { [string]: Section } = {}

-- A file of the game as a value, by its path in ours or the original's
-- spelling: its sections by name, or its one section where it has no
-- names. With a key, a section of that name or a value in one, as the
-- original's own references name them.
function M.section(path: string, key: string?): Section
   local id = S.normalize(path) .. "\0" .. (key or "")
   local known = sections[id]
   if not known then
      known = if key then reader.at(path, key) else reader.whole(path)
      sections[id] = known
   end
   return known
end

-- extend(path, key) { fields } or extend(section) { fields }: a new
-- section value, the base with those fields over it, block by block; a
-- list replaces the base's whole. Fields have the original's names, in
-- any case.
function M.extend(from: string | Section, key: string?): ({ [any]: any }) -> Section
   local base: Section = if type(from) == "string" then M.section(from, key) else from
   return function(fields: { [any]: any }): Section
      return S.extend(base, fields)
   end
end

-- An object's row from a prop file's sections, with the models its
-- actor's name gives it: its construction and death stages and its
-- finished look, as the base game's own objects have.
function M.object(sections: Section): C3ObjectRow
   local row = Objects.object(sections)
   row.models = Objects.models(sections, "")
   return row
end
-- An actor's row from an actor file's section.
M.actor = Objects.actor
-- The animation cycles of a cycle file's section.
M.cycles = Objects.cycles
-- A material's row from a material section, under a library's name.
M.material = Materials.material

return M
