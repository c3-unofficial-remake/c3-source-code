--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The picture: what is known of the enemy that the forces act on, read
-- once a think. Here: the enemy's soldiers in sight on own ground, as
-- groups, and the horse an enemy is known to have.
-- Own ground is the base and the buildings nearer to it than to any
-- enemy's start: a building the army took in an enemy's town is not the
-- base, and an enemy by it is the army's fight, not a raid on the town.
local world = require "@pkg/world"
type Entity = world.Entity
type Point = world.Point
local intel = require "@pkg/war/intel"
local grid = require "@pkg/grid"

-- Soldiers that stand together: their middle, their force, how much of
-- it rides, and the enemy most of them are.
export type Group = {
   x: number,
   z: number,
   force: number,
   horse: number,
   owner: number,
   wall_intruder: Point?,
}

local picture = {
   -- The groups on own ground, the strongest first, with their force
   -- together, its middle and the enemy most of it is.
   groups = {} :: { Group },
   intruding = 0,
   intruders = {} :: { [number]: number },
}

-- Own ground: this near home, or this near a building further out. A
-- soldier this near a group's middle is of the group.
local HOME_RADIUS = 60
local BUILDING_RADIUS = 28
local GROUP_REACH = 32
local WORKER_REACH = 22

-- The cell of own ground a point is in, a building's radius wide.
local function cell(x: number, z: number): number
   return (math.floor(x / BUILDING_RADIUS) + 4096) * 8192 + math.floor(z / BUILDING_RADIUS) + 4096
end

-- The buildings of own ground as of the last think, by cell, and the cells
-- within two of theirs. A point is weighed against the cells round its own,
-- which rounding can put one further off: outside the near cells no
-- building is looked at. Every soldier is weighed a think.
local ground: { [number]: { Entity } } = {}
-- Each own building's margin of home over the nearest enemy start, by its
-- id, as of the starts' last move.
local margins: { [number]: number } = {}
local margins_at = -1
local margins_home: Point = { x = 0, z = 0 }
local near: { [number]: boolean } = {}

-- Whether a point is on own ground.
function picture.home(point: Point): boolean
   local x, z = point.x, point.z
   local home = world.home
   local dx, dz = x - home.x, z - home.z
   if math.sqrt(dx * dx + dz * dz) <= HOME_RADIUS then
      return true
   end
   if
      not near[(math.floor(x / BUILDING_RADIUS) + 4096) * 8192 + math.floor(z / BUILDING_RADIUS) + 4096]
   then
      return false
   end
   for across = -1, 1 do
      for along = -1, 1 do
         local held =
            ground[(math.floor((x + across * BUILDING_RADIUS) / BUILDING_RADIUS) + 4096) * 8192 + math.floor(
               (z + along * BUILDING_RADIUS) / BUILDING_RADIUS
            ) + 4096]
         if held == nil then
            continue
         end
         for _, building in held do
            local bx, bz = x - building.x, z - building.z
            if math.sqrt(bx * bx + bz * bz) <= BUILDING_RADIUS then
               return true
            end
         end
      end
   end
   return false
end

local function threatens_workers(point: Point, reach: number): boolean
   for _, peasant in world.peasants do
      if world.distance(point, peasant) <= reach then
         return true
      end
   end
   return false
end

function picture.threatens_town(point: Point, lead: number?): boolean
   local reach = WORKER_REACH + (lead or 0)
   if threatens_workers(point, reach) then
      return true
   end
   local centers = world.buildings[world.ROLE.center]
   if centers then
      for _, center in centers do
         if world.distance(point, center) <= reach then
            return true
         end
      end
   end
   return false
end

function picture.think(inside_wall: ((Point) -> boolean)?)
   -- The buildings of own ground by the cell they stand in: a soldier is
   -- weighed against those of the cells round it, not against the town.
   table.clear(ground)
   -- The margins are weighed from home: they hold while home and the
   -- starts stay where they were.
   local home_now = world.home
   if
      margins_at ~= world.starts_moved
      or margins_home.x ~= home_now.x
      or margins_home.z ~= home_now.z
   then
      table.clear(margins)
      margins_at, margins_home = world.starts_moved, { x = home_now.x, z = home_now.z }
   end
   local still: { [number]: number } = {}
   for _, list in world.buildings do
      for _, building in list do
         -- A building does not move: its margin holds until a start does.
         local margin = margins[building.id]
         if margin == nil then
            local _, weighed = intel.home_half(building)
            margin = weighed
         end
         still[building.id] = margin
         if margin >= 0 then
            local at = cell(building.x, building.z)
            local held = ground[at]
            if held == nil then
               held = {}
               ground[at] = held
            end
            held[#held + 1] = building
         end
      end
   end
   margins = still
   table.clear(near)
   for at in ground do
      for across = -2, 2 do
         for along = -2, 2 do
            near[at + across * 8192 + along] = true
         end
      end
   end
   -- The soldiers in sight on own ground: the troops of the cells round
   -- home and round each building of own ground, not every soldier seen.
   local candidates: { Entity } = {}
   local listed: { [Entity]: boolean } = {}
   local function gather(x: number, z: number, radius: number)
      for _, cell in grid.near(world.troops, x, z, radius) do
         for _, entity in cell.items do
            if not listed[entity] then
               listed[entity] = true
               candidates[#candidates + 1] = entity
            end
         end
      end
   end
   gather(world.home.x, world.home.z, HOME_RADIUS)
   -- A soldier within a building's radius of one in a cell stands within
   -- that radius plus half the cell's diagonal of the cell's middle.
   for _, held in ground do
      local first = held[1]
      local x = (math.floor(first.x / BUILDING_RADIUS) + 0.5) * BUILDING_RADIUS
      local z = (math.floor(first.z / BUILDING_RADIUS) + 0.5) * BUILDING_RADIUS
      gather(x, z, BUILDING_RADIUS * 2)
   end
   local groups: { Group } = {}
   local force = 0
   local by_owner: { [number]: number } = {}
   local facts = world.facts
   for _, entity in candidates do
      local fact = facts[entity.definition] or nil
      local strength = intel.force_of(fact)
      if strength <= 0 or not picture.home(entity) then
         continue
      end
      local soldier = {
         x = entity.x,
         z = entity.z,
         force = strength,
         owner = entity.owner,
         mounted = fact ~= nil and fact.mounted,
      }
      -- A group can straddle the wall while its middle stays outside.
      local wall_intruder = if inside_wall and inside_wall(entity) then entity else nil
      force += soldier.force
      by_owner[soldier.owner] = (by_owner[soldier.owner] or 0) + soldier.force
      local joined: Group?
      for _, group in groups do
         if world.distance(soldier, group) <= GROUP_REACH then
            joined = group
            break
         end
      end
      if joined then
         local whole = joined.force + soldier.force
         joined.x = (joined.x * joined.force + soldier.x * soldier.force) / whole
         joined.z = (joined.z * joined.force + soldier.z * soldier.force) / whole
         joined.force = whole
         joined.wall_intruder = joined.wall_intruder or wall_intruder
         if soldier.mounted then
            joined.horse += soldier.force
         end
      else
         groups[#groups + 1] = {
            x = soldier.x,
            z = soldier.z,
            force = soldier.force,
            horse = if soldier.mounted then soldier.force else 0,
            owner = soldier.owner,
            wall_intruder = wall_intruder,
         }
      end
   end
   table.sort(groups, function(a: Group, b: Group): boolean
      return a.force > b.force
   end)
   picture.groups, picture.intruding, picture.intruders = groups, force, by_owner
end

return picture
