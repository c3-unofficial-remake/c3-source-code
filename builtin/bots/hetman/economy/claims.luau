--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

local Enums = require "@lib/enums"
local vec = require "@lib/vec"
local world = require "@pkg/world"
local units = require "@pkg/units"
local intel = require "@pkg/war/intel"
local picture = require "@pkg/war/picture"
local scars = require "@pkg/war/scars"
local memory = require "@pkg/strategy/memory"
type Point = world.Point

type State = "held" | "free" | "lost" | "taken" | "claimed"

export type Claim = {
   id: number,
   x: number,
   z: number,
   kind: C3ResourceKind,
   state: State,
   empty: boolean,
   enemy: number?,
   lost_at: number?,
}

export type Request = {
   id: number,
   x: number,
   z: number,
   action: "escort" | "retake",
   hostile: number,
   enemy: number?,
}

type History = { lost_at: number?, losses: number?, guard_until: number? }
type Watch = { id: number, x: number, z: number, guards: number, assigned: number? }
type Mine = { site: boolean, pit: world.Entity }
type Approach = { id: number, point: Point, hostile: number }
export type Saved = { [string]: History }

local claims = {
   REACH = 200,
   FRONTIER_MARGIN = 40,
   buildable = {} :: { [C3ResourceKind]: { Claim } },
   request = nil :: Request?,
   approach = nil :: Approach?,
   staffed = {} :: { [number]: boolean },
   watches = {} :: { [string]: Watch },
}

local LOOK_SECONDS = 5
local LIMIT = 160
local NEAR_REACH = 110
local DANGER_RADIUS = 30
local SCREEN_REACH = 60
local SETBACK_SECONDS = 75
local MAX_MINE_GUARDS = 3
local GUARD_WAIT_SECONDS = 90
local MINE_ROLES = { world.ROLE.gold_mine, world.ROLE.iron_mine, world.ROLE.coal_mine }

local looked = -math.huge
local history: Saved = {}

local function key(point: Point): string
   return math.floor(point.x * 2 + 0.5) .. "," .. math.floor(point.z * 2 + 0.5)
end

-- Ownership can change between the deposit survey and the next post orders.
function claims.watch_at(point: Point): Watch?
   return claims.watches[key(point)]
end

function claims.frontier(point: Point): boolean
   local own, margin = intel.home_half(point)
   return own and margin <= claims.FRONTIER_MARGIN
end

function claims.secure(point: Point): boolean
   if world.economy.peace then
      return true
   end
   local _, hostile = intel.forces(point, DANGER_RADIUS)
   return hostile == 0
      and c3.query.danger(vec.xz(point.x, point.z), Enums.ObjectMedium.Land).total == 0
end

-- A detachment that cannot hold its objective regroups at a worked mine
-- on the way home. Keep clear of the ground that drove it back.
function claims.fallback(goal: Point, clearance: number): Point
   local toward = world.distance(goal, world.home)
   local point, least = world.home, math.huge
   for _, role in MINE_ROLES do
      for _, mine in world.standing(role) do
         local pit = mine.mine
         local distance = world.distance(goal, mine)
         if
            pit == nil
            or pit.occupants == 0
            or distance <= clearance
            or distance >= least
            or world.distance(mine, world.home) >= toward
            or not claims.secure(mine)
            or world.home_route(world.ground(mine)) == nil
         then
            continue
         end
         point, least = { x = mine.x, z = mine.z }, distance
      end
   end
   return point
end

-- A claim that fell back at its mine failed there (strategy/memory): the
-- mine is let be so long, and its place weighs less after. strength: what
-- the claim brought.
local function failed(key: string, kind: string, at: Point, strength: number, seconds: number)
   memory.note({
      job = "claims",
      key = key,
      family = "claim",
      kind = kind,
      x = at.x,
      z = at.z,
      plan = { soldiers = 0, guns = 0, strength = strength },
      judge = "owner",
   }, "failure", "fell back")
   memory.hold(key, seconds)
end

function claims.setback(id: number, at: Point, strength: number)
   failed("mine/" .. id, "occupy", at, strength, SETBACK_SECONDS)
   if claims.approach and claims.approach.id == id then
      claims.approach = nil
   end
end

function claims.defer(id: number, until_seconds: number, at: Point, strength: number)
   failed("claim/" .. id, "claim", at, strength, until_seconds - world.seconds)
   if claims.request and claims.request.id == id then
      claims.request = nil
   end
end

-- A fallback kept while the claim stays too costly: no new attempt, so no
-- new failure, only a longer hold. An approach to occupy uses the mine's key.
function claims.prolong(id: number, until_seconds: number, occupy: boolean?)
   memory.hold((if occupy then "mine/" else "claim/") .. id, until_seconds - world.seconds)
   if occupy then
      if claims.approach and claims.approach.id == id then
         claims.approach = nil
      end
   elseif claims.request and claims.request.id == id then
      claims.request = nil
   end
end

-- Screen the route out of a worked mine with walkable ground ahead of it.
-- A more advanced mine opens a new approach as the town gains ground.
local function approach(mines: { [string]: Mine }): Approach?
   if world.economy.peace then
      return nil
   end
   local home = world.home
   local enemy: Point?, nearest = nil, math.huge
   for index, start in world.enemy_starts do
      if not world.playing[world.enemy_slots[index]] then
         continue
      end
      local route = world.home_route(start)
      if route and route < nearest then
         enemy, nearest = start, route
      end
   end
   if enemy == nil and world.hidden_starts then
      enemy = intel.unexplored()
   end
   if enemy == nil then
      return nil
   end
   local best: Approach?, least = nil, math.huge
   local landmass = world.landmass(home)
   local home_to_enemy = world.distance(home, enemy)
   for _, mine in mines do
      local pit = mine.pit.mine
      local supply = mine.pit
      if mine.site or pit == nil or pit.occupants == 0 or memory.held("mine/" .. supply.id) then
         continue
      end
      local distance = world.distance(supply, enemy)
      if distance >= home_to_enemy or distance <= SCREEN_REACH then
         continue
      end
      local steps = SCREEN_REACH / distance
      local point = world.ground({
         x = supply.x + (enemy.x - supply.x) * steps,
         z = supply.z + (enemy.z - supply.z) * steps,
      }, landmass)
      local route = world.home_route(point)
      local far, advance = world.distance(point, home), world.distance(point, enemy)
      if
         route == nil
         or far >= advance
         or far < NEAR_REACH * 0.5
         or advance >= distance
         or world.distance(supply, point) > SCREEN_REACH * 1.5
         or c3.query.danger(vec.xz(point.x, point.z), Enums.ObjectMedium.Land).total > 0
      then
         continue
      end
      local _, hostile = intel.forces(point, DANGER_RADIUS)
      local score = advance + math.max(0, route - far) + hostile
      if score < least or score == least and best and supply.id < best.id then
         best, least = { id = supply.id, point = point, hostile = hostile }, score
      end
   end
   return best
end

-- The allies' towns: their starts and the town centres the team knows of
-- them. A deposit nearer one of them than the own town is the ally's to
-- take, as the original's AI keeps to the deposits round its own centre.
local function allied_towns(): { Point }
   local towns: { Point } = {}
   if world.ally_count == 0 then
      return towns
   end
   for _, start in world.allies do
      table.insert(towns, start)
   end
   local rows = c3.seen.objects { hostile = false, class = Enums.BotObjectClass.Building :: any }
   for index = 1, rows.count do
      if rows:owner(index) == c3.seat.slot then
         continue
      end
      local found = c3.data.definitions[rows:definition(index)]
      if found and found.object.usage == Enums.ObjectUsage.Center then
         local at = rows:position(index)
         table.insert(towns, { x = at.x, z = at.z })
      end
   end
   return towns
end

local function allied(point: Point, towns: { Point }): boolean
   local reach = world.reach(point)
   for _, town in towns do
      if world.distance(point, town) < reach then
         return true
      end
   end
   return false
end

-- Count posted protectors already at the deposit before committing builders.
local function waiting_for_guards(watch: Watch, past: History): boolean
   -- Start the wait when the deposit is safe to rebuild. Save its deadline
   -- so that a restore or another survey cannot restart the wait.
   local deadline = past.guard_until or world.seconds + GUARD_WAIT_SECONDS
   past.guard_until = deadline
   if world.seconds >= deadline then
      return false
   end
   if watch.assigned ~= nil and watch.assigned < watch.guards then
      return false
   end
   local own =
      c3.own.objects { at = vec.xz(watch.x, watch.z), radius = c3.data.rules.protection_radius }
   local count = 0
   for row = 1, own.count do
      if units.owner(own:id(row)) ~= "post" then
         continue
      end
      local found = c3.data.definitions[own:definition(row)]
      local capture = found and found.object.capture
      if capture and capture.protects and not capture.capturable then
         count += 1
         if count >= watch.guards then
            return false
         end
      end
   end
   return true
end

function claims.think()
   if world.seconds - looked < LOOK_SECONDS then
      return
   end
   looked = world.seconds

   local mines: { [string]: Mine } = {}
   for _, role in MINE_ROLES do
      for _, mine in world.standing(role) do
         mines[key(mine)] = { site = false, pit = mine }
      end
      for _, mine in world.unfinished(role) do
         mines[key(mine)] = { site = true, pit = mine }
      end
   end

   local enemy_mines: { [string]: number } = {}
   for _, building in world.strongholds do
      local fact = world.fact(building)
      if fact and fact.mine_resource ~= nil then
         enemy_mines[key(building)] = building.id
      end
   end

   local towns = allied_towns()
   local watches: { [string]: Watch } = {}
   local buildable: { [C3ResourceKind]: { Claim } } = {}
   local staffed: { [number]: boolean } = {}
   local request: Request?, request_score = nil, math.huge
   local previous = claims.request
   local rows = c3.seen.deposits {
      landmass = world.landmass(world.home),
      at = vec.xz(world.home.x, world.home.z),
      nearest = true,
      limit = LIMIT,
   }
   for index = 1, rows.count do
      local at = rows:position(index)
      local point = { x = at.x, z = at.z }
      local route = world.home_route(point)
      if route == nil then
         continue
      end
      local half, margin = intel.home_half(point)
      local far = world.distance(point, world.home)
      if not half and far >= NEAR_REACH then
         continue
      end

      local id, kind, position = rows:id(index), rows:kind(index), key(point)
      local mine, empty = mines[position], rows:free(index)
      local own = mine ~= nil
      local pit = if mine and not mine.site then mine.pit.mine else nil
      if pit and pit.occupants > 0 then
         staffed[id] = true
      end
      local enemy = if not own and not empty then enemy_mines[position] else nil
      local past = history[tostring(id)]
      if own then
         if past then
            past.lost_at, past.guard_until = nil, nil
         else
            history[tostring(id)] = {}
         end
      elseif past and past.lost_at == nil then
         past.lost_at = world.seconds
         past.losses = (past.losses or 0) + 1
      end
      local state: State = if own
         then "held"
         elseif past then "lost"
         elseif empty then "free"
         elseif enemy then "taken"
         else "claimed"
      local claim: Claim = {
         id = id,
         x = at.x,
         z = at.z,
         kind = kind,
         state = state,
         empty = empty,
         enemy = enemy,
         lost_at = if past then past.lost_at else nil,
      }

      local own_force, hostile = 0, 0
      if not world.economy.peace then
         own_force, hostile = intel.forces(point, DANGER_RADIUS)
      end
      local danger = if world.economy.peace then 0 else rows:danger(index)
      local free_ground = not own
         and empty
         and hostile == 0
         and danger == 0
         and (half or world.safe(point, 0, id))
         and not allied(point, towns)
      local guards = if past
            and past.losses
            and not world.economy.peace
         then math.min(1 + past.losses, MAX_MINE_GUARDS)
         else 0
      local watch: Watch? = nil
      if guards > 0 and (mine or free_ground) then
         local previous_watch = claims.watches[position]
         local target: Watch = if previous_watch and previous_watch.guards == guards
            then previous_watch
            else { id = id, x = point.x, z = point.z, guards = guards }
         watches[position], watch = target, target
      end
      -- Ground where the town lost men lately is not built on: the raid
      -- that killed them comes back for the mine's workers.
      if
         free_ground
         and not scars.scarred(point)
         and not (past and watch and waiting_for_guards(watch, past))
      then
         if buildable[kind] == nil then
            buildable[kind] = {}
         end
         table.insert(buildable[kind], claim)
      end
      local escorting = previous ~= nil and previous.id == id and previous.action == "escort"
      -- A hostile column can cross several untouched deposits. An escort
      -- covers our mine, a lost claim, or workers already on that ground.
      local threatened = hostile > 0
         and (escorting or hostile >= own_force)
         and (own or empty and (past ~= nil or picture.threatens_town(point)))
      local room = mine and mine.pit.mine
      local traffic = mine
         and (mine.site or room and room.capacity > 0 and room.occupants == 0)
         and #world.peasants > 0
         and margin <= claims.FRONTIER_MARGIN
         and not world.near(point)
      if
         half
         and not world.economy.peace
         and not memory.held("claim/" .. id)
         and (enemy or threatened or traffic and (escorting or own_force == 0))
      then
         -- A mine where claims failed lately is weighed as further off.
         local penalty = memory.penalty(point, "claim")
         local score = route
            + (if state == "lost" or state == "held" then 0 else claims.REACH)
            + penalty * claims.REACH
         if not enemy and not threatened then
            score += 2 * claims.REACH
         end
         if score < request_score then
            request_score = score
            request = {
               id = id,
               x = at.x,
               z = at.z,
               action = if enemy then "retake" else "escort",
               hostile = hostile,
               enemy = enemy,
            }
         end
      end
   end
   claims.buildable, claims.request, claims.staffed = buildable, request, staffed
   claims.watches = watches
   claims.approach = approach(mines)
end

function claims.save(): Saved
   return history
end

function claims.load(state: Saved)
   history = state
end

return claims
