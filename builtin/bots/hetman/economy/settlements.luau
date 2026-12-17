--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Look for a new production and delivery district beyond the centres
-- already working. The standing army and the centres' queues do not
-- decide whether safe land and continuing income can support it.
local Enums = require "@lib/enums"
local vec = require "@lib/vec"
local world = require "@pkg/world"
local levels = require "@pkg/levels"
local intel = require "@pkg/war/intel"
local treasury = require "@pkg/economy/treasury"
type Point = world.Point
local settlements = {}
local SURVEY = 20
local DISTRICT = 36
local FRONT_MARGIN = 12
local surveyed = -math.huge
local point: Point?
local count = 0
local productive = 0

-- A settlement ahead of the town needs a standing tower that can defend it.
-- A march or an unfinished site cannot promise cover for the builders.
function settlements.secure(at: Point): boolean
   if not world.safe(at, intel.near(at, DISTRICT)) then
      return false
   end
   local land = world.landmass(at)
   local forward = false
   for _, start in world.enemy_starts do
      if
         world.landmass(start) == land
         and world.distance(at, start) + FRONT_MARGIN < world.distance(world.home, start)
      then
         forward = true
         break
      end
   end
   if not forward then
      return true
   end
   for _, tower in world.standing(world.ROLE.tower) do
      local fact = world.fact(tower)
      if fact and world.distance(at, tower) <= fact.attack_range then
         return true
      end
   end
   return false
end

function settlements.exposed(at: Point): boolean
   return world.reach(at) >= DISTRICT and not settlements.secure(at)
end

local function site(definition: number, cooling: (Point) -> boolean): Point?
   local land = world.landmass(world.home)
   local rows = c3.query.base_spots({ landmass = land, danger = 0 }).spots
   local candidates: { { at: Point, score: number } } = {}
   local function offer(at: Point, value: number)
      local distance = world.reach(at)
      if distance < DISTRICT or not settlements.secure(at) or not world.home_route(at) then
         return
      end
      table.insert(
         candidates,
         { at = at, score = (distance + DISTRICT) / (1 + math.log(1 + value)) }
      )
   end
   for i = 1, rows.count do
      local at = rows:position(i)
      offer({ x = at.x, z = at.z }, rows:wood(i) + rows:stone(i) + rows:food(i) + rows:free(i))
   end
   -- A map can have few base spots. Survey the next ring of safe land
   -- around each operating centre as well, including space for new fields.
   for _, center in world.standing(world.ROLE.center) do
      for i = 0, 7 do
         local angle = math.pi * i / 4
         offer({
            x = center.x + DISTRICT * 1.5 * math.cos(angle),
            z = center.z + DISTRICT * 1.5 * math.sin(angle),
         }, 0)
      end
   end
   table.sort(candidates, function(a, b)
      return a.score < b.score
   end)
   for _, candidate in candidates do
      local at = vec.xz(candidate.at.x, candidate.at.z)
      local fits = c3.query.build_points {
         definition = definition,
         at = at,
         max_radius = 12,
         landmass = land,
         danger = 0,
         limit = 8,
      }
      for i = 1, fits.count do
         local pos = fits:position(i)
         local to = { x = pos.x, z = pos.z }
         if cooling(to) or world.reach(to) < DISTRICT or not settlements.secure(to) then
            continue
         end
         local route = c3.query.route(
            vec.xz(world.home.x, world.home.z),
            pos,
            { medium = Enums.ObjectMedium.Land, danger_weight = 1 }
         )
         if route.reachable and route.danger == 0 then
            return to
         end
      end
   end
   return nil
end

-- Fields, mines and traded surpluses can fund a town while its foresters
-- are doing other work. A worker actually gathering, or a staffed mine,
-- is evidence of production even during a busy purchasing interval.
local function producing(): boolean
   if world.miners > 0 then
      return true
   end
   for _, worker in world.peasants do
      if worker.extracting then
         return true
      end
   end
   return false
end

function settlements.survey(cooling: (Point) -> boolean)
   local minute = levels.settlement_minute
   if not minute or world.minutes < minute then
      point = nil
      table.clear(treasury.capital)
      return
   end
   if world.seconds - surveyed < SURVEY then
      return
   end
   local elapsed = math.min(SURVEY, world.seconds - surveyed)
   surveyed = world.seconds
   local centers = world.built(world.ROLE.center)
   if centers < 1 or #world.unfinished(world.ROLE.center) > 0 then
      productive = 0
      point = nil
      table.clear(treasury.capital)
      return
   end
   if producing() then
      productive += elapsed
   else
      productive = 0
   end
   if productive * levels.workforce < SURVEY * 2 then
      return
   end
   local builder = world.peasants[1]
   local menu = builder and c3.own.menu(builder.id, true)
   local offer: ObjectOption?
   for _, entry in (if menu then menu.options else {}) :: { ObjectOption } do
      if entry.definition and world.role_of(entry.definition) == world.ROLE.center then
         offer = entry
         break
      end
   end
   if
      not offer
      or not offer.definition
      or (
         offer.access ~= Enums.EconomyBlockReason.None
         and offer.access ~= Enums.EconomyBlockReason.InsufficientResources
      )
   then
      point = nil
      table.clear(treasury.capital)
      return
   end
   local index = world.index(offer.definition)
   if not point or centers ~= count or cooling(point) or not settlements.secure(point) then
      point = if index then site(index, cooling) else nil
   end
   count = centers
   if point then
      treasury.save_for(offer.costs, elapsed, levels.workforce)
      local paid = 1
      for _, cost in offer.costs do
         if cost.amount > 0 then
            paid = math.min(paid, (treasury.capital[cost.kind] or 0) / cost.amount)
         end
      end
      c3.report(
         "settlement",
         { centres = centers, funded = math.floor(100 * paid), x = point.x, z = point.z }
      )
   else
      table.clear(treasury.capital)
   end
end

function settlements.ready(offer: ObjectOption?): Point?
   if
      not point
      or not offer
      or offer.access ~= Enums.EconomyBlockReason.None
      or world.built(world.ROLE.center) ~= count
      or #world.unfinished(world.ROLE.center) > 0
   then
      return nil
   end
   for _, cost in offer.costs do
      if
         (treasury.capital[cost.kind] or 0) < cost.amount
         or (world.stock[cost.kind] or 0) - (treasury.operating[cost.kind] or 0) < cost.amount
      then
         return nil
      end
   end
   if not settlements.secure(point) or not world.home_route(point) then
      return nil
   end
   return point
end

function settlements.placed()
   point = nil
   table.clear(treasury.capital)
   surveyed = world.seconds
end

export type Saved = { site: Point, centres: number, productive: number, capital: { Cost } }

function settlements.save(): Saved?
   if not point then
      return nil
   end
   local capital = {}
   for kind, amount in treasury.capital do
      table.insert(capital, { kind = kind, amount = amount })
   end
   return { site = point, centres = count, productive = productive, capital = capital }
end

function settlements.load(saved: Saved?)
   point, count, productive, surveyed = nil, 0, 0, -math.huge
   table.clear(treasury.capital)
   if not saved then
      return
   end
   point, count, productive = saved.site, saved.centres, saved.productive
   for _, cost in saved.capital do
      treasury.capital[cost.kind] = cost.amount
   end
end

return settlements
