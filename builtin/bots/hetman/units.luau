--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The registry: every own unit has at most one owner, a task that claimed
-- it. A task takes a unit only through claim and gives it back through
-- release; a unit that died is nobody's. No other module keeps unit ids.
local world = require "@pkg/world"
type Entity = world.Entity
local units = {}

-- A task of a higher rank takes a unit from one of a lower rank.
local RANK = { guard = 3, war = 2, economy = 1 }

local owner: { [number]: string } = {}
local rank: { [number]: number } = {}

-- Forgets the units that are gone. living: every own object of this
-- think by its id.
function units.sync(living: { [number]: Entity })
   for id in owner do
      if not living[id] then
         owner[id] = nil
         rank[id] = nil
      end
   end
end

function units.owner(id: number): string?
   return owner[id]
end

-- Every unit's task by its id, for a loop over thousands of them to read
-- without a call each; never written but here.
function units.owners(): { [number]: string }
   return owner
end

-- Whether the task holds the unit now. kind is the task's rank: guard, war
-- or economy.
function units.claim(task: string, kind: "guard" | "war" | "economy", id: number): boolean
   local held = owner[id]
   if held == task then
      return true
   end
   if held ~= nil and RANK[kind] <= rank[id] then
      return false
   end
   owner[id] = task
   rank[id] = RANK[kind]
   return true
end

function units.release(id: number)
   owner[id] = nil
   rank[id] = nil
end

function units.release_all(task: string)
   for id, held in owner do
      if held == task then
         units.release(id)
      end
   end
end

-- The entities of a list a task holds, and those nobody holds.
function units.of(task: string, list: { Entity }): { Entity }
   local held: { Entity } = {}
   for _, entity in list do
      if owner[entity.id] == task then
         held[#held + 1] = entity
      end
   end
   return held
end

return units
