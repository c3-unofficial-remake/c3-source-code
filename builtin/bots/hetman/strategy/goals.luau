--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Cascading goal tree (HTN/GOAP-style decomposition of "victory") and
-- expected-value operation planner. Victory decomposes into four measured
-- goals: enemy_economy_crippled, enemy_army_destroyed, own_economy_ahead,
-- and own_territory_safe. Each spawns candidate operations that compete on
-- EV = value * success_chance - cost, with place memory feedback and UCB
-- exploration spreading attacks across distinct places.
local Enums = require "@lib/enums"
local vec = require "@lib/vec"
local world = require "@pkg/world"
local levels = require "@pkg/levels"
local opening = require "@pkg/opening"
type Point = world.Point
local intel = require "@pkg/war/intel"
local sight = require "@pkg/war/sight"
local strategy = require "@pkg/war/strategy"
local picture = require "@pkg/war/picture"
local force = require "@pkg/war/force"
local relief = require "@pkg/war/relief"
type Force = force.Force
type Job = force.Job
local claims = require "@pkg/economy/claims"
local enemies = require "@pkg/strategy/enemies"
local posture = require "@pkg/strategy/posture"
local memory = require "@pkg/strategy/memory"

export type GoalName =
   "enemy_economy_crippled"
   | "enemy_army_destroyed"
   | "own_economy_ahead"
   | "own_territory_safe"
export type OpKind =
   "raid_mine"
   | "hit_port"
   | "raid_peasants"
   | "siege_center"
   | "engage_army"
   | "expand"
   | "defend"
export type OpState = "active" | "engaged"

export type GoalStatus = {
   name: GoalName,
   satisfaction: number,
   urgency: number,
}

export type Candidate = {
   key: string,
   goal: GoalName,
   op_kind: OpKind,
   memory_kind: string,
   job: Job,
   x: number,
   z: number,
   place_id: number,
   owner: number,
   landmass: number,
   target_id: number?,
   base_value: number,
   defence: number,
   exposure: number,
   ev: number,
   success_chance: number,
   cost: number,
   why: string,
   -- The allied armies' strength fighting by it (main army only).
   support: number?,
   -- Its family in the failure memory.
   family: memory.Family?,
}

export type Operation = {
   id: number,
   key: string,
   goal: GoalName,
   op_kind: OpKind,
   memory_kind: string,
   job: Job,
   state: OpState,
   x: number,
   z: number,
   place_id: number,
   place_key: string,
   owner: number,
   landmass: number,
   target_id: number?,
   defence: number,
   ev: number,
   success_chance: number,
   why: string,
   started_at: number,
   deadline: number,
   counted: boolean,
   had_active_failure: boolean,
   prior_consec_failures: number,
   arrived_at: number?,
   first_defender_at: number?,
   response_origin: Point?,
   initial_strength: number,
   losses_own: number,
   losses_enemy: number,
   target_destroyed: boolean,
   support: number,
   family: memory.Family,
   -- The plan shared with the failure memory.
   plan: memory.Plan,
}

export type Saved = {
   active: { [string]: Operation },
   after: { [string]: number },
   reviewed: { [string]: number },
   empty: { [string]: boolean },
   recent: { { id: number, at: number } },
   ops_started: number,
   ops_succeeded: number,
   ops_failed: number,
   far_mine_raids: number,
   failed_repeats: number,
   failed_repeats_after_two: number,
   distinct_places: { string },
}

local goals = {
   tree = {} :: { [string]: GoalStatus },
   active = {} :: { [string]: Operation },
   ops_started = 0,
   ops_succeeded = 0,
   ops_failed = 0,
   far_mine_raids = 0,
   failed_repeats = 0,
   failed_repeats_after_two = 0,
   distinct_places = {} :: { [string]: boolean },
}

local TUNED_STRIKE = 1.3
local LEVEL_SCALE = levels.strike / TUNED_STRIKE

local ARRIVE_RADIUS = 55
local RESPONSE_RADIUS = 58
local MAX_OP_SECONDS = 200
local RAID_DURATION_LIMIT = 80
local CONFIRM_SECONDS = 10
local personality = require "@pkg/strategy/personality"
local PLAN_INTERVAL = 4
local REPLAN_AFTER_SUCCESS = 6
local REPLAN_AFTER_FAIL = 25
local REPLAN_AFTER_PREEMPT = 30
local MAX_WEAK_POINTS = 10
local MAX_SIGHT_TARGETS = 10
local MAX_SIGHT_GROUPS = 6
local DEPOSIT_CACHE_SECONDS = 20
local MIN_RIDER_STRENGTH = 48
local LOCAL_DEF_RADIUS = 36
local WIDE_DEF_RADIUS = 72
local ROUTE_CORRIDOR = 65
local RIDER_CORRIDOR = 35
local RIDER_ODDS = 2.0 * LEVEL_SCALE
local ASHORE_ODDS = 0.7 * LEVEL_SCALE
local TRAVEL_PER_UNIT = 0.055
local RISK_WEIGHT = 55
local RECENT_PLACE_SECONDS = 90
local FAR_MINE_RADIUS = 36
-- An allied army of this strength or more within this far of a target is
-- fighting there: the main army joins it at a target this near home, on
-- either half, counting this share of the ally's strength beside its own,
-- and values it the more by this bonus. Allies that fight one enemy each
-- on their own fronts are beaten one at a time.
local ALLY_ARMY_LEAST = 300
local ALLY_JOIN_RADIUS = 90
local ALLY_JOIN_REACH = 320
local ALLY_SHARE = 0.5
local ALLY_JOIN_BONUS = 0.6
-- Ahead of the enemies by these odds the main army goes for the town: its
-- centres and lines are worth so many times as much, and a target held by
-- under this share of the army's strength only this much.
local FINISH_ODDS = 2.5
-- Before this minute the odds weigh a guess of the enemy, not its army.
local FINISH_MINUTE = 5
local FINISH_BONUS = 4
local SMALL_SHARE = 0.15
local SMALL_WORTH = 0.25

local POSTURE_WEIGHTS: { [string]: { [string]: number } } = {
   pressure = {
      enemy_economy_crippled = 1.65,
      enemy_army_destroyed = 0.95,
      own_economy_ahead = 0.75,
      own_territory_safe = 1.25,
   },
   all_in = {
      enemy_economy_crippled = 1.05,
      enemy_army_destroyed = 1.65,
      own_economy_ahead = 0.45,
      own_territory_safe = 1.15,
   },
   boom = {
      enemy_economy_crippled = 0.70,
      enemy_army_destroyed = 0.40,
      own_economy_ahead = 1.50,
      own_territory_safe = 1.45,
   },
   defend = {
      enemy_economy_crippled = 0.55,
      enemy_army_destroyed = 0.50,
      own_economy_ahead = 0.90,
      own_territory_safe = 2.00,
   },
}

type CachedDeposit = {
   id: number,
   x: number,
   z: number,
   place_id: number,
   dist_town: number,
}

type DepositCache = {
   slot: number,
   land: number,
   at: number,
   items: { CachedDeposit },
}

local recent_places: { [number]: number } = {}
local replan_after: { [string]: number } = {}
local last_plan: { [string]: number } = {}
local empty_search: { [string]: boolean } = {}
local deposit_cache: DepositCache? = nil

local function offensive_op(kind: OpKind): boolean
   return kind == "raid_mine"
      or kind == "hit_port"
      or kind == "raid_peasants"
      or kind == "siege_center"
      or kind == "engage_army"
end

function goals.distinct_place_count(): number
   local count = 0
   for _ in goals.distinct_places do
      count += 1
   end
   return count
end

local function update_tree(active_posture: posture.Posture)
   local own = math.max(1, sight.own)
   local enemy_strength = math.max(1, sight.enemy)
   local primary = enemies.primary
   local eco_ratio = if primary then primary.eco_ratio else 1
   local weak_mines = if primary then primary.far_mines + primary.mines + primary.ports else 0
   local threat = picture.intruding
   for _, t in sight.threats do
      if t.hits or world.distance(t, world.home) <= 100 then
         threat = math.max(threat, t.strength)
      end
   end

   local sat_eco_crippled = math.clamp(
      1 - (1 / math.max(0.4, eco_ratio)) * 0.55 - math.min(0.45, weak_mines * 0.08),
      0.05,
      0.95
   )
   local sat_army_destroyed = math.clamp(own / (own + enemy_strength), 0.05, 0.95)
   local expand_drag = if claims.request ~= nil then 0.25 else 0
   local sat_own_eco = math.clamp(eco_ratio / 1.4 - expand_drag, 0.05, 0.95)
   local sat_safe = math.clamp(1 - threat / math.max(100, own * 0.5), 0.02, 1.0)

   local weights = POSTURE_WEIGHTS[active_posture] or POSTURE_WEIGHTS.pressure
   local function put(name: GoalName, sat: number)
      local w = weights[name] or 1
      goals.tree[name] = {
         name = name,
         satisfaction = sat,
         urgency = math.clamp((1 - sat) * w, 0.05, 2.2),
      }
   end
   put("enemy_economy_crippled", sat_eco_crippled)
   put("enemy_army_destroyed", sat_army_destroyed)
   put("own_economy_ahead", sat_own_eco)
   put("own_territory_safe", sat_safe)
end

local function place_busy(place_id: number, ignore_job: Job): boolean
   local now = world.seconds
   for job, op in goals.active do
      if job ~= ignore_job and op.place_id == place_id then
         return true
      end
   end
   local recent = recent_places[place_id]
   return recent ~= nil and now - recent < RECENT_PLACE_SECONDS
end

local function get_outer_deposits(primary: enemies.EnemyModel, land: number): { CachedDeposit }
   local now = world.seconds
   local cache = deposit_cache
   if
      cache
      and cache.slot == primary.slot
      and cache.land == land
      and now - cache.at < DEPOSIT_CACHE_SECONDS
   then
      return cache.items
   end
   local items: { CachedDeposit } = {}
   if not primary.start then
      return items
   end
   local deposits = c3.seen.deposits {
      landmass = land,
      at = vec.xz(primary.start.x, primary.start.z),
      radius = 150,
      nearest = false,
      limit = 12,
   }
   for index = 1, deposits.count do
      if deposits:free(index) then
         continue
      end
      local at = deposits:position(index)
      local pt: Point = { x = at.x, z = at.z }
      if intel.home_half(pt) then
         continue
      end
      local dist_town = world.distance(pt, primary.start)
      if dist_town < FAR_MINE_RADIUS then
         continue
      end
      items[#items + 1] = {
         id = deposits:id(index),
         x = pt.x,
         z = pt.z,
         place_id = memory.place_id(pt),
         dist_town = dist_town,
      }
   end
   deposit_cache = { slot = primary.slot, land = land, at = now, items = items }
   return items
end

local function score_candidate(
   cand: Candidate,
   f: Force,
   active_posture: posture.Posture,
   plan: memory.Plan
): Candidate
   local family: memory.Family = if cand.op_kind == "expand"
      then "claim"
      else memory.family_of(f.job)
   cand.family = family
   -- What failed here before as this force would try it now is not tried.
   local penalty, skip = memory.penalty(cand, family, plan, cand.key)
   if skip then
      memory.skip(f.job, family, cand.memory_kind, cand, plan, penalty, skip)
      cand.success_chance, cand.cost, cand.ev = 0, 0, -math.huge
      return cand
   end
   local urgency = if goals.tree[cand.goal] then goals.tree[cand.goal].urgency else 1
   local chance, loss_frac, ucb =
      memory.evaluate_place(cand, cand.memory_kind, family, f.strength, cand.defence)
   local spread = if place_busy(cand.place_id, f.job) then 0.55 else 1.0
   local dist = world.distance(f.center, cand)
   local travel_cost = dist * TRAVEL_PER_UNIT
   local risk_cost = loss_frac * (1 - chance) * RISK_WEIGHT

   -- Riders avoid heavily defended points; main avoids fights below its level-scaled ratio.
   if f.job == "riders" and cand.op_kind ~= "defend" then
      if cand.defence > f.strength * (0.75 / LEVEL_SCALE) then
         risk_cost += 70
      end
   elseif f.job == "main" and cand.op_kind ~= "defend" then
      local min_ratio = if active_posture == "all_in"
         then 0.90 * LEVEL_SCALE
         elseif active_posture == "pressure" then math.max(
            0.98 * LEVEL_SCALE,
            levels.press * 1.225
         )
         else 1.30 * LEVEL_SCALE
      if cand.defence > 0 and f.strength < cand.defence * min_ratio then
         risk_cost += 45 * (cand.defence * min_ratio / math.max(1, f.strength))
      end
   end

   local joined = if (cand.support or 0) > 0 then 1 + ALLY_JOIN_BONUS else 1
   -- Far ahead, the main army finishes the enemy's town: its centres and
   -- lines are worth the more, and a small group or a mine elsewhere is
   -- worth little to it (the riders and detachments are there for those).
   -- Many times stronger, it went across the map for a few soldiers seen
   -- there while the town stood open.
   local finishing = 1
   -- No enemy army left in sight or memory is as far ahead as it gets.
   if
      f.job == "main"
      and world.minutes >= FINISH_MINUTE
      and f.strength > 0
      and sight.own >= sight.enemy * FINISH_ODDS
   then
      finishing = if cand.op_kind == "siege_center"
         then FINISH_BONUS
         elseif cand.defence < f.strength * SMALL_SHARE then SMALL_WORTH
         else 1
   end
   local call = relief.call
   if
      call
      and f.job == "riders"
      and cand.owner == call.attacker
      and cand.op_kind ~= "defend"
      and world.distance(cand, call.point) > ALLY_JOIN_RADIUS
   then
      spread *= 1.6
   end
   local effective_value = cand.base_value
      * urgency
      * (0.7 + 0.45 * cand.exposure)
      * (1 + ucb)
      * spread
      * joined
      * finishing
   cand.success_chance = chance
   cand.cost = travel_cost + risk_cost
   cand.ev = effective_value * chance - cand.cost
   return cand
end

local function ring_defence(pt: Point): number
   local near = intel.near(pt, LOCAL_DEF_RADIUS)
   local wide = intel.near(pt, WIDE_DEF_RADIUS)
   return near + math.max(0, wide - near) * 0.75
end

local function response_defence(pt: Point, owner: number): number
   if owner <= 0 then
      return 0
   end
   local enemy = enemies.by_slot[owner]
   if enemy == nil or enemy.response_samples == 0 or enemy.response_seconds >= 45 then
      return 0
   end
   local origin = enemy.defence_origin
   local in_envelope = enemy.start and world.distance(pt, enemy.start) < 90
      or (origin ~= nil and world.distance(pt, origin) <= 110)
   if not in_envelope then
      return 0
   end
   return math.min(enemy.army * 0.15, 100) * (1 - enemy.response_seconds / 50)
end

-- Known enemy strength standing along the interior of the segment from -> to.
local function route_threat(from: Point, to: Point, width: number): number
   local dx = to.x - from.x
   local dz = to.z - from.z
   local len_sq = dx * dx + dz * dz
   if len_sq < 400 then
      return 0
   end
   local threat = 0
   local corridor_sq = width * width
   for _, group in sight.groups do
      if group.confidence < 0.4 then
         continue
      end
      local t = ((group.x - from.x) * dx + (group.z - from.z) * dz) / len_sq
      if t < 0.05 or t > 0.95 then
         continue
      end
      local px = from.x + dx * t - group.x
      local pz = from.z + dz * t - group.z
      if px * px + pz * pz <= corridor_sq then
         threat += group.strength * group.confidence
      end
   end
   return threat
end

local function main_allowed(
   pt: Point,
   defence: number,
   strength: number,
   stance: string,
   wanted: number,
   support: number
): boolean
   if stance == "prepare" then
      return false
   end
   if support > 0 and world.distance(pt, world.home) <= ALLY_JOIN_REACH then
      return defence == 0 or strength + support * ALLY_SHARE >= defence * wanted
   end
   if stance == "build" and not intel.home_half(pt) then
      return false
   end
   if
      stance == "press"
      and not intel.home_half(pt)
      and (strength < 160 or route_threat(world.home, pt, ROUTE_CORRIDOR) > strength * 0.6)
   then
      return false
   end
   return defence == 0 or strength >= defence * wanted
end

-- The allied armies on a landmass the team sees, strong enough to be a push.
type AlliedArmy = { x: number, z: number, strength: number }
local function allied_armies(land: number): { AlliedArmy }
   local found: { AlliedArmy } = {}
   if next(world.allies) == nil then
      return found
   end
   local rows = c3.seen.armies {
      relation = Enums.BotRelation.Ally :: any,
      medium = Enums.ObjectMedium.Land :: any,
      strength = ALLY_ARMY_LEAST,
   }
   for index = 1, rows.count do
      if rows:landmass(index) ~= land then
         continue
      end
      local at = rows:position(index)
      found[#found + 1] = { x = at.x, z = at.z, strength = rows:strength(index) }
   end
   return found
end

local function build_candidates(
   f: Force,
   active_posture: posture.Posture,
   stance: string,
   wanted: number,
   land: number
): { Candidate }
   local list: { Candidate } = {}
   local seen_keys: { [string]: boolean } = {}
   local seen_mine_places: { [number]: boolean } = {}
   local job: Job = f.job
   local is_riders = job == "riders"
   local is_main = job == "main"
   local is_landing = job == "landing"
   local main_attacks = is_main and stance == "attack"
   local allies: { AlliedArmy } = if is_main then allied_armies(land) else {}
   local plan = memory.plan(f)
   local function support_at(pt: Point): number
      local total = 0
      for _, army in allies do
         if world.distance(army, pt) <= ALLY_JOIN_RADIUS then
            total += army.strength
         end
      end
      return total
   end

   local function push(cand: Candidate)
      if is_main then
         cand.support = support_at(cand)
      end
      list[#list + 1] = score_candidate(cand, f, active_posture, plan)
      seen_keys[cand.key] = true
      if cand.op_kind == "raid_mine" then
         seen_mine_places[cand.place_id] = true
      end
   end

   -- def: the defence known at the point, or a function that weighs it,
   -- read only once the point is not turned away for less.
   local function check_defence(pt: Point, def: number | () -> number, owner: number): number?
      -- What the main army may not go to whatever the defence is turned
      -- away before the defence is weighed.
      if is_main then
         if stance == "prepare" then
            return nil
         end
         local by_ally = support_at(pt) > 0 and world.distance(pt, world.home) <= ALLY_JOIN_REACH
         if not by_ally and stance == "build" and not intel.home_half(pt) then
            return nil
         end
      end
      -- A short raid faces the local garrison and any proven fast
      -- response. The whole town reserve matters for a sustained assault.
      local known = if type(def) == "function" then def() else def
      local guards = if is_riders
         then intel.near(pt, LOCAL_DEF_RADIUS)
         else math.max(known, ring_defence(pt))
      local eff = guards + response_defence(pt, owner)
      if is_main then
         if not main_allowed(pt, eff, f.strength, stance, wanted, support_at(pt)) then
            return nil
         end
      elseif is_riders then
         if eff > 0 and f.strength < eff * RIDER_ODDS then
            return nil
         end
         if route_threat(f.center, pt, RIDER_CORRIDOR) > f.strength * 0.55 then
            return nil
         end
      elseif is_landing then
         if eff > 0 and f.strength < eff * ASHORE_ODDS then
            return nil
         end
      end
      return eff
   end

   -- 1. Top weak points from per-opponent enemy models (capped to MAX_WEAK_POINTS per enemy)
   if is_riders or is_landing or main_attacks or (is_main and stance == "press") then
      for _, enemy in enemies.list do
         if not enemy.alive then
            continue
         end
         local considered = 0
         for _, wp in enemy.weak_points do
            if wp.landmass ~= land then
               continue
            end
            if is_riders and (wp.kind == "center" or wp.kind == "lines") then
               continue
            end
            if considered >= MAX_WEAK_POINTS then
               break
            end
            considered += 1
            local pressure_target = wp.kind == "far_mine" or wp.kind == "peasants"
            if is_main and stance == "press" and not pressure_target then
               continue
            end
            local eff = check_defence(wp, wp.defence, wp.owner)
            if eff == nil then
               continue
            end
            local pid = memory.place_id(wp)
            if wp.kind == "far_mine" or wp.kind == "mine" then
               push {
                  key = "op:" .. wp.key,
                  goal = "enemy_economy_crippled",
                  op_kind = "raid_mine",
                  memory_kind = wp.kind,
                  job = job,
                  x = wp.x,
                  z = wp.z,
                  place_id = pid,
                  owner = wp.owner,
                  landmass = wp.landmass,
                  target_id = wp.id,
                  base_value = wp.value,
                  defence = eff,
                  exposure = wp.exposure,
                  ev = 0,
                  success_chance = 0,
                  cost = 0,
                  why = if wp.kind == "far_mine" then "raid far mine" else "raid mine",
               }
            elseif wp.kind == "port" then
               push {
                  key = "op:" .. wp.key,
                  goal = "enemy_economy_crippled",
                  op_kind = "hit_port",
                  memory_kind = "port",
                  job = job,
                  x = wp.x,
                  z = wp.z,
                  place_id = pid,
                  owner = wp.owner,
                  landmass = wp.landmass,
                  target_id = wp.id,
                  base_value = wp.value,
                  defence = eff,
                  exposure = wp.exposure,
                  ev = 0,
                  success_chance = 0,
                  cost = 0,
                  why = "hit port",
               }
            elseif wp.kind == "peasants" then
               push {
                  key = "op:" .. wp.key,
                  goal = "enemy_economy_crippled",
                  op_kind = "raid_peasants",
                  memory_kind = "peasants",
                  job = job,
                  x = wp.x,
                  z = wp.z,
                  place_id = pid,
                  owner = wp.owner,
                  landmass = wp.landmass,
                  target_id = nil,
                  base_value = wp.value,
                  defence = eff,
                  exposure = wp.exposure,
                  ev = 0,
                  success_chance = 0,
                  cost = 0,
                  why = "raid peasants",
               }
            elseif (wp.kind == "center" or wp.kind == "lines") and (main_attacks or is_landing) then
               push {
                  key = "op:" .. wp.key,
                  goal = "enemy_army_destroyed",
                  op_kind = "siege_center",
                  memory_kind = wp.kind,
                  job = job,
                  x = wp.x,
                  z = wp.z,
                  place_id = pid,
                  owner = wp.owner,
                  landmass = wp.landmass,
                  target_id = wp.id,
                  base_value = wp.value,
                  defence = eff,
                  exposure = wp.exposure,
                  ev = 0,
                  success_chance = 0,
                  cost = 0,
                  why = if wp.kind == "center" then "siege centre" else "hit lines",
               }
            end
         end
      end
   end

   -- 2. Enemy centers, lines & army groups from sight.targets (capped per kind so
   -- buildings never starve enemy army groups at the tail of sight.targets).
   -- Pressure can also contest a forward mine or screen a passing ally.
   if is_main or is_landing then
      local added_buildings, added_groups = 0, 0
      for _, target in sight.targets do
         if target.landmass ~= land then
            continue
         end
         if target.kind == "group" then
            if added_groups >= MAX_SIGHT_GROUPS then
               continue
            end
            local op_key = "op:" .. target.key
            if seen_keys[op_key] then
               continue
            end
            local eff = check_defence(target, function(): number
               return target.defence
            end, target.owner)
            if eff == nil then
               continue
            end
            added_groups += 1
            push {
               key = op_key,
               goal = "enemy_army_destroyed",
               op_kind = "engage_army",
               memory_kind = "group",
               job = job,
               x = target.x,
               z = target.z,
               place_id = memory.place_id(target),
               owner = target.owner,
               landmass = target.landmass,
               target_id = nil,
               base_value = math.clamp(target.value, 25, 110),
               defence = eff,
               exposure = if intel.home_half(target) then 1.0 else 0.55,
               ev = 0,
               success_chance = 0,
               cost = 0,
               why = "engage enemy army",
            }
         elseif
            (target.kind == "center" or target.kind == "lines") and (main_attacks or is_landing)
         then
            if added_buildings >= MAX_SIGHT_TARGETS then
               continue
            end
            local op_key = "op:" .. target.key
            if seen_keys[op_key] then
               continue
            end
            local eff = check_defence(target, function(): number
               return target.defence
            end, target.owner)
            if eff == nil then
               continue
            end
            added_buildings += 1
            push {
               key = op_key,
               goal = "enemy_army_destroyed",
               op_kind = "siege_center",
               memory_kind = target.kind,
               job = job,
               x = target.x,
               z = target.z,
               place_id = memory.place_id(target),
               owner = target.owner,
               landmass = target.landmass,
               target_id = target.id,
               base_value = target.value,
               defence = eff,
               exposure = 0.5,
               ev = 0,
               success_chance = 0,
               cost = 0,
               why = "siege " .. target.kind,
            }
         end
      end
   end

   -- 3. An occupied deposit reports no owner. In a team game even one
   -- beyond our half can be an ally's. Use only identified enemy mines
   -- above whenever there is more than one possible owner across the map.
   if is_riders and opening.players == 2 then
      local primary = enemies.primary
      if primary and primary.alive and primary.start and world.landmass(primary.start) == land then
         local outer = get_outer_deposits(primary, land)
         for _, dep in outer do
            if seen_mine_places[dep.place_id] then
               continue
            end
            local pt: Point = { x = dep.x, z = dep.z }
            local eff = check_defence(pt, 0, primary.slot)
            if eff == nil then
               continue
            end
            push {
               key = "op:dep:" .. dep.id,
               goal = "enemy_economy_crippled",
               op_kind = "raid_mine",
               memory_kind = "far_mine",
               job = job,
               x = dep.x,
               z = dep.z,
               place_id = dep.place_id,
               owner = primary.slot,
               landmass = land,
               target_id = nil,
               base_value = 66,
               defence = eff,
               exposure = math.clamp(
                  0.7 + math.min(0.45, dep.dist_town / 160) + (if eff < 60 then 0.35 else 0),
                  0.2,
                  1.5
               ),
               ev = 0,
               success_chance = 0,
               cost = 0,
               why = "hunt far mine",
            }
         end
      end
   end

   -- 4. Expand / secure frontier deposit on own half (own_economy_ahead)
   if is_main and (active_posture == "boom" or active_posture == "pressure") then
      local req = claims.request
      if req and world.landmass(req) == land and intel.home_half(req) then
         local eff = check_defence(req, function(): number
            return intel.near(req, 40)
         end, 0)
         if eff ~= nil then
            push {
               key = "op:expand:" .. req.id,
               goal = "own_economy_ahead",
               op_kind = "expand",
               memory_kind = "expand",
               job = job,
               x = req.x,
               z = req.z,
               place_id = memory.place_id(req),
               owner = 0,
               landmass = land,
               target_id = req.enemy,
               base_value = if req.action == "retake" then 58 else 42,
               defence = eff,
               exposure = 0.85,
               ev = 0,
               success_chance = 0,
               cost = 0,
               why = "secure deposit",
            }
         end
      end
   end

   -- A blind advance is a bounded probe with the same admission checks
   -- and failure memory as an attack. Never relax the odds due to idleness.
   if
      is_main
      and #list == 0
      and (stance == "press" or stance == "attack")
      and f.strength >= 180
   then
      for _, enemy in enemies.list do
         local start = enemy.start
         if not enemy.alive or not start or world.landmass(start) ~= land then
            continue
         end
         local point = if stance == "attack"
            then start
            else world.ground({
               x = world.home.x + (start.x - world.home.x) * 0.62,
               z = world.home.z + (start.z - world.home.z) * 0.62,
            }, land)
         local eff = check_defence(point, 0, enemy.slot)
         if not eff then
            continue
         end
         push {
            key = "probe:" .. enemy.slot,
            goal = "enemy_army_destroyed",
            op_kind = "engage_army",
            memory_kind = "probe",
            job = job,
            x = point.x,
            z = point.z,
            place_id = memory.place_id(point),
            owner = enemy.slot,
            landmass = land,
            base_value = 68,
            defence = eff,
            exposure = 1,
            ev = 0,
            success_chance = 0,
            cost = 0,
            why = "probe the approach",
         }
      end
   end
   return list
end

local function is_target_gone(op: Operation): boolean
   local id = op.target_id
   if id == nil then
      return false
   end
   local row = c3.seen.object(id)
   if row == nil then
      return true
   end
   return not row:hostile(1)
end

local function confirm_op(op: Operation, strength: number)
   if op.counted then
      return
   end
   op.counted = true
   goals.ops_started += 1
   if offensive_op(op.op_kind) then
      goals.distinct_places[op.place_key] = true
      if op.memory_kind == "far_mine" then
         goals.far_mine_raids += 1
      end
      if op.had_active_failure then
         goals.failed_repeats += 1
      end
      if op.prior_consec_failures >= 2 then
         goals.failed_repeats_after_two += 1
      end
      posture.note_pressure()
   end
   -- The failure baseline is what the operation brought at its strongest,
   -- never the survivors left when it was judged: that would make the same
   -- replacement band look like a clearly stronger retry.
   op.plan.strength = math.max(op.plan.strength, strength)
end

local function finish_op(op: Operation, result: memory.OpResult, reason: string)
   confirm_op(op, op.initial_strength)
   local now = world.seconds
   if result == "failure" then
      goals.ops_failed += 1
   elseif result == "success" then
      goals.ops_succeeded += 1
   end
   local gains = op.losses_enemy + (if op.target_destroyed then 80 else 0)
   local response_s: number? = nil
   if op.arrived_at ~= nil and op.first_defender_at ~= nil then
      response_s = math.max(0, op.first_defender_at - op.arrived_at)
   end
   memory.close(op.id, result, reason, {
      losses_own = op.losses_own,
      losses_enemy = op.losses_enemy,
      gains = gains,
      response_seconds = response_s,
      response_origin = op.response_origin,
   })
   recent_places[op.place_id] = now
   replan_after[op.job] = now
      + (if result == "failure" then REPLAN_AFTER_FAIL else REPLAN_AFTER_SUCCESS)
   goals.active[op.job] = nil
end

function goals.abort(job: Job, preempted: boolean?)
   if preempted then
      local until_s = world.seconds + REPLAN_AFTER_PREEMPT
      if until_s > (replan_after[job] or -1e9) then
         replan_after[job] = until_s
      end
   end
   local op = goals.active[job]
   if op == nil then
      return
   end
   goals.active[job] = nil
   memory.close(
      op.id,
      "interrupted",
      if preempted then "preempted" else "dropped",
      { losses_own = op.losses_own, losses_enemy = op.losses_enemy, gains = op.losses_enemy }
   )
end

-- Tracks active operations against live force states and records outcomes into memory.
function goals.track(by_job: { [string]: Force })
   local now = world.seconds
   for job, op in goals.active do
      local record = memory.ops[job]
      if not record or record.id ~= op.id then
         goals.active[job] = nil
         replan_after[job] = now + REPLAN_AFTER_FAIL
         continue
      end
      op.losses_own, op.losses_enemy = record.losses_own, record.losses_enemy
      local f = by_job[job]
      if f == nil or f.count == 0 then
         if op.arrived_at ~= nil or op.losses_own > 0 then
            finish_op(op, "failure", "force wiped")
         else
            goals.abort(job :: Job, false)
         end
         continue
      end
      local dist = world.distance(f.center, op)
      if
         op.arrived_at == nil
         and (dist <= ARRIVE_RADIUS or (f.state == "engage" and dist <= ARRIVE_RADIUS * 1.6))
      then
         op.arrived_at = now
      end
      if record.contact and op.state == "active" then
         op.state = "engaged"
      end
      -- Count an op only once it has genuinely committed (arrived, engaged, or
      -- actively marched on this directive for CONFIRM_SECONDS without preempt).
      if not op.counted then
         local holding_directive = f.goal ~= nil and f.goal.key == op.key and f.state ~= "retreat"
         if
            op.arrived_at ~= nil
            or op.state == "engaged"
            or (holding_directive and now - op.started_at >= CONFIRM_SECONDS)
         then
            confirm_op(op, f.strength)
         end
      end
      -- Record first enemy defender response after arrival.
      if op.arrived_at ~= nil and op.first_defender_at == nil then
         local _, seen_def, def_pos = intel.groups(op, RESPONSE_RADIUS, RESPONSE_RADIUS * 1.4)
         if seen_def >= 20 then
            op.first_defender_at = now
            op.response_origin = def_pos
         end
      end
      -- Check if target building/mine was destroyed or captured once we are near it.
      if op.target_id and (record.destroyed or (op.arrived_at and world.by_id[op.target_id])) then
         op.target_destroyed = true
         finish_op(
            op,
            "success",
            if record.destroyed then "target destroyed" else "target captured"
         )
         continue
      end
      -- Force retreated = repelled unless it already won a solid hit-and-run trade.
      if f.state == "retreat" then
         local repelled = f.why == "losing the fight"
            or f.why == "outnumbered"
            or f.why == "soldiers ahead"
            or f.why == "standoff"
         if repelled then
            if op.target_destroyed or op.losses_enemy >= math.max(30, op.losses_own * 1.2) then
               finish_op(op, "success", "hit and run")
            elseif op.losses_enemy >= 20 and op.losses_enemy >= op.losses_own * 0.8 then
               finish_op(op, "partial", f.why)
            else
               finish_op(op, "failure", f.why)
            end
            continue
         end
      end
      -- Target cleared after arriving.
      if op.arrived_at ~= nil and f.state == "hold" and f.why == "target clear" then
         finish_op(
            op,
            if op.losses_enemy > 0 then "partial" else "unknown",
            "target no longer observed"
         )
         continue
      end
      -- Fight ended cleanly at target.
      if op.state == "engaged" and f.state == "regroup" and f.why == "fight over" then
         if op.losses_enemy == 0 and op.losses_own == 0 then
            finish_op(op, "unknown", "contact lost")
         elseif op.losses_enemy >= op.losses_own * 0.85 or op.target_destroyed then
            finish_op(op, "success", "fight won")
         else
            finish_op(op, "failure", "costly fight")
         end
         continue
      end
      -- Main engage_army disengaged after inflicting real damage.
      if
         op.op_kind == "engage_army"
         and op.state == "engaged"
         and f.state ~= "engage"
         and op.losses_enemy >= 40
      then
         finish_op(
            op,
            if op.losses_enemy >= op.losses_own * 0.9 then "success" else "failure",
            "engagement ended"
         )
         continue
      end
      -- Heavy losses while trying to take the target.
      if
         op.arrived_at ~= nil
         and op.initial_strength > 0
         and f.strength < op.initial_strength * 0.45
         and op.losses_own > op.losses_enemy * 1.1
      then
         finish_op(op, "failure", "heavy losses")
         continue
      end
      -- Riders finish a raid after RAID_DURATION_LIMIT on target instead of lingering to timeout.
      if
         op.job == "riders"
         and op.arrived_at ~= nil
         and now - op.arrived_at >= RAID_DURATION_LIMIT
      then
         if op.target_destroyed or op.losses_enemy >= math.max(30, op.losses_own * 1.15) then
            finish_op(op, "success", "raid trade won")
         elseif op.losses_enemy >= 20 and op.losses_enemy >= op.losses_own * 0.75 then
            finish_op(op, "partial", "raid damage")
         else
            finish_op(op, "failure", "raid stalled")
         end
         continue
      end
      -- Timed out chasing/stalled; judge arrived/engaged ops by actual combat trade.
      if
         op.memory_kind == "probe"
         and op.arrived_at
         and now - op.arrived_at > 15
         and not record.contact
      then
         memory.hold(op.key, RECENT_PLACE_SECONDS)
         finish_op(op, "unknown", "approach scouted")
         continue
      end
      if now >= op.deadline then
         if op.arrived_at ~= nil or op.losses_own > 0 or op.losses_enemy > 0 then
            if op.target_destroyed or op.losses_enemy >= math.max(50, op.losses_own * 1.2) then
               finish_op(op, "success", "trade won")
            elseif op.losses_enemy >= 30 and op.losses_enemy >= op.losses_own * 0.85 then
               finish_op(op, "partial", "even trade")
            else
               finish_op(op, "failure", "timed out")
            end
         else
            goals.abort(job :: Job, false)
            replan_after[job] = now + REPLAN_AFTER_SUCCESS
         end
      end
   end
end

local function start_op(cand: Candidate, f: Force): Operation
   local now = world.seconds
   local plan = memory.plan(f)
   local family: memory.Family = cand.family or memory.family_of(f.job)
   local id = memory.open {
      job = f.job,
      key = cand.key,
      family = family,
      kind = cand.memory_kind,
      x = cand.x,
      z = cand.z,
      target = cand.target_id,
      owner = cand.owner,
      plan = plan,
      judge = "owner",
   }
   local op: Operation = {
      id = id,
      key = cand.key,
      goal = cand.goal,
      op_kind = cand.op_kind,
      memory_kind = cand.memory_kind,
      job = f.job,
      state = "active",
      x = cand.x,
      z = cand.z,
      place_id = cand.place_id,
      place_key = memory.place_key(cand),
      owner = cand.owner,
      landmass = cand.landmass,
      target_id = cand.target_id,
      defence = cand.defence,
      ev = cand.ev,
      success_chance = cand.success_chance,
      why = cand.why,
      support = cand.support or 0,
      family = family,
      plan = plan,
      started_at = now,
      deadline = now + math.clamp(
         world.distance(f.center, cand) / (if f.job == "riders" then 3 else 1.5) + 60,
         90,
         MAX_OP_SECONDS
      ),
      counted = false,
      had_active_failure = memory.has_active_failure(cand, cand.family or memory.family_of(f.job)),
      prior_consec_failures = memory.consecutive_failures(
         cand,
         cand.family or memory.family_of(f.job)
      ),
      arrived_at = nil,
      first_defender_at = nil,
      response_origin = nil,
      initial_strength = f.strength,
      losses_own = 0,
      losses_enemy = 0,
      target_destroyed = false,
   }
   goals.active[f.job] = op
   return op
end

local function is_op_valid(
   op: Operation,
   f: Force,
   active_posture: posture.Posture,
   stance: string,
   wanted: number,
   land: number
): boolean
   if op.landmass ~= land then
      return false
   end
   if f.job == "main" then
      if active_posture == "defend" or stance == "prepare" then
         return false
      end
      if not main_allowed(op, 0, f.strength, stance, wanted, op.support) then
         return false
      end
   end
   if op.target_id ~= nil and op.arrived_at == nil and is_target_gone(op) then
      return false
   end
   -- Before arriving/engaging, abort if newly observed nearby defence or route
   -- blockers make the target hopeless.
   if op.arrived_at == nil and op.state == "active" then
      local live_def = if f.job == "riders"
         then intel.near(op, LOCAL_DEF_RADIUS) + response_defence(op, op.owner)
         else ring_defence(op)
      op.defence = live_def
      if f.job == "main" and live_def > 0 and f.strength * 1.25 < live_def * wanted then
         return false
      elseif f.job == "riders" then
         if live_def > 0 and f.strength * 1.25 < live_def * RIDER_ODDS then
            return false
         end
         if route_threat(f.center, op, RIDER_CORRIDOR) > f.strength * 0.65 then
            return false
         end
      end
   end
   return true
end

-- Only an empty search permits reconnaissance. A failed gate is binding,
-- even when a lower layer knows another way to pick the same target.
export type Decision =
   { kind: "commit", operation: Operation }
   | { kind: "continue", operation: Operation }
   | { kind: "hold", reason: string }
   | { kind: "replan", reason: string }

function goals.plan_for(
   f: Force,
   active_posture: posture.Posture,
   stance: string,
   wanted: number,
   land: number,
   peace_active: boolean
): Decision
   local now = world.seconds
   local current = goals.active[f.job]
   local function hold(reason: string): Decision
      if current then
         goals.abort(f.job, false)
      end
      return { kind = "hold", reason = reason }
   end
   if f.count == 0 or f.strength <= 0 then
      return hold "empty"
   end
   if peace_active or stance == "prepare" then
      return hold "peace"
   end
   if f.state == "retreat" or f.held_back.on then
      return hold "regroup"
   end
   if f.job == "riders" and f.strength < MIN_RIDER_STRENGTH then
      return hold "pack forming"
   end
   if f.job == "main" and strategy.riders_lead and not current then
      return hold "riders lead"
   end
   -- A rush read persists well after contact. Keep the main army home,
   -- but let a separate mounted party hit an exposed economy between waves.
   local counter = active_posture == "defend" and f.job == "riders"
   if active_posture == "defend" and f.job == "main" then
      return hold "protect home"
   end
   if counter then
      local threat = sight.threats[1]
      if picture.intruding > 0 or (threat and threat.hits) then
         return hold "protect home"
      end
   end
   if current then
      if not memory.is_open(current.id) or memory.held(current.key) then
         replan_after[f.job] = now + REPLAN_AFTER_PREEMPT
         return hold "objective suspended"
      end
      if
         current.state ~= "engaged"
         and not is_op_valid(current, f, active_posture, stance, wanted, land)
      then
         replan_after[f.job] = now + REPLAN_AFTER_SUCCESS
         return hold "conditions changed"
      end
      if current.target_id then
         local row = c3.seen.object(current.target_id)
         if row then
            local pos = row:position(1)
            current.x, current.z = pos.x, pos.z
         end
      end
      return { kind = "continue", operation = current }
   end
   if now < (replan_after[f.job] or -1e9) then
      return hold "cooldown"
   end
   local last = last_plan[f.job] or -math.huge
   if now - last < personality.interval(f.job, PLAN_INTERVAL * LEVEL_SCALE, last) then
      -- Keep the previous permission to scout until the next search.
      -- Sending a patrol home between searches reverses it every turn.
      if empty_search[f.job] and not counter then
         return { kind = "replan", reason = "scouting" }
      end
      return hold "review pending"
   end
   last_plan[f.job], empty_search[f.job] = now, false
   local candidates = build_candidates(f, active_posture, stance, wanted, land)
   local best: Candidate?, best_ev = nil, 0
   local min_ev = (
      if f.job == "riders"
         then 4
         elseif active_posture == "all_in" then 3
         elseif active_posture == "pressure" then 5
         else 18
   ) * LEVEL_SCALE
   for _, cand in candidates do
      if cand.ev > best_ev then
         best, best_ev = cand, cand.ev
      end
   end
   -- An undefended target on the main army's own half is taken whatever
   -- it is worth: with no defence there are no odds to weigh. This holds
   -- however long the army has stood, and for nothing defended.
   if best and (f.job :: string) == "main" and best.defence == 0 and intel.home_half(best) then
      best_ev = math.huge
   end
   if best and best_ev >= min_ev then
      return { kind = "commit", operation = start_op(best, f) }
   end
   if #candidates > 0 then
      return hold "insufficient value"
   end
   if counter then
      return hold "protect home"
   end
   empty_search[f.job] = true
   return { kind = "replan", reason = "no objective" }
end

function goals.think(by_job: { [string]: Force }, active_posture: posture.Posture)
   update_tree(active_posture)
   goals.track(by_job)
end

function goals.save(): Saved
   local places: { string } = {}
   for key in goals.distinct_places do
      places[#places + 1] = key
   end
   local recent = {}
   for id, at in recent_places do
      if world.seconds - at < RECENT_PLACE_SECONDS then
         table.insert(recent, { id = id, at = at })
      end
   end
   return {
      active = goals.active,
      after = replan_after,
      reviewed = last_plan,
      empty = empty_search,
      recent = recent,
      ops_started = goals.ops_started,
      ops_succeeded = goals.ops_succeeded,
      ops_failed = goals.ops_failed,
      far_mine_raids = goals.far_mine_raids,
      failed_repeats = goals.failed_repeats,
      failed_repeats_after_two = goals.failed_repeats_after_two,
      distinct_places = places,
   }
end

function goals.load(saved: Saved)
   goals.active = saved.active
   table.clear(goals.distinct_places)
   table.clear(recent_places)
   for _, place in saved.recent do
      recent_places[place.id] = place.at
   end
   replan_after, last_plan, empty_search = saved.after, saved.reviewed, saved.empty
   deposit_cache = nil
   goals.ops_started = saved.ops_started
   goals.ops_succeeded = saved.ops_succeeded
   goals.ops_failed = saved.ops_failed
   goals.far_mine_raids = saved.far_mine_raids
   goals.failed_repeats = saved.failed_repeats
   goals.failed_repeats_after_two = saved.failed_repeats_after_two
   for _, key in saved.distinct_places do
      goals.distinct_places[key] = true
   end
end

return goals
