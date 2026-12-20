--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Towers, as players raise them: in some games by the walls, beside the
-- gates an enemy at the wall comes for and along the front's arms
-- (economy/walls); in others, by the game's plan, inside the town on its
-- side toward the enemy,
-- where a boom keeps its hands under cover. Each placement is drawn once a
-- game (strategy/personality), so a town raises towers in some games and
-- not in others. A tower is built only from what the budget has spare once
-- the town, the lines and the research took theirs: its price is never kept
-- back for nor bought at the market, so it never slows the opening or the
-- army.
local Enums = require "@lib/enums"
local vec = require "@lib/vec"
local world = require "@pkg/world"
type Point = world.Point
type Entity = world.Entity
local units = require "@pkg/units"
local plan = require "@pkg/plan"
local levels = require "@pkg/levels"
local opening = require "@pkg/opening"
local build = require "@pkg/economy/build"
local personality = require "@pkg/strategy/personality"
local workers = require "@pkg/economy/workers"
local walls = require "@pkg/economy/walls"

local ROLE = world.ROLE

local towers = {
   -- The towers placed this game, by where.
   placed = { wall = 0, base = 0 } :: { [string]: number },
}

-- The share of games a town raises towers in its base, by its opening's
-- doctrine: a boom shelters behind them, a raid spends on riders instead;
-- a start too low for spare stone halves it. A town that walled raises
-- towers by its front in a share of games of its own.
local BASE_RATES: { [string]: number } = {
   protected_boom = 0.7,
   transition18 = 0.45,
   crossing = 0.35,
   pressure17 = 0.2,
   mounted_disruption = 0.1,
}
local LOW_SCALE = 0.5
local WALL_RATE = 0.6
-- Base towers wait for this minute, a boom's for an earlier one, and for
-- the first barracks. Every tower waits for a mature economy (economy/build): raised while the
-- army still grew, towers cost the town its first big fight in the games.
local BASE_MINUTE = 14
local BOOM_MINUTE = 8
-- A base tower stands so far from a town centre toward the enemy, the next
-- ones turned once and twice so far either side of that way; two towers
-- stand at least so far apart, and one this near the front's cells is the
-- front's.
local BASE_OUT = 16
local BASE_TURN = math.rad(55)
local APART = 14
local WALL_NEAR = 16
-- A site is asked for this near its spot, with so much free ground round
-- it, and kept off a mill's fields.
local SPOT_RADIUS = 5
local CLEARANCE = 1
local SPOTS = 12
local MILL_GROUND = c3.engine.mill_field_reach
-- The budget pays a tower so many times over before one goes up.
local SPARE_TIMES = 2
local HANDS = 4
local APPEAR_SECONDS = 40
-- A tower not placed waits so long before the next try, twice as long
-- after each failure in a row, at most so many times over: sites that
-- never appear walked a crew out every half minute for the rest of a game.
local RETRY_SECONDS = 30
local RETRY_DOUBLINGS = 3
-- A site refused, or one that never appeared, cools the ground round it
-- for so long: asked for again at once, the same place is refused again
-- every think, and its crew walks to it each time.
local COOL_SECONDS = 300
local TASK = "tower:new"

personality.register("base-towers", function(): number
   local rate = BASE_RATES[opening.doctrine] or 0
   return if opening.low then rate * LOW_SCALE else rate
end)

personality.register("wall-towers", function(): number
   return WALL_RATE
end)

type Project = { x: number, z: number, request: number, at: number, had: number }
local project: Project? = nil
local failed_at = -math.huge
local failures = 0

local function fail()
   failed_at = world.seconds
   failures = math.min(failures + 1, RETRY_DOUBLINGS)
end
local cooled: { { x: number, z: number, till: number } } = {}

local function cooling(point: Point): boolean
   for index = #cooled, 1, -1 do
      local area = cooled[index]
      if world.seconds >= area.till then
         table.remove(cooled, index)
      elseif world.distance(point, area) < SPOT_RADIUS then
         return true
      end
   end
   return false
end

-- The own towers, standing and being built.
local function own(): { Entity }
   local all = table.clone(world.standing(ROLE.tower))
   for _, site in world.unfinished(ROLE.tower) do
      all[#all + 1] = site
   end
   return all
end

local function apart(point: Point, from: { Entity }): boolean
   for _, tower in from do
      if world.distance(point, tower) < APART then
         return false
      end
   end
   return true
end

local function off_fields(point: Point): boolean
   for _, list in { world.standing(ROLE.mill), world.unfinished(ROLE.mill) } do
      for _, mill in list do
         if world.distance(point, mill) <= MILL_GROUND then
            return false
         end
      end
   end
   return true
end

-- The first point round a spot where the tower fits and that passes a
-- test.
local function fit(
   definition: number,
   at: Point,
   from: { Entity },
   test: (Point) -> boolean
): Point?
   local points = c3.query.build_points {
      definition = definition,
      at = vec.xz(at.x, at.z),
      max_radius = SPOT_RADIUS,
      clearance = CLEARANCE,
      landmass = world.landmass(world.home),
      danger = 0,
      limit = SPOTS,
   }
   for index = 1, points.count do
      local found = points:position(index)
      local point = { x = found.x, z = found.z }
      if apart(point, from) and not cooling(point) and test(point) then
         return point
      end
   end
   return nil
end

local function wall_site(definition: number, from: { Entity }): Point?
   for _, spot in walls.tower_spots() do
      if apart(spot, from) then
         local point = fit(definition, spot, from, function(point: Point): boolean
            return walls.tower_ground(point) and off_fields(point)
         end)
         if point then
            return point
         end
      end
   end
   return nil
end

local function enemy_way(from: Point): Point?
   local best: Point?, least = nil, math.huge
   for _, start in world.enemy_starts do
      local far = world.distance(from, start)
      if far < least then
         best, least = start, far
      end
   end
   return best
end

local function base_site(definition: number, from: { Entity }): Point?
   local centers = world.standing(ROLE.center)
   local enemy = enemy_way(world.home)
   if enemy == nil then
      return nil
   end
   table.sort(centers, function(a: Entity, b: Entity): boolean
      return world.distance(a, enemy) < world.distance(b, enemy)
   end)
   local function inside(point: Point): boolean
      return off_fields(point) and not walls.near_front(point, WALL_NEAR)
   end
   for _, center in centers do
      local toward = enemy_way(center) or enemy
      local angle = math.atan2(toward.z - center.z, toward.x - center.x)
      for _, turn in { 0, BASE_TURN, -BASE_TURN, 2 * BASE_TURN, -2 * BASE_TURN } do
         local spot = {
            x = center.x + BASE_OUT * math.cos(angle + turn),
            z = center.z + BASE_OUT * math.sin(angle + turn),
         }
         if apart(spot, from) then
            local point = fit(definition, spot, from, inside)
            if point then
               return point
            end
         end
      end
   end
   return nil
end

-- The crew that placed a site hands it to the site's own crew
-- (economy/build), as a site's builders do.
local function follow(placed: Project): boolean
   local rejected = world.refused(placed.request)
   local appeared = not rejected and world.count(ROLE.tower) > placed.had
   if not appeared and (rejected or world.seconds - placed.at > APPEAR_SECONDS) then
      units.release_all(TASK)
      project = nil
      fail()
      cooled[#cooled + 1] = { x = placed.x, z = placed.z, till = world.seconds + COOL_SECONDS }
      return true
   end
   if not appeared then
      return false
   end
   failures = 0
   local site: Entity?, nearest = nil, SPOT_RADIUS * 2
   for _, candidate in world.unfinished(ROLE.tower) do
      local far = world.distance(candidate, placed)
      if far <= nearest then
         site, nearest = candidate, far
      end
   end
   for _, peasant in units.of(TASK, world.peasants) do
      units.release(peasant.id)
      if site then
         units.claim("build:" .. site.id, "economy", peasant.id)
      end
   end
   project = nil
   return true
end

local function tower_option(): ObjectOption?
   local builder = world.peasants[1]
   local menu = builder and c3.own.menu(builder.id, true)
   if menu == nil then
      return nil
   end
   for _, entry in menu.options do
      local definition = entry and entry.definition
      if entry and definition and world.role_of(definition) == ROLE.tower then
         return entry
      end
   end
   return nil
end

function towers.think()
   local placed = project
   if placed and not follow(placed) then
      return
   end
   if
      not opening.towers
      or not build.mature_economy()
      or #world.unfinished(ROLE.tower) > 0
      or world.seconds - failed_at < RETRY_SECONDS * 2 ^ failures
   then
      return
   end
   local all = own()
   local by_wall = 0
   for _, tower in all do
      if walls.near_front(tower, WALL_NEAR) then
         by_wall += 1
      end
   end
   local spots = if by_wall < levels.towers then walls.tower_spots() else {}
   local wall = #spots > 0 and personality.on "wall-towers"
   local minute = if opening.doctrine == "protected_boom" then BOOM_MINUTE else BASE_MINUTE
   local base = #all - by_wall < levels.towers
      and world.minutes >= minute
      and world.built(ROLE.barracks) > 0
      and personality.on "base-towers"
   if not wall and not base then
      return
   end
   local offer = tower_option()
   if
      offer == nil
      or offer.access ~= Enums.EconomyBlockReason.None
      or not plan.affords(offer.costs, SPARE_TIMES)
   then
      return
   end
   local definition = world.index(offer.command_definition or offer.definition)
   if definition == nil then
      return
   end
   local kind = "wall"
   local point = if wall then wall_site(definition, all) else nil
   if point == nil and base then
      kind, point = "base", base_site(definition, all)
   end
   if point == nil then
      fail()
      return
   end
   local at = point :: Point
   local free = workers.available()
   table.sort(free, function(a: Entity, b: Entity): boolean
      return world.distance(a, at) < world.distance(b, at)
   end)
   local crew: { number } = {}
   for _, hand in free do
      if #crew >= HANDS then
         break
      end
      if units.claim(TASK, "economy", hand.id) then
         crew[#crew + 1] = hand.id
      end
   end
   if #crew == 0 then
      fail()
      return
   end
   plan.take(offer.costs)
   local request = c3.command.construct {
      builder_ids = crew,
      definition = offer.command_definition or offer.definition,
      ground = vec.xz(at.x, at.z),
   }
   project = {
      x = at.x,
      z = at.z,
      request = request,
      at = world.seconds,
      had = world.count(ROLE.tower),
   }
   towers.placed[kind] += 1
   c3.report("tower", { kind = kind, x = at.x, z = at.z, towers = #all + 1 })
end

return towers
