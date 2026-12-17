--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The wall's guard. An enemy soldier beside an unguarded wall piece takes
-- it, and a taken piece falls: an army outside the front walks in through
-- the gaps it takes. A soldier of the town's that can protect, standing
-- near a piece, keeps it. So while enemies stand near a stretch of the
-- wall, a line of foot stands on the town's side of it, close enough to
-- every piece there, and goes back to its force once they are gone. It
-- takes loose foot inside the front only: a squad is its force's to move,
-- and the army meeting the enemy in the field before the wall is not called
-- back through the gates for it.
local Enums = require "@lib/enums"
local world = require "@pkg/world"
local grid = require "@pkg/grid"
-- The cell the free foot is read by.
local POOL_CELL = 32
local units = require "@pkg/units"
local orders = require "@pkg/war/orders"
local walls = require "@pkg/economy/walls"
type Entity = world.Entity
type Point = world.Point

local wallguard = {}

local TASK = "wallguard"
local LOOK_SECONDS = 3
-- Enemies this near a wall cell outside the front make it threatened; a
-- threat is held this long after its last sighting.
local THREAT_REACH = 45
local HOLD_SECONDS = 30
-- Enemies are binned to squares this wide before the wall is measured
-- against them.
local BIN = 8
-- The guard stands this many cells inside the wall, so many to a point.
local DEPTH = 3
local A_POINT = 2
-- The most of the soldiers the guard takes, and how far from home it
-- takes them beyond the wall's own reach.
local SHARE = 0.25
local TAKE_REACH = 40
-- A guard this far off its point is sent back to it, no sooner than so
-- many seconds after it was last sent.
local OFF_POINT = 3
local AGAIN_SECONDS = 8

local looked = -math.huge
local threatened_at = -math.huge
local points: { Point } = {}
local held: { [number]: Point } = {}
local sent: { [number]: number } = {}
local posted = 0

-- Whether a soldier keeps a wall piece from being taken and is the
-- guard's to take.
local function protector(soldier: Entity): boolean
   if soldier.squad_id ~= 0 or not soldier.can_receive_orders then
      return false
   end
   local found = c3.data.definitions[soldier.definition]
   if found == nil or not found.object.capture.protects or found.object.capture.capturable then
      return false
   end
   local fact = world.fact(soldier)
   return fact ~= nil and not fact.mounted and not fact.artillery and not fact.mercenary
end

-- The squares holding enemy land soldiers seen outside the front.
local function threats(): { Point }
   local bins: { [number]: Point } = {}
   local list: { Point } = {}
   local reach = walls.radius + THREAT_REACH
   local troops: { world.Entity } = {}
   for _, cell in grid.near(world.troops, world.home.x, world.home.z, reach * 2) do
      for _, entity in cell.items do
         troops[#troops + 1] = entity
      end
   end
   for _, entity in troops do
      if world.distance(entity, world.home) > reach * 2 or walls.inside(entity) then
         continue
      end
      local fact = world.fact(entity)
      if fact == nil or fact.usage == Enums.ObjectUsage.Peasant then
         continue
      end
      local key = math.floor(entity.x / BIN) * 8192 + math.floor(entity.z / BIN)
      if bins[key] == nil then
         local at = {
            x = (math.floor(entity.x / BIN) + 0.5) * BIN,
            z = (math.floor(entity.z / BIN) + 0.5) * BIN,
         }
         bins[key] = at
         list[#list + 1] = at
      end
   end
   return list
end

local function release()
   units.release_all(TASK)
   held, sent = {}, {}
   points = {}
end

local function send(soldier: Entity, to: Point)
   if world.distance(soldier, to) <= OFF_POINT then
      return
   end
   if world.seconds - (sent[soldier.id] or -math.huge) < AGAIN_SECONDS then
      return
   end
   sent[soldier.id] = world.seconds
   orders.move({ soldier.id }, to, true)
end

function wallguard.think()
   if world.seconds - looked < LOOK_SECONDS then
      return
   end
   looked = world.seconds
   if walls.radius <= 0 then
      return
   end
   local protection = c3.data.rules.protection_radius
   -- Spaced so that the piece midway between two points is still within
   -- reach of one, with a margin for the soldiers' shuffle.
   local spacing = 2 * math.sqrt(math.max(1, protection * protection - DEPTH * DEPTH)) * 0.75
   local seen = walls.guard_points(threats(), THREAT_REACH, DEPTH, spacing)
   if #seen > 0 then
      points, threatened_at = seen, world.seconds
   elseif world.seconds - threatened_at > HOLD_SECONDS then
      if next(held) ~= nil then
         c3.report("wall-guard", { posted = 0, points = 0 })
         release()
         posted = 0
      end
      return
   end
   -- Those still held keep the nearest point that wants them.
   local wanted: { number } = {}
   for index in points do
      wanted[index] = A_POINT
   end
   local cap = math.ceil(#world.soldiers * SHARE)
   local guards: { [number]: Point } = {}
   local count = 0
   local owners = units.owners()
   local pool: { Entity } = {}
   local reach = walls.radius + TAKE_REACH
   for _, soldier in world.soldiers do
      local owner = owners[soldier.id]
      if owner == TASK then
         local best, least = 0, math.huge
         for index, point in points do
            local far = world.distance(soldier, point)
            if wanted[index] > 0 and far < least then
               best, least = index, far
            end
         end
         if best == 0 or count >= cap then
            units.release(soldier.id)
            continue
         end
         wanted[best] -= 1
         guards[soldier.id] = points[best]
         count += 1
         send(soldier, points[best])
      elseif
         (owner == nil or owner == "force")
         and protector(soldier)
         and world.distance(soldier, world.home) <= reach
         and walls.inside(soldier)
      then
         local order = soldier.order
         if order and order.kind == Enums.UnitOrderKind.Attack then
            continue
         end
         pool[#pool + 1] = soldier
      end
   end
   -- Each point short of guards takes the nearest free foot, read from the
   -- cells round it and wider until it has its guards: a town's foot is
   -- thousands late in a game, and every point weighed every one.
   local free = grid.new(POOL_CELL) :: grid.Grid<Entity>
   for _, soldier in pool do
      grid.add(free, soldier, soldier.x, soldier.z)
   end
   local taken: { [Entity]: boolean } = {}
   local left = #pool
   for index, point in points do
      local radius = POOL_CELL
      while wanted[index] > 0 and count < cap and left > 0 do
         local near: { Entity } = {}
         local far: { [Entity]: number } = {}
         for _, cell in grid.near(free, point.x, point.z, radius) do
            for _, soldier in cell.items do
               if taken[soldier] then
                  continue
               end
               local distance = world.distance(soldier, point)
               if distance <= radius then
                  near[#near + 1] = soldier
                  far[soldier] = distance
               end
            end
         end
         table.sort(near, function(a: Entity, b: Entity): boolean
            return far[a] < far[b]
         end)
         for _, soldier in near do
            if wanted[index] <= 0 or count >= cap then
               break
            end
            taken[soldier] = true
            left -= 1
            if not units.claim(TASK, "war", soldier.id) then
               continue
            end
            wanted[index] -= 1
            guards[soldier.id] = point
            count += 1
            send(soldier, point)
         end
         if radius > 2 * reach then
            break
         end
         radius *= 2
      end
   end
   for id in sent do
      if guards[id] == nil then
         sent[id] = nil
      end
   end
   held = guards
   if count ~= posted then
      posted = count
      c3.report("wall-guard", { posted = count, points = #points, soldiers = #world.soldiers })
   end
end

return wallguard
