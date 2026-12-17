--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The one failure memory: every operation (an attack, a raid, a landing, a
-- claim on a mine) is logged as an intent, with what it brought, and its
-- outcome. Outcomes are kept by place and by a family of operations, so a
-- similar action at the same or a nearby place reads the same record. A
-- failure penalises the place for its family, more with each one in a row,
-- and the penalty fades with time; whoever picks a target reads it. Where
-- the enemy's guns or towers stood at the failures, an attempt that brings
-- no more than the last (no guns where none came, no clearly greater
-- strength) is skipped while the penalty lasts: an army that died twice at
-- one battery does not walk into it a third time as it was. The sea has
-- a rule of its own: after a landing wave lost at sea, no wave boards or
-- sails while that penalty lasts unless its escort at least matches the
-- enemy warships seen by the crossing, or clearly outweighs the escort
-- the lost wave had.
-- Also: a discounted UCB bandit over the places, per-kind Beta-prior
-- success rates and Lanchester square-law fight estimates for the goals.
-- Places and outcomes come only from what the team saw or did.
local Enums = require "@lib/enums"
local world = require "@pkg/world"
type Point = world.Point
local intel = require "@pkg/war/intel"
local enemies = require "@pkg/strategy/enemies"
local force = require "@pkg/war/force"
type Force = force.Force

export type OpResult = "success" | "failure" | "partial" | "interrupted" | "unknown"
-- Families of operations: what counts as "a similar action".
export type Family = "assault" | "raid" | "landing" | "claim"
-- What an operation brought: its soldiers, its guns and its strength.
export type Plan = { soldiers: number, guns: number, strength: number }

export type Intent = {
   job: string,
   key: string,
   family: Family,
   kind: string,
   x: number,
   z: number,
   target: number?,
   owner: number?,
   plan: Plan,
   -- Who judges its outcome: the module that opened it ("owner": the goals
   -- layer, a landing), or this one from its force's state.
   judge: "owner" | "memory",
}

export type Op = {
   id: number,
   job: string,
   key: string,
   family: Family,
   kind: string,
   x: number,
   z: number,
   target: number?,
   owner: number,
   plan: Plan,
   judge: "owner" | "memory",
   started_at: number,
   touched: number,
   destroyed: boolean?,
   launched: boolean?,
   accepted: number?,
   contact: number?,
   arrived_at: number?,
   losses_own: number,
   losses_enemy: number,
}

-- What the goals layer measured of its own operation.
export type Measured = {
   losses_own: number,
   losses_enemy: number,
   gains: number,
   response_seconds: number?,
   response_origin: Point?,
   under_fire: boolean?,
}

export type PlaceRecord = {
   key: string,
   family: Family,
   cx: number,
   cz: number,
   x: number,
   z: number,
   trials: number,
   reward_sum: number,
   successes: number,
   failures: number,
   consecutive_failures: number,
   penalty: number,
   bonus: number,
   last_outcome: string,
   last_outcome_at: number,
   last_response: number?,
   updated_at: number,
   -- The enemy guns and towers known there at its last failure, and what
   -- the failed operation brought.
   guns_seen: number,
   last_guns: number,
   last_strength: number,
}

export type KindRecord = {
   alpha: number,
   beta: number,
   updated_at: number,
}

-- The waves lost at sea: the penalty, as a place's, the failures in a
-- row, and the escort the last one had and the enemy warships' power seen
-- by its crossing.
export type SeaRecord = {
   penalty: number,
   consecutive_failures: number,
   escort: number,
   enemy: number,
   updated_at: number,
}

export type Saved = {
   ops: { [string]: Op },
   next_op: number,
   places: { PlaceRecord },
   kinds: { [string]: KindRecord },
   total_trials: number,
   total_updated: number,
   recent: { number },
   held: { [string]: number },
   sea: SeaRecord,
}

local memory = {
   PLACE_CELL = 48,
   places = {} :: { [number]: PlaceRecord },
   kinds = {} :: { [string]: KindRecord },
   -- The open operation of each force, by its job.
   ops = {} :: { [string]: Op },
   -- The enemy guns and towers known to reach a point (war/fire sets it:
   -- it needs this module, so this one cannot need it).
   guns_at = function(_point: Point): number
      return 0
   end,
   -- Over the match: operations begun, failed, begun at a place of their
   -- family after two failures there in a row, and skipped for their penalty.
   opened = 0,
   failed = 0,
   repeats_after_two = 0,
   skipped = 0,
}

local PLACE_CELL = memory.PLACE_CELL
local CELL_OFFSET = 4096
local CELL_STRIDE = 8192
local SPILLOVER_RADIUS = 56
local PENALTY_HALF_LIFE = 240
local BONUS_HALF_LIFE = 180
local TRIAL_HALF_LIFE = 360
local KIND_HALF_LIFE = 480
local PRIOR_ALPHA = 2.0
local PRIOR_BETA = 1.0
local FIRST_FAIL_PENALTY = 0.42
local REPEAT_FAIL_PENALTY = 0.45
local MAX_PENALTY = 0.92
local SUCCESS_BONUS = 0.16
local MAX_BONUS = 0.30
local UCB_WEIGHT = 0.16
local MAX_RECENT = 12
local PRUNE_SECONDS = 60
-- A penalty under this is spent: the failures in a row are forgotten.
local SPENT = 0.08
-- A penalty this high, after so many failures in a row, is active.
local ACTIVE = 0.15
-- After so many failures in a row where guns or towers were known, and
-- until the penalty is spent, an attempt needs guns where none came, more
-- guns than came, or this many times the strength that came.
local GUNS_FAILURES = 2
local MORE_STRENGTH = 1.5
-- A force this near its operation's place has arrived there.
local ARRIVE_RADIUS = 55
-- Deaths this near a force or its place count against its operation.
local LOSS_RADIUS = 95
-- An operation judged here ends after so long by its trade.
local OP_SECONDS = 240
-- An operation that ends with its own losses this high and this many times
-- the enemy's failed, whatever ended it.
local COSTLY_LOSSES = 40
local COSTLY_ODDS = 1.5
-- A skip is reported again for the same place after so long.
local SKIP_REPORT_SECONDS = 30
-- The reasons a force falls back that mean the enemy repelled it.
local REPELLED: { [string]: boolean } =
   { ["losing the fight"] = true, outnumbered = true, ["soldiers ahead"] = true, standoff = true }
local FAMILY_INDEX: { [Family]: number } = { assault = 1, raid = 2, landing = 3, claim = 4 }

local total_trials = 0
local total_updated = 0
local recent_scores: { number } = {}
local pruned_at = -math.huge
local next_op = 1
-- Keys given up until when: a goal the guns drove a force off, a chase
-- that never caught up, a mine claim that fell back.
local held: { [string]: number } = {}
local skip_reported: { [string]: number } = {}
local sea: SeaRecord =
   { penalty = 0, consecutive_failures = 0, escort = 0, enemy = 0, updated_at = 0 }

local function cell_id(cx: number, cz: number): number
   return (cx + CELL_OFFSET) * CELL_STRIDE + (cz + CELL_OFFSET)
end

local function record_id(cx: number, cz: number, family: Family): number
   return cell_id(cx, cz) * 8 + FAMILY_INDEX[family]
end

function memory.place_id(point: Point): number
   return cell_id(math.floor(point.x / PLACE_CELL), math.floor(point.z / PLACE_CELL))
end

function memory.place_key_of(cx: number, cz: number): string
   return cx .. ":" .. cz
end

function memory.place_key(point: Point): string
   return math.floor(point.x / PLACE_CELL) .. ":" .. math.floor(point.z / PLACE_CELL)
end

-- The family of an operation by the force that runs it: the riders raid,
-- the main army and a force ashore assault.
function memory.family_of(job: string): Family
   return if job == "riders" then "raid" else "assault"
end

-- What a force brings: its soldiers, its guns and its strength.
function memory.plan(f: Force): Plan
   local guns = 0
   for _, unit in f.units do
      local fact = world.fact(unit)
      if fact and fact.artillery then
         guns += 1
      end
   end
   return { soldiers = f.count - guns, guns = guns, strength = f.strength }
end

local function decay_place(record: PlaceRecord, now: number)
   local dt = math.max(0, now - record.updated_at)
   if dt <= 0 then
      return
   end
   local p_decay = 0.5 ^ (dt / PENALTY_HALF_LIFE)
   local b_decay = 0.5 ^ (dt / BONUS_HALF_LIFE)
   local t_decay = 0.5 ^ (dt / TRIAL_HALF_LIFE)
   record.penalty *= p_decay
   record.bonus *= b_decay
   record.trials *= t_decay
   record.reward_sum *= t_decay
   record.successes *= t_decay
   record.failures *= p_decay
   if record.penalty < SPENT then
      record.consecutive_failures = 0
   end
   record.updated_at = now
end

local function decay_total(now: number)
   local dt = math.max(0, now - total_updated)
   if dt <= 0 then
      return
   end
   total_trials *= 0.5 ^ (dt / TRIAL_HALF_LIFE)
   total_updated = now
end

local function decay_kind(record: KindRecord, now: number)
   local dt = math.max(0, now - record.updated_at)
   if dt <= 0 then
      return
   end
   local f = 0.5 ^ (dt / KIND_HALF_LIFE)
   record.alpha = PRIOR_ALPHA + (record.alpha - PRIOR_ALPHA) * f
   record.beta = PRIOR_BETA + (record.beta - PRIOR_BETA) * f
   record.updated_at = now
end

local function get_kind(kind: string, now: number): KindRecord
   local record = memory.kinds[kind]
   if record == nil then
      record = { alpha = PRIOR_ALPHA, beta = PRIOR_BETA, updated_at = now }
      memory.kinds[kind] = record
   else
      decay_kind(record, now)
   end
   return record
end

-- Lanchester square-law estimate of local fight win probability and expected
-- fractional own losses (cheap alternative to full combat simulation).
function memory.lanchester(own_strength: number, enemy_strength: number): (number, number)
   local own = math.max(1, own_strength)
   local enemy = math.max(0, enemy_strength)
   if enemy <= 0 then
      return 0.95, 0.02
   end
   local o2 = own * own
   local e2 = enemy * enemy
   local advantage = (o2 - e2) / (o2 + e2)
   local win_prob = math.clamp(0.5 + 0.48 * advantage, 0.05, 0.96)
   local loss_fraction: number
   if own > enemy then
      local ratio = enemy / own
      loss_fraction = math.clamp(1 - math.sqrt(math.max(0, 1 - ratio * ratio)), 0.02, 0.85)
   else
      local ratio = own / enemy
      loss_fraction = math.clamp(0.65 + 0.30 * (1 - ratio * ratio), 0.65, 0.95)
   end
   return win_prob, loss_fraction
end

-- Decayed feedback of a family round a point (its cell and the adjacent
-- cells' spillover): penalty, bonus, failures in a row, effective trials,
-- and the record nearest that holds those failures.
local function feedback(
   point: Point,
   family: Family
): (number, number, number, number, PlaceRecord?)
   local now = world.seconds
   local cx = math.floor(point.x / PLACE_CELL)
   local cz = math.floor(point.z / PLACE_CELL)
   local penalty, bonus, consec, trials = 0, 0, 0, 0
   local worst: PlaceRecord? = nil
   for dx = -1, 1 do
      for dz = -1, 1 do
         local record = memory.places[record_id(cx + dx, cz + dz, family)]
         if record == nil then
            continue
         end
         decay_place(record, now)
         local weight = 1
         if dx ~= 0 or dz ~= 0 then
            local dist = world.distance(point, record)
            if dist > SPILLOVER_RADIUS then
               continue
            end
            weight = math.clamp(1 - dist / SPILLOVER_RADIUS, 0, 0.75)
         end
         penalty = math.max(penalty, record.penalty * weight)
         bonus = math.max(bonus, record.bonus * weight)
         if weight >= 0.5 and record.consecutive_failures > consec then
            consec = record.consecutive_failures
            worst = record
         end
         trials += record.trials * weight
      end
   end
   return penalty, bonus, consec, trials, worst
end

-- Combined single-pass evaluation for candidate scoring: returns
-- (success_chance, loss_fraction, ucb_bonus) with one place lookup.
function memory.evaluate_place(
   point: Point,
   kind: string,
   family: Family,
   own_strength: number,
   defence: number
): (number, number, number)
   local now = world.seconds
   decay_total(now)
   local kind_rec = get_kind(kind, now)
   local kind_rate = kind_rec.alpha / math.max(0.1, kind_rec.alpha + kind_rec.beta)
   local fight_prob, loss_frac = memory.lanchester(own_strength, defence)
   local raw = 0.62 * fight_prob + 0.38 * kind_rate
   local penalty, bonus, consec, trials = feedback(point, family)
   local chance = raw * (1 - penalty) + bonus
   if consec >= 2 and penalty >= 0.25 then
      chance *= 0.2
   end
   chance = math.clamp(chance, 0.04, 0.98)

   local ucb = 0
   if total_trials >= 0.5 and not (consec >= 2 and penalty >= 0.25) then
      ucb = math.min(0.28, UCB_WEIGHT * math.sqrt(math.log(1 + total_trials) / (1 + trials)))
   end
   return chance, loss_frac, ucb
end

function memory.has_active_failure(point: Point, family: Family): boolean
   local penalty, _, consec = feedback(point, family)
   return consec >= 1 and penalty >= ACTIVE
end

function memory.consecutive_failures(point: Point, family: Family): number
   local penalty, _, consec = feedback(point, family)
   if penalty < ACTIVE then
      return 0
   end
   return consec
end

-- Whether a key is given up for now.
function memory.held(key: string): boolean
   local until_time = held[key]
   return until_time ~= nil and world.seconds < until_time
end

-- Gives a key up for so many seconds.
function memory.hold(key: string, seconds: number)
   held[key] = math.max(held[key] or -math.huge, world.seconds + seconds)
end

-- The penalty an operation of a family at a point carries, in [0, 1], and
-- why it is skipped, if it is: its key given up, or the guns rule. plan:
-- what the operation brings; without one the guns rule is not asked.
function memory.penalty(point: Point, family: Family, plan: Plan?, key: string?): (number, string?)
   if key and memory.held(key) then
      return 1, "held off"
   end
   local penalty, _, consec, _, worst = feedback(point, family)
   if plan and worst and consec >= GUNS_FAILURES then
      local guns = math.max(worst.guns_seen, memory.guns_at(point))
      local more = plan.guns > worst.last_guns
         or plan.strength >= worst.last_strength * MORE_STRENGTH
      if guns > 0 and not more then
         return penalty,
            if plan.guns == 0 then "guns there, none brought" else "guns there, no more brought"
      end
   end
   return penalty, nil
end

local function decay_sea(now: number)
   local dt = math.max(0, now - sea.updated_at)
   if dt <= 0 then
      return
   end
   sea.penalty *= 0.5 ^ (dt / PENALTY_HALF_LIFE)
   if sea.penalty < SPENT then
      sea.consecutive_failures = 0
   end
   sea.updated_at = now
end

-- A landing wave lost at sea: escort, the power of the own warships
-- that sailed with it; enemy, that of the enemy warships seen by its
-- crossing.
function memory.lost_at_sea(escort: number, enemy: number)
   decay_sea(world.seconds)
   sea.consecutive_failures += 1
   local add = if sea.consecutive_failures >= 2 then REPEAT_FAIL_PENALTY else FIRST_FAIL_PENALTY
   sea.penalty = math.min(MAX_PENALTY, sea.penalty + add)
   sea.escort = escort
   sea.enemy = if sea.consecutive_failures >= 2 then math.max(enemy, sea.enemy) else enemy
   c3.report("sea-lost", {
      penalty = math.round(sea.penalty * 100) / 100,
      consec_fail = sea.consecutive_failures,
      escort = math.round(escort),
      enemy = math.round(sea.enemy),
   })
end

-- The penalty a landing wave carries for the waves lost at sea, and why it
-- is skipped, if it is: while the penalty lasts, a wave goes only with an
-- escort at least as strong as the enemy warships seen by its crossing
-- now (or as those seen at the loss when none is seen now), and clearly
-- stronger than the lost wave's. escort: the own warships ready to sail
-- with it; enemy: the enemy warships seen lately by its crossing. Also
-- the escort's power that would let it go, 0 when nothing holds it. With
-- no enemy warship seen, an unescorted loss asks for at least one warship,
-- and an escorted one for clearly more than it had.
function memory.sea(escort: number, enemy: number): (number, string?, number)
   decay_sea(world.seconds)
   if sea.consecutive_failures == 0 or sea.penalty < ACTIVE then
      return sea.penalty, nil, 0
   end
   local match = if enemy > 0 then enemy else sea.enemy
   local needed = if match > 0
      then (if sea.escort > 0 then math.max(match, sea.escort * MORE_STRENGTH) else match)
      else math.max(1, sea.escort * MORE_STRENGTH)
   if escort > 0 and escort >= needed then
      return sea.penalty, nil, 0
   end
   return sea.penalty,
      if escort <= 0 then "lost at sea, no escort" else "lost at sea, no more escort",
      needed
end

-- Reports a skipped operation, once a while for each force and place.
function memory.skip(
   job: string,
   family: Family,
   kind: string,
   point: Point,
   plan: Plan?,
   penalty: number,
   why: string
)
   local place = memory.place_key(point)
   local said = job .. "|" .. family .. "|" .. place
   if world.seconds - (skip_reported[said] or -math.huge) < SKIP_REPORT_SECONDS then
      return
   end
   skip_reported[said] = world.seconds
   memory.skipped += 1
   local record = memory.places[record_id(
      math.floor(point.x / PLACE_CELL),
      math.floor(point.z / PLACE_CELL),
      family
   )]
   c3.report("op-skipped", {
      job = job,
      family = family :: string,
      kind = kind,
      place = place,
      x = math.round(point.x),
      z = math.round(point.z),
      why = why,
      penalty = math.round(penalty * 100) / 100,
      guns = if plan then plan.guns else -1,
      strength = if plan then math.round(plan.strength) else -1,
      last_guns = if record then record.last_guns else -1,
      last_strength = if record then math.round(record.last_strength) else -1,
   })
end

-- Recent operation momentum in [-1, 1] for posture scoring.
function memory.momentum(): number
   if #recent_scores == 0 then
      return 0
   end
   local sum = 0
   for _, score in recent_scores do
      sum += score
   end
   return math.clamp(sum / #recent_scores, -1, 1)
end

-- Records an outcome at its place for its family; returns the record.
local function record(op: Op, result: OpResult, measured: Measured, now: number): PlaceRecord
   decay_total(now)
   total_trials += 1
   local cx = math.floor(op.x / PLACE_CELL)
   local cz = math.floor(op.z / PLACE_CELL)
   local rid = record_id(cx, cz, op.family)
   local place = memory.places[rid]
   if place == nil then
      place = {
         key = memory.place_key_of(cx, cz),
         family = op.family,
         cx = cx,
         cz = cz,
         x = op.x,
         z = op.z,
         trials = 0,
         reward_sum = 0,
         successes = 0,
         failures = 0,
         consecutive_failures = 0,
         penalty = 0,
         bonus = 0,
         last_outcome = result :: string,
         last_outcome_at = now,
         last_response = measured.response_seconds,
         updated_at = now,
         guns_seen = 0,
         last_guns = 0,
         last_strength = 0,
      }
      memory.places[rid] = place
   else
      decay_place(place, now)
      place.x = (place.x * 0.5) + (op.x * 0.5)
      place.z = (place.z * 0.5) + (op.z * 0.5)
   end

   local kind_rec = get_kind(op.kind, now)
   local reward = 0.5
   if result == "success" then
      reward = 1.0
      place.successes += 1
      place.consecutive_failures = 0
      place.penalty *= 0.35
      place.bonus = math.min(MAX_BONUS, place.bonus + SUCCESS_BONUS)
      if op.family == "landing" then
         decay_sea(now)
         sea.consecutive_failures = 0
         sea.penalty *= 0.35
      end
      kind_rec.alpha += 1.0
      recent_scores[#recent_scores + 1] = 1
   elseif result == "failure" then
      reward = 0.0
      place.failures += 1
      place.consecutive_failures += 1
      local add = if place.consecutive_failures >= 2
         then REPEAT_FAIL_PENALTY
         else FIRST_FAIL_PENALTY
      place.penalty = math.min(MAX_PENALTY, place.penalty + add)
      place.bonus *= 0.25
      local guns_here = memory.guns_at(op)
      if measured.under_fire and guns_here == 0 then
         guns_here = 1
      end
      place.guns_seen = math.max(place.guns_seen, guns_here)
      if place.consecutive_failures == 1 then
         place.last_guns = op.plan.guns
         place.last_strength = op.plan.strength
      else
         place.last_guns = math.max(place.last_guns, op.plan.guns)
         place.last_strength = math.max(place.last_strength, op.plan.strength)
      end
      kind_rec.beta += 1.0
      recent_scores[#recent_scores + 1] = -1
   else
      reward = 0.5
      place.penalty = math.min(MAX_PENALTY, place.penalty + 0.12)
      kind_rec.alpha += 0.5
      kind_rec.beta += 0.5
      recent_scores[#recent_scores + 1] = 0
   end
   if #recent_scores > MAX_RECENT then
      table.remove(recent_scores, 1)
   end

   place.trials += 1
   place.reward_sum += reward
   place.last_outcome = result :: string
   place.last_outcome_at = now
   if measured.response_seconds ~= nil then
      place.last_response = measured.response_seconds
      if op.owner > 0 then
         enemies.record_response(op.owner, measured.response_seconds, measured.response_origin)
      end
   end
   return place
end

-- Opens a force's operation, or keeps the one it has when the key is the
-- same; another open operation of the force ends as interrupted. Returns its id.
function memory.open(intent: Intent): number
   local now = world.seconds
   local open = memory.ops[intent.job]
   if open and open.key == intent.key then
      open.touched = now
      open.x, open.z = intent.x, intent.z
      open.plan.soldiers = math.max(open.plan.soldiers, intent.plan.soldiers)
      open.plan.guns = math.max(open.plan.guns, intent.plan.guns)
      open.plan.strength = math.max(open.plan.strength, intent.plan.strength)
      return open.id
   end
   if open then
      memory.close(open.id, "interrupted", "another goal")
   end
   local op: Op = {
      id = next_op,
      job = intent.job,
      key = intent.key,
      family = intent.family,
      kind = intent.kind,
      x = intent.x,
      z = intent.z,
      target = intent.target,
      owner = intent.owner or 0,
      plan = intent.plan,
      judge = intent.judge,
      started_at = now,
      touched = now,
      arrived_at = nil,
      losses_own = 0,
      losses_enemy = 0,
   }
   next_op += 1
   memory.ops[intent.job] = op
   local penalty, _, consec = feedback(op, op.family)
   memory.opened += 1
   if consec >= 2 and penalty >= ACTIVE then
      memory.repeats_after_two += 1
   end
   c3.report("op-intent", {
      phase = "attempt",
      owner = op.owner,
      judge = op.judge,
      reason = op.kind,
      op = op.id,
      job = op.job,
      family = op.family :: string,
      kind = op.kind,
      key = op.key,
      place = memory.place_key(op),
      x = math.round(op.x),
      z = math.round(op.z),
      soldiers = op.plan.soldiers,
      guns = op.plan.guns,
      strength = math.round(op.plan.strength),
      penalty = math.round(penalty * 100) / 100,
   })
   return op.id
end

-- Reconcile the previous turn before a new objective can replace it.
-- An accepted order, arrival and contact can each occur without the others.
function memory.observe(by_job: { [string]: Force })
   for job, f in by_job do
      local op, receipt = memory.ops[job], f.receipt
      f.receipt = nil
      if not op or f.count == 0 or op.family == "landing" then
         continue
      end
      if receipt and not op.accepted then
         local row = c3.own.object(receipt.unit)
         if row and row:last_command(1) == receipt.command then
            local tick = row:admitted(1)
            op.accepted = tick
            c3.report("op-phase", {
               op = op.id,
               job = job,
               owner = op.owner,
               phase = "accepted",
               command = receipt.command,
               unit = receipt.unit,
               tick = tick,
            })
         end
      end
      local distance = world.distance(f.center, op)
      if not op.arrived_at and distance <= ARRIVE_RADIUS then
         op.arrived_at = world.seconds
         c3.report(
            "op-phase",
            { op = op.id, job = job, owner = op.owner, phase = "arrival", strength = f.strength }
         )
      end
      if not op.contact and f.state == "engage" and distance <= LOSS_RADIUS then
         op.contact = world.seconds
         c3.report(
            "op-phase",
            { op = op.id, job = job, owner = op.owner, phase = "contact", strength = f.strength }
         )
      end
   end
end

-- Whether an operation is still open. Another module can close one for the
-- force that owns it, as the guns' fire does on a pullback.
function memory.is_open(id: number): boolean
   for _, op in memory.ops do
      if op.id == id then
         return true
      end
   end
   return false
end

-- Ends an operation by its id with its result and why; a measured trade
-- the goals layer kept replaces this module's. An interrupted operation that
-- cost far more than it took failed. Closing one already closed does nothing.
function memory.close(id: number, result: OpResult, why: string, measured: Measured?)
   local op: Op? = nil
   for _, open in memory.ops do
      if open.id == id then
         op = open
      end
   end
   if op == nil then
      return
   end
   memory.ops[op.job] = nil
   local now = world.seconds
   local trade: Measured = measured
      or { losses_own = op.losses_own, losses_enemy = op.losses_enemy, gains = op.losses_enemy }
   if
      result == "interrupted"
      and trade.losses_own >= COSTLY_LOSSES
      and trade.losses_own > trade.losses_enemy * COSTLY_ODDS
   then
      result, why = "failure", "costly: " .. why
   end
   local place: PlaceRecord? = if result ~= "interrupted" and result ~= "unknown"
      then record(op, result, trade, now)
      else nil
   if result == "failure" then
      memory.failed += 1
      memory.hold(op.key, if op.family == "raid" then 90 else 45)
   end
   if trade.gains > 0 then
      c3.report("op-phase", {
         op = op.id,
         job = op.job,
         owner = op.owner,
         phase = "effect",
         gains = trade.gains,
         reason = why,
      })
   end
   c3.report("op-outcome", {
      phase = "closed",
      owner = op.owner,
      op = op.id,
      job = op.job,
      family = op.family :: string,
      kind = op.kind,
      place = memory.place_key(op),
      result = result :: string,
      why = why,
      x = math.round(op.x),
      z = math.round(op.z),
      seconds = math.round(now - op.started_at),
      losses_own = math.round(trade.losses_own),
      losses_enemy = math.round(trade.losses_enemy),
      gains = math.round(trade.gains),
      response = if trade.response_seconds then math.round(trade.response_seconds) else -1,
      guns = op.plan.guns,
      strength = math.round(op.plan.strength),
      guns_seen = if place then place.guns_seen else memory.guns_at(op),
      penalty = if place then math.round(place.penalty * 100) / 100 else 0,
      consec_fail = if place then place.consecutive_failures else 0,
   })
end

-- Logs an operation that began and ended at once (a claim that fell
-- back, a force driven off a goal it held no open operation for).
function memory.note(intent: Intent, result: OpResult, why: string, measured: Measured?)
   local open = memory.ops[intent.job]
   memory.ops[intent.job] = nil
   local id = memory.open(intent)
   memory.close(id, result, why, measured)
   if open then
      memory.ops[intent.job] = open
   end
end

-- A force pulled back from the guns' fire off an attack: its open
-- operation failed; with none open, an attempt at the goal it was driven
-- off (from, at) is logged as failed.
function memory.pulled_back(f: Force, from: string?, at: Point?)
   local open = memory.ops[f.job]
   if open then
      memory.close(open.id, "failure", "pulled back under fire", {
         losses_own = open.losses_own,
         losses_enemy = open.losses_enemy,
         gains = open.losses_enemy,
         under_fire = true,
      })
   elseif from and at then
      memory.note(
         {
            job = f.job,
            key = from,
            family = memory.family_of(f.job),
            kind = "under fire",
            x = at.x,
            z = at.z,
            plan = memory.plan(f),
            judge = "memory",
         },
         "failure",
         "pulled back under fire",
         { losses_own = 0, losses_enemy = 0, gains = 0, under_fire = true }
      )
   end
end

-- The trade of an operation judged here once it ended: won, costly, or
-- neither.
local function by_trade(op: Op, won: string, otherwise: OpResult, why: string)
   if op.losses_enemy >= math.max(30, op.losses_own * 1.2) then
      memory.close(op.id, "success", won)
   elseif op.losses_own >= COSTLY_LOSSES and op.losses_own > op.losses_enemy * COSTLY_ODDS then
      memory.close(op.id, "failure", "costly: " .. why)
   else
      memory.close(op.id, otherwise, why)
   end
end

local DIED = Enums.BotEventKind.Died :: any
local SEEN_DYING = Enums.BotEventKind.SeenDying :: any

-- Use membership from before the refresh for the dead. An enemy death
-- belongs to the nearest participating force, with the target itself
-- taking precedence. A second operation cannot claim the same event.
function memory.losses(by_job: { [string]: Force })
   local events = world.events
   if not events or not next(memory.ops) then
      return
   end
   local members: { [number]: Op }? = nil
   for index = 1, events.count do
      local kind = events:kind(index) :: any
      if kind ~= DIED and kind ~= SEEN_DYING then
         continue
      end
      local id, slot = events:id(index), events:slot(index)
      local fact = world.fact_of(world.name(events:definition(index)))
      if not fact then
         continue
      end
      local value = if fact.building
         then 35
         elseif fact.usage == Enums.ObjectUsage.Peasant then 6
         else intel.force_of(fact)
      if kind == DIED and slot == c3.seat.slot then
         if not members then
            local index_by_id: { [number]: Op } = {}
            for job, op in memory.ops do
               local f = by_job[job]
               if f then
                  for _, unit in f.units do
                     index_by_id[unit.id] = op
                  end
               end
            end
            members = index_by_id
         end
         local lost = if members then members[id] else nil
         if lost then
            lost.losses_own += value
         end
      elseif kind == SEEN_DYING and enemies.by_slot[slot] then
         local pos = events:position(index)
         local at = { x = pos.x, z = pos.z }
         local winner: Op?, nearest = nil, LOSS_RADIUS
         for job, op in memory.ops do
            local f = by_job[job]
            if not f or f.count == 0 then
               continue
            end
            local distance = world.distance(at, f.center)
            if distance > LOSS_RADIUS or world.distance(at, op) > LOSS_RADIUS then
               continue
            end
            if op.target == id then
               distance = -1
            end
            if distance < nearest or (distance == nearest and winner and op.id < winner.id) then
               winner, nearest = op, distance
            end
         end
         if winner then
            winner.losses_enemy += value
            if winner.target == id then
               winner.destroyed = true
            end
         end
      end
   end
end

-- Judges the open operations of this module against the forces, once a
-- think after the forces were given their goals: an operation whose force
-- was not sent at it again this think ended, unless the guns' fire holds
-- the force (war/fire ends it then).
function memory.track(by_job: { [string]: Force })
   local now = world.seconds
   for job, op in memory.ops do
      if op.judge ~= "memory" then
         continue
      end
      local f = by_job[job]
      if f == nil or f.count == 0 then
         memory.close(
            op.id,
            if op.losses_own > 0 or op.arrived_at then "failure" else "interrupted",
            "force gone"
         )
         continue
      end
      local target = op.target
      if target and op.arrived_at then
         if op.destroyed or world.by_id[target] then
            memory.close(op.id, "success", "target taken")
            continue
         end
      end
      -- A fall back that began before the operation was not its own.
      if f.state == "retreat" and REPELLED[f.why] and f.since >= op.started_at then
         by_trade(op, "hit and run", "failure", f.why)
         continue
      end
      local goal = f.goal
      local under_fire = goal ~= nil and string.sub(goal.key, 1, 5) == "fire:"
      if op.touched < now and not under_fire then
         by_trade(op, "trade won", "interrupted", "goal changed")
      elseif now - op.started_at >= OP_SECONDS then
         by_trade(
            op,
            "trade won",
            if op.losses_enemy > 0 then "partial" else "unknown",
            "timed out"
         )
      end
   end
end

function memory.prune()
   local now = world.seconds
   if now - pruned_at < PRUNE_SECONDS then
      return
   end
   pruned_at = now
   for pid, place in memory.places do
      decay_place(place, now)
      if place.penalty < 0.03 and place.bonus < 0.03 and place.trials < 0.05 then
         memory.places[pid] = nil
      end
   end
   for key, until_time in held do
      if now >= until_time then
         held[key] = nil
      end
   end
   for key, at in skip_reported do
      if now - at >= SKIP_REPORT_SECONDS then
         skip_reported[key] = nil
      end
   end
end

function memory.save(): Saved
   local list: { PlaceRecord } = {}
   for _, place in memory.places do
      list[#list + 1] = place
   end
   return {
      ops = memory.ops,
      next_op = next_op,
      places = list,
      kinds = memory.kinds,
      total_trials = total_trials,
      total_updated = total_updated,
      recent = recent_scores,
      held = held,
      sea = table.clone(sea),
   }
end

local function check_numbers(row: any, fields: { string })
   assert(type(row) == "table", "invalid memory record")
   for _, field in fields do
      assert(type(row[field]) == "number", "invalid memory field " .. field)
   end
end

-- The host can keep thinking after a rejected load. Validate the entire
-- snapshot and rebuild the place index before replacing any live state.
function memory.load(saved: Saved)
   check_numbers(saved, { "next_op", "total_trials", "total_updated" })
   assert(saved.next_op >= 1 and saved.next_op % 1 == 0, "invalid next operation")
   assert(
      type(saved.ops) == "table"
         and type(saved.places) == "table"
         and type(saved.kinds) == "table"
         and type(saved.recent) == "table"
         and type(saved.held) == "table",
      "missing operation history"
   )
   check_numbers(saved.sea, { "penalty", "consecutive_failures", "escort", "enemy", "updated_at" })
   local ids: { [number]: boolean } = {}
   for job, op in saved.ops do
      check_numbers(
         op,
         { "id", "owner", "x", "z", "started_at", "touched", "losses_own", "losses_enemy" }
      )
      assert(
         op.id >= 1 and op.id % 1 == 0 and op.id < saved.next_op and not ids[op.id],
         "invalid operation id"
      )
      ids[op.id] = true
      assert(
         type(job) == "string"
            and op.job == job
            and type(op.key) == "string"
            and type(op.kind) == "string"
            and FAMILY_INDEX[op.family]
            and (op.judge == "memory" or op.judge == "owner"),
         "invalid operation"
      )
      check_numbers(op.plan, { "soldiers", "guns", "strength" })
   end
   local places: { [number]: PlaceRecord } = {}
   for _, place in saved.places do
      check_numbers(place, {
         "cx",
         "cz",
         "x",
         "z",
         "trials",
         "reward_sum",
         "successes",
         "failures",
         "consecutive_failures",
         "penalty",
         "bonus",
         "last_outcome_at",
         "updated_at",
         "guns_seen",
         "last_guns",
         "last_strength",
      })
      assert(
         type(place.key) == "string"
            and type(place.last_outcome) == "string"
            and FAMILY_INDEX[place.family],
         "invalid place"
      )
      places[record_id(place.cx, place.cz, place.family)] = place
   end
   for kind, rec in saved.kinds do
      assert(type(kind) == "string", "invalid operation kind")
      check_numbers(rec, { "alpha", "beta", "updated_at" })
   end
   for _, score in saved.recent do
      assert(type(score) == "number", "invalid operation score")
   end
   for key, until_time in saved.held do
      assert(type(key) == "string" and type(until_time) == "number", "invalid retry deadline")
   end

   memory.ops, next_op = saved.ops, saved.next_op
   memory.places, memory.kinds = places, saved.kinds
   total_trials, total_updated = saved.total_trials, saved.total_updated
   recent_scores, held, sea = saved.recent, saved.held, saved.sea
end

return memory
