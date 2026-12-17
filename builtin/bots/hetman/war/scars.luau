--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The ground where the town's own men were hurt, remembered by place: each
-- own soldier or peasant that died, each place its soldiers were hit, and
-- each soldier the enemy's guns killed (war/fire) and each ferry sunk
-- with men aboard (war/landing) leaves a scar on its cell that fades by
-- half every so long. Rally points, routes, new
-- buildings and mine claims weigh it: an army whose rally stood under
-- cannon fire walked back into the guns once they were out of sight, and
-- workers went back to the patch raiders had cut them down at. Only the
-- town's own losses count, never what it did not see of the enemy.
local Enums = require "@lib/enums"
local vec = require "@lib/vec"
local world = require "@pkg/world"
local intel = require "@pkg/war/intel"
type Point = world.Point

local scars = {
   -- Scars left over the match, by kind.
   deaths = 0,
   hits = 0,
   gun_deaths = 0,
   ferries_sunk = 0,
}

local DIED = Enums.BotEventKind.Died :: any
local ATTACKED = Enums.BotEventKind.Attacked :: any
local Usage = Enums.ObjectUsage

-- Scars are kept on cells this large and read within this radius of a
-- point. A scar fades by half every so many seconds, and is dropped below
-- the least.
local CELL = 8
local RADIUS = 20
-- The width of ground one scar reads on: a straight walk past a cell
-- reads it this far along (scars.along).
scars.WIDTH = 2 * RADIUS
local HALF_LIFE = 240
local LEAST = 0.05
local PRUNE_SECONDS = 30
-- What each loss leaves: a soldier, a peasant, a cell where own soldiers
-- were hit in a think, and a soldier the guns killed, on top of its death,
-- on the guns' own account too. A hit cell counts where own soldiers
-- stand this near its middle: a hit row names no victim, and a wall or a
-- building shelled is no ground to keep off.
local SOLDIER = 1
local PEASANT = 0.5
local HIT = 0.25
local HIT_NEAR = 8
local GUN_DEATH = 1
-- Ground scarred this deep is where the town no longer gathers, builds or
-- claims; a route weighs each metre of ground this deep as so many more.
scars.SCARRED = 4
local ROUTE_WEIGHT = 4
-- A route's scars are read every so far along it.
local STEP = 8

type Cell = { x: number, z: number, value: number, guns: number, at: number }
local cells: { [number]: Cell } = {}
local pruned = -math.huge

local function key(cx: number, cz: number): number
   return (cx + 32768) * 65536 + (cz + 32768)
end

local function faded(value: number, since: number): number
   return value * 2 ^ (-(world.seconds - since) / HALF_LIFE)
end

-- Adds a scar at a point; guns: the enemy's guns did it.
function scars.wound(point: Point, weight: number, guns: boolean?)
   local cx, cz = math.floor(point.x / CELL), math.floor(point.z / CELL)
   local k = key(cx, cz)
   local cell = cells[k]
   local now = world.seconds
   if cell == nil then
      cell = { x = (cx + 0.5) * CELL, z = (cz + 0.5) * CELL, value = 0, guns = 0, at = now }
      cells[k] = cell
   end
   cell.value = faded(cell.value, cell.at) + weight
   cell.guns = faded(cell.guns, cell.at) + (if guns then weight else 0)
   cell.at = now
end

-- What an own object that died or was hit leaves: soldiers and peasants
-- only; a building lost is no ground to keep off.
local function weight_of(fact: world.Fact?): number
   if fact == nil or fact.building or fact.medium ~= Enums.ObjectMedium.Land then
      return 0
   end
   if fact.usage == Usage.Peasant then
      return PEASANT
   end
   if fact.armed then
      return SOLDIER
   end
   return 0
end

-- The own deaths and hits since the last think.
function scars.observe()
   local events = world.events
   local own = c3.seat.slot
   if events then
      for index = 1, events.count do
         local kind = events:kind(index) :: any
         if events:slot(index) ~= own then
            continue
         end
         if kind == DIED then
            local weight = weight_of(world.fact_of(world.name(events:definition(index))))
            if weight > 0 then
               local at = events:position(index)
               scars.wound({ x = at.x, z = at.z }, weight)
               scars.deaths += 1
            end
         elseif kind == ATTACKED then
            local at = events:position(index)
            local point = { x = at.x, z = at.z }
            if intel.forces(point, HIT_NEAR) > 0 then
               scars.wound(point, HIT)
               scars.hits += 1
            end
         end
      end
   end
   if world.seconds - pruned >= PRUNE_SECONDS then
      pruned = world.seconds
      for k, cell in cells do
         if faded(cell.value, cell.at) < LEAST then
            cells[k] = nil
         end
      end
   end
end

-- A soldier the enemy's guns killed (war/fire): it scars on their account.
function scars.gun_death(point: Point)
   scars.wound(point, GUN_DEATH, true)
   scars.gun_deaths += 1
end

-- A ferry sunk with men aboard: the place it went down is scarred ground
-- at once, whether or not the men's own deaths are told.
function scars.sunk(point: Point)
   scars.wound(point, scars.SCARRED)
   scars.ferries_sunk += 1
end

-- The scars within the radius of a point, of every kind and of the guns.
local function read(point: Point): (number, number)
   local total, guns = 0, 0
   local squared = RADIUS * RADIUS
   for cx = math.floor((point.x - RADIUS) / CELL), math.floor((point.x + RADIUS) / CELL) do
      for cz = math.floor((point.z - RADIUS) / CELL), math.floor((point.z + RADIUS) / CELL) do
         local cell = cells[key(cx, cz)]
         if cell == nil then
            continue
         end
         local dx, dz = cell.x - point.x, cell.z - point.z
         if dx * dx + dz * dz > squared then
            continue
         end
         total += faded(cell.value, cell.at)
         guns += faded(cell.guns, cell.at)
      end
   end
   return total, guns
end

-- How deep the ground round a point is scarred.
function scars.at(point: Point): number
   if next(cells) == nil then
      return 0
   end
   local total = read(point)
   return total
end

-- How deep the enemy's guns scarred the ground round a point.
function scars.guns_at(point: Point): number
   if next(cells) == nil then
      return 0
   end
   local _, guns = read(point)
   return guns
end

function scars.scarred(point: Point): boolean
   return scars.at(point) >= scars.SCARRED
end

-- The scars along a straight walk, in scarred metres: what a route through
-- them costs over its length.
function scars.along(from: Point, to: Point): number
   if next(cells) == nil then
      return 0
   end
   local far = world.distance(from, to)
   local steps = math.max(1, math.ceil(far / STEP))
   local total = 0
   for step = 1, steps do
      local share = (step - 0.5) / steps
      total += read { x = from.x + (to.x - from.x) * share, z = from.z + (to.z - from.z) * share }
   end
   return total * far / steps
end

-- What a walk along the points from a start costs: its length, and each
-- scarred metre ROUTE_WEIGHT more at the scarred depth.
function scars.cost(from: Point, points: { Point }): (number, number)
   local length, scarred, last = 0, 0, from
   for _, point in points do
      length += world.distance(last, point)
      scarred += scars.along(last, point)
      last = point
   end
   return length + scarred * ROUTE_WEIGHT / scars.SCARRED, scarred
end

-- A line of the report each minute.
local reported = -1
function scars.report()
   local minute = math.floor(world.minutes)
   if minute == reported then
      return
   end
   reported = minute
   local count, deep = 0, 0
   for _, cell in cells do
      count += 1
      if faded(cell.value, cell.at) >= scars.SCARRED then
         deep += 1
      end
   end
   c3.report("scars", {
      minute = minute,
      cells = count,
      deep = deep,
      deaths = scars.deaths,
      hits = scars.hits,
      gun_deaths = scars.gun_deaths,
      sunk = scars.ferries_sunk,
   })
end

function scars.draw()
   for _, cell in cells do
      local value = faded(cell.value, cell.at)
      if value >= scars.SCARRED / 4 then
         c3.draw {
            at = vec.xz(cell.x, cell.z),
            radius = CELL / 2,
            color = if value >= scars.SCARRED then 0xc02020 else 0x804040,
         }
      end
   end
end

return scars
