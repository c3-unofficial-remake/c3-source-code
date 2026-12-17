--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

local Enums = require "@lib/enums"
local world = require "@pkg/world"
local units = require "@pkg/units"
local intel = require "@pkg/war/intel"
local orders = require "@pkg/war/orders"
local picture = require "@pkg/war/picture"
local claims = require "@pkg/economy/claims"
local memory = require "@pkg/strategy/memory"
type Point = world.Point
type Entity = world.Entity

local TASK = "detachment"
local FRONT_GAP = 30
local RIDER_LEAD = 14
local HOME_REACH = 75
local HOLD_SECONDS = 12
local GOAL_SHIFT = 8
local SLACK = 5
local MINIMUM = 90
local DEFENCE_SHARE = 0.28
local CLAIM_SHARE = 0.15
local DEFENCE_LIMIT = 1100
local CLAIM_LIMIT = 450
local RELIEF_LIMIT = 720
local RELIEF_SHARE = 0.22
local HOME_RESERVE_SHARE = 0.8
local CLAIM_HOLD_SECONDS = 75
local REGROUP_SECONDS = 12
local RELIEF_SECONDS = 30
local FALLBACK_SECONDS = 90
local SCREEN_DEPTH = 20
local APPROACH_FORCE = 150
local APPROACH_SECONDS = 120
local MARGIN = 1.45
local COVER_RADIUS = 16
local CLAIM_PRESSURE_RADIUS = claims.FRONTIER_MARGIN
local COMMAND_UNITS = 64

type Objective = {
   kind: "intercept" | "escort" | "retake" | "occupy",
   point: Point,
   enemy: number?,
   mounted: boolean?,
   id: number,
   force: number,
   expires: number,
}

type Relief = {
   regroup_until: number,
   initial: number,
   reinforced_at: number?,
   fallback: Point?,
   fallback_until: number?,
}
export type Saved =
   { objective: Objective?, soldiers: { number }, relief: Relief?, assigned: number }

type Band = {
   members: { Entity },
   ids: { number },
   point: Point,
   force: number,
   mounted: boolean,
   captures: boolean,
   held: boolean,
   idle: boolean,
   distance: number,
}

local current: Objective?
local relief: Relief?
local station: Point?
local held_ids: { [number]: boolean } = {}
local assigned = 0
local detachment = {}

local function can_capture(soldier: Entity): boolean
   local definition = c3.data.definitions[soldier.definition]
   return definition ~= nil
      and definition.object.capture.captures
      and not definition.object.capture.capturable
end

local function objective(front: picture.Group?, previous: Objective?): Objective?
   if world.economy.peace then
      return nil
   end
   if front then
      local threat: picture.Group?
      for _, group in picture.groups do
         if group == front then
            continue
         end
         local lead = if group.horse * 2 >= group.force then RIDER_LEAD else 0
         if world.distance(front, group) >= FRONT_GAP and picture.threatens_town(group, lead) then
            if
               previous
               and previous.kind == "intercept"
               and previous.id == group.owner
               and world.distance(previous.point, group) <= FRONT_GAP
            then
               threat = group
               break
            end
            threat = threat or group
         end
      end
      if threat then
         return {
            kind = "intercept",
            id = threat.owner,
            point = { x = threat.x, z = threat.z },
            force = threat.force,
            mounted = threat.horse * 2 >= threat.force,
            expires = world.seconds + HOLD_SECONDS,
         }
      end
      if
         previous
         and previous.kind == "intercept"
         and previous.expires > world.seconds
         and world.distance(front, previous.point) >= FRONT_GAP
      then
         return previous
      end
   end
   local request = claims.request
   local holding_until = if relief then relief.fallback_until else nil
   if previous and holding_until then
      local pressure = intel.near(previous.point, CLAIM_PRESSURE_RADIUS)
      if world.seconds < holding_until or (request == nil and pressure > 0) then
         return {
            kind = previous.kind,
            id = previous.id,
            enemy = previous.enemy,
            point = previous.point,
            force = pressure,
            expires = previous.expires,
         }
      end
   end
   -- Give the regrouped force time to reach its claim. A different mine can
   -- become the nearest request during a lull in the original attack.
   if
      previous
      and relief
      and world.seconds < relief.regroup_until + CLAIM_HOLD_SECONDS
      and (request == nil or request.id ~= previous.id)
   then
      return {
         kind = previous.kind,
         id = previous.id,
         enemy = previous.enemy,
         point = previous.point,
         force = intel.near(previous.point, CLAIM_PRESSURE_RADIUS),
         expires = previous.expires,
      }
   end
   if
      previous
      and previous.kind == "escort"
      and assigned > 0
      and claims.staffed[previous.id]
      and (request == nil or request.id ~= previous.id)
   then
      local pressure = intel.near(previous.point, CLAIM_PRESSURE_RADIUS)
      if pressure > assigned then
         return {
            kind = previous.kind,
            id = previous.id,
            enemy = previous.enemy,
            point = previous.point,
            force = pressure,
            expires = previous.expires,
         }
      end
   end
   if
      request
      and intel.home_half(request)
      and world.landmass(request) == world.landmass(world.home)
   then
      if request.enemy or request.hostile > 0 or claims.approach == nil then
         return {
            kind = request.action,
            id = request.id,
            enemy = request.enemy,
            point = { x = request.x, z = request.z },
            force = request.hostile,
            expires = world.seconds + CLAIM_HOLD_SECONDS,
         }
      end
   end
   if previous and previous.kind == "escort" and previous.expires > world.seconds then
      return {
         kind = "escort",
         id = previous.id,
         point = previous.point,
         force = 0,
         expires = previous.expires,
      }
   end
   local approach = claims.approach
   if approach then
      local expires = if previous
            and previous.kind == "occupy"
            and previous.id == approach.id
         then previous.expires
         else world.seconds + APPROACH_SECONDS
      return {
         kind = "occupy",
         id = approach.id,
         point = approach.point,
         force = approach.hostile,
         expires = expires,
      }
   end
   return nil
end

-- A formation stays with its present task if any member cannot move with it.
local function bands(
   goal: Objective,
   landmass: number,
   committed: { [number]: boolean }?,
   screen: Point?,
   front: Point?
): ({ Band }, number)
   local grouped: { [number]: Band } = {}
   local blocked_squads: { [number]: boolean } = {}
   local retake = goal.kind == "retake"
   for _, soldier in world.soldiers do
      local owner = units.owner(soldier.id)
      local held = owner == TASK or held_ids[soldier.id] == true
      local blocked = (owner ~= nil and owner ~= TASK and owner ~= "force")
         or (goal.kind ~= "intercept" and committed ~= nil and committed[soldier.id] == true)
         or (front ~= nil and not held and world.distance(soldier, front) <= COVER_RADIUS)
         or (soldier.order ~= nil and soldier.order.kind == Enums.UnitOrderKind.Guard)
         or (not held and world.distance(soldier, world.home) > HOME_REACH)
         or world.landmass(soldier) ~= landmass
      if blocked then
         if soldier.squad_id ~= 0 then
            blocked_squads[soldier.squad_id] = true
         end
         continue
      end
      local captures = retake and can_capture(soldier)
      if retake and soldier.squad_id == 0 and not captures then
         continue
      end
      local key = if soldier.squad_id == 0 then -soldier.id else soldier.squad_id
      local fact = world.fact(soldier)
      local mounted = fact ~= nil and fact.mounted
      local band = grouped[key]
      if band == nil then
         band = {
            members = {},
            ids = {},
            point = { x = 0, z = 0 },
            force = 0,
            mounted = mounted,
            captures = false,
            idle = true,
            held = false,
            distance = 0,
         }
         grouped[key] = band
      end
      table.insert(band.members, soldier)
      table.insert(band.ids, soldier.id)
      band.point.x += soldier.x
      band.point.z += soldier.z
      band.force += intel.force_of(fact)
      band.mounted = band.mounted and mounted
      band.captures = band.captures or captures
      band.idle = band.idle and soldier.order == nil
      band.held = band.held or held
   end
   local ready: { Band } = {}
   local total = 0
   for key, band in grouped do
      if not blocked_squads[key] and band.force > 0 and (not retake or band.captures) then
         band.point.x /= #band.members
         band.point.z /= #band.members
         band.distance = world.distance(band.point, screen or goal.point)
         ready[#ready + 1] = band
         total += band.force
      end
   end
   table.sort(ready, function(a: Band, b: Band): boolean
      if a.held ~= b.held then
         return a.held
      end
      if goal.kind == "intercept" and a.mounted ~= b.mounted then
         return a.mounted
      end
      if a.distance ~= b.distance then
         return a.distance < b.distance
      end
      return a.ids[1] < b.ids[1]
   end)
   return ready, total
end

local function advance(
   bands_to_move: { Band },
   point: Point,
   calm: boolean,
   slack: number,
   regrouping: boolean?
)
   local loose: { number } = {}
   for _, band in bands_to_move do
      if orders.due(band.ids[1], band.point, band.idle, point, slack, calm, regrouping) then
         if band.members[1].squad_id == 0 then
            loose[#loose + 1] = band.ids[1]
         else
            orders.move(band.ids, point, calm)
         end
      end
   end
   for first = 1, #loose, COMMAND_UNITS do
      orders.move(
         table.move(loose, first, math.min(first + COMMAND_UNITS - 1, #loose), 1, {}),
         point,
         calm
      )
   end
end

local function mine(goal: Objective): Entity?
   for _, building in world.strongholds do
      if building.id ~= goal.enemy then
         continue
      end
      local fact = world.fact(building)
      return if fact and fact.mine_resource ~= nil and fact.capturable then building else nil
   end
   return nil
end

local function capture(target: Entity, bands_to_move: { Band }, reach: number)
   if not target.visible then
      return
   end
   for _, band in bands_to_move do
      for _, member in band.members do
         if world.distance(member, target) < reach and can_capture(member) then
            c3.command.combat {
               unit_ids = { member.id },
               target_id = target.id,
               kind = Enums.CombatEntityCommandKind.Capture,
            }
            return
         end
      end
   end
end

local function relief_budget(total: number): number
   -- The known army can come onto our ground next. A visible incursion
   -- needs more than an equal force while the relief is away.
   local known = 0
   for _, enemy in intel.enemies do
      if enemy.alive then
         known = math.max(known, enemy.known)
      end
   end
   local home = math.max(known * HOME_RESERVE_SHARE, picture.intruding * MARGIN)
   return math.max(0, math.min(total * RELIEF_SHARE, total - home, RELIEF_LIMIT))
end

local function approach(point: Point, landmass: number): Point
   local length = world.distance(point, world.home)
   local step = math.min(1, SCREEN_DEPTH / math.max(1, length))
   return world.ground({
      x = point.x + (world.home.x - point.x) * step,
      z = point.z + (world.home.z - point.z) * step,
   }, landmass)
end

function detachment.think(front: picture.Group?, committed: { [number]: boolean }?)
   local previous = current
   local goal = objective(front, previous)
   local target = if goal and goal.kind == "retake" then mine(goal) else nil
   if goal and goal.kind == "retake" and target == nil then
      goal = if previous
            and previous.kind == "retake"
            and previous.id == goal.id
         then {
            kind = "escort",
            id = goal.id,
            point = goal.point,
            force = goal.force,
            expires = goal.expires,
         }
         else nil
   end
   if
      goal == nil
      and previous
      and previous.kind == "retake"
      and previous.expires > world.seconds
   then
      goal = {
         kind = "escort",
         id = previous.id,
         point = previous.point,
         force = 0,
         expires = previous.expires,
      }
   end
   local same = goal ~= nil
      and previous ~= nil
      and goal.id == previous.id
      and (goal.kind == previous.kind or (goal.kind == "escort" and previous.kind == "retake"))
      and world.distance(goal.point, previous.point) <= FRONT_GAP
   if previous and not same then
      units.release_all(TASK)
      table.clear(held_ids)
      assigned = 0
      station = nil
      relief = nil
   end
   current = goal
   if goal == nil then
      return
   end
   local landmass = world.landmass(world.home)
   if landmass == 0 or world.landmass(goal.point) ~= landmass then
      units.release_all(TASK)
      table.clear(held_ids)
      return
   end
   local intercept = goal.kind == "intercept"
   local mounted = intercept and goal.mounted
   local screen = if mounted then approach(goal.point, landmass) else nil
   local ready, total = bands(goal, landmass, committed, screen, if mounted then front else nil)
   local support, hostile = intel.forces(goal.point, COVER_RADIUS)
   local incoming = if goal.kind == "escort"
         and assigned > 0
         and claims.staffed[goal.id]
      then intel.near(goal.point, CLAIM_PRESSURE_RADIUS)
      else 0
   local opposition = math.max(hostile, goal.force, incoming)
   local wanted =
      math.max(if goal.kind == "occupy" then APPROACH_FORCE else MINIMUM, opposition * MARGIN)
   local cap = math.min(
      total * (if intercept then DEFENCE_SHARE else CLAIM_SHARE),
      if intercept then DEFENCE_LIMIT else CLAIM_LIMIT
   )
   if
      goal.kind == "occupy"
      and (
         opposition > math.max(cap, support)
         or world.seconds >= goal.expires and support < APPROACH_FORCE * 0.5
      )
   then
      -- Check before recording the setback, and never record an attempt of
      -- nobody: a zero baseline would let every later band count as more.
      local plan = { soldiers = 0, guns = 0, strength = assigned }
      local penalty, skip = memory.penalty(goal.point, "claim", plan, "mine/" .. goal.id)
      if assigned <= 0 or skip then
         if skip and skip ~= "held off" then
            memory.skip("claims", "claim", goal.kind, goal.point, plan, penalty, skip)
         end
         claims.prolong(goal.id, world.seconds + FALLBACK_SECONDS, true)
         units.release_all(TASK)
         table.clear(held_ids)
         current, relief, station, assigned = nil, nil, nil, 0
         return
      end
      claims.setback(goal.id, goal.point, assigned)
      local withdrawing: { Band } = {}
      for _, band in ready do
         if band.held then
            withdrawing[#withdrawing + 1] = band
         end
      end
      advance(
         withdrawing,
         world.ground(claims.fallback(goal.point, COVER_RADIUS), landmass),
         true,
         SLACK,
         true
      )
      return
   end
   local reinforcing = relief
   local budget = if reinforcing
         or ((goal.kind == "escort" or goal.kind == "retake") and assigned > 0)
      then relief_budget(total)
      else 0
   if
      reinforcing
      and reinforcing.fallback_until
      and world.seconds >= reinforcing.fallback_until
   then
      if wanted <= budget then
         reinforcing, relief = nil, nil
      else
         -- The force can keep the staffed fallback while the claim is
         -- still too costly. Check again when this hold expires.
         local until_seconds = world.seconds + FALLBACK_SECONDS
         reinforcing.fallback_until = until_seconds
         claims.prolong(goal.id, until_seconds)
      end
   end
   if
      not intercept
      and goal.kind ~= "occupy"
      and relief == nil
      and assigned > 0
      and opposition > math.max(assigned, support)
   then
      relief = {
         regroup_until = world.seconds + REGROUP_SECONDS,
         initial = assigned,
         reinforced_at = nil,
         fallback = nil,
      }
      c3.report("detachment-relief", {
         phase = "regroup",
         objective = goal.kind,
         force = assigned,
         enemy = opposition,
         x = goal.point.x,
         z = goal.point.z,
      })
      reinforcing = relief
   end
   if reinforcing then
      -- The existing relief can cover the town from a fallback within it.
      -- Keep those soldiers while they come back and draw no new recruits.
      local fallback = reinforcing.fallback
      local inside_town = fallback ~= nil and world.distance(fallback, world.home) <= HOME_REACH
      local reserved = if inside_town
         then math.max(reinforcing.initial, assigned)
         else reinforcing.initial
      cap = math.min(math.max(budget, reserved), total * RELIEF_SHARE, RELIEF_LIMIT)
      wanted = if inside_town
         then 0
         elseif fallback then math.min(reinforcing.initial, cap)
         else math.min(wanted, cap)
   end
   local selected: { Band } = {}
   local weight = 0
   local taking: { [number]: boolean } = {}
   if intercept or wanted <= cap then
      for _, band in ready do
         if weight + band.force > cap or (not band.held and weight >= wanted) then
            continue
         end
         if not band.held and band.force > wanted * MARGIN then
            continue
         end
         for _, id in band.ids do
            taking[id] = true
         end
         selected[#selected + 1] = band
         weight += band.force
      end
   end
   -- The claim is weighed with the band actually selected, not without a
   -- plan. After two failures under guns it goes only with clearly more.
   if not intercept then
      local occupy = goal.kind == "occupy"
      local key = (if occupy then "mine/" else "claim/") .. goal.id
      local plan = { soldiers = 0, guns = 0, strength = weight }
      local penalty, skip = memory.penalty(goal.point, "claim", plan, key)
      if skip then
         if skip ~= "held off" then
            memory.skip("claims", "claim", goal.kind, goal.point, plan, penalty, skip)
         end
         claims.prolong(goal.id, world.seconds + FALLBACK_SECONDS, occupy)
         units.release_all(TASK)
         table.clear(held_ids)
         current, relief, station, assigned = nil, nil, nil, 0
         return
      end
   end
   -- Its own are the ones it held: no walk over every soldier to find them.
   for id in held_ids do
      if not taking[id] and units.owner(id) == TASK then
         units.release(id)
      end
   end
   for id in taking do
      if units.owner(id) == "force" then
         units.release(id)
      end
      units.claim(TASK, "war", id)
   end
   held_ids = taking
   if math.abs(weight - assigned) >= MINIMUM / 2 or not same and weight > 0 then
      c3.report("detachment", {
         objective = goal.kind,
         force = weight,
         enemy = opposition,
         x = goal.point.x,
         z = goal.point.z,
      })
   end
   assigned = weight
   local falling_back = opposition > math.max(weight, support)
      or reinforcing ~= nil and world.seconds < reinforcing.regroup_until
   local point = goal.point
   if reinforcing then
      if
         weight > reinforcing.initial
         and reinforcing.reinforced_at == nil
         and world.seconds >= reinforcing.regroup_until
      then
         reinforcing.reinforced_at = world.seconds
         c3.report("detachment-relief", {
            phase = "reinforced",
            force = weight,
            before = reinforcing.initial,
            enemy = opposition,
            x = goal.point.x,
            z = goal.point.z,
         })
      end
      local resolved_by = (reinforcing.reinforced_at or reinforcing.regroup_until) + RELIEF_SECONDS
      local unsupported = #selected == 0
         or opposition > 0 and support < math.min(weight, reinforcing.initial)
      local home_needs_relief = budget <= reinforcing.initial
      if
         reinforcing.fallback == nil
         and (home_needs_relief or world.seconds >= resolved_by and (falling_back or unsupported))
      then
         local fallback = claims.fallback(goal.point, COVER_RADIUS)
         local until_seconds = world.seconds + FALLBACK_SECONDS
         reinforcing.fallback = fallback
         reinforcing.fallback_until = until_seconds
         claims.defer(goal.id, until_seconds, goal.point, assigned)
         c3.report("detachment-relief", {
            phase = "fallback",
            force = weight,
            enemy = opposition,
            x = goal.point.x,
            z = goal.point.z,
            to_x = fallback.x,
            to_z = fallback.z,
         })
      end
   end
   if #selected == 0 then
      return
   end
   local staging = screen ~= nil and opposition > support
   if staging and screen then
      -- Assigned strength can still be in the fight at the main front.
      -- Meet the riders from our side once the intercept can fight together.
      point = screen
   elseif reinforcing and reinforcing.fallback then
      falling_back, point = true, reinforcing.fallback
   elseif falling_back then
      if reinforcing == nil and not intercept then
         point = world.home
      else
         -- Hold the approach to the town if the troops at that position
         -- or the incoming detachment can meet the threat there.
         local fallback = approach(goal.point, landmass)
         local defenders, threat = intel.forces(fallback, COVER_RADIUS)
         point = if threat <= math.max(weight, defenders) then fallback else world.home
      end
   end
   if station and world.distance(station, point) <= GOAL_SHIFT then
      point = station
   end
   station = point
   if target and not falling_back then
      -- The coarse walkable cell need not put the capture within reach.
      local reach = c3.data.rules.capture_radius
      advance(selected, target, true, reach * 0.75)
      capture(target, selected, reach)
   else
      local calm = if staging
         then intel.near(point, COVER_RADIUS) == 0
         else falling_back or opposition == 0
      advance(selected, world.ground(point, landmass), calm, SLACK, staging or falling_back)
   end
end

-- Keep the home guard available at the town while the relief holds a
-- staffed fallback. It can still meet a force that passes that line.
function detachment.in_front_of_fallback(point: Point): boolean
   local mission, job = current, relief
   local fallback = if job then job.fallback else nil
   return mission ~= nil
      and job ~= nil
      and fallback ~= nil
      and assigned >= job.initial
      and world.distance(point, mission.point) <= CLAIM_PRESSURE_RADIUS
      and world.distance(point, world.home) > world.distance(fallback, world.home)
end

function detachment.save(): Saved
   local soldiers: { number } = {}
   for id in held_ids do
      soldiers[#soldiers + 1] = id
   end
   table.sort(soldiers)
   return { objective = current, soldiers = soldiers, relief = relief, assigned = assigned }
end

function detachment.load(state: Saved)
   current = state.objective
   relief = state.relief
   assigned = state.assigned
   for _, id in state.soldiers do
      held_ids[id] = true
   end
end

return detachment
