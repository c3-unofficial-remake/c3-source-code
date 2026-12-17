--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The behaviour the bot is judged by, measured as it plays and reported
-- once a minute in "metrics" events:
-- the share of field soldiers standing idle, the share of formable foot in
-- squads, how fast a raid on the town is answered, attacks launched and
-- the bank left unspent. With the seat's "trace" option on it also reports
-- where every force and soldier stands, for the top-down pictures.
local Enums = require "@lib/enums"
local world = require "@pkg/world"
local sight = require "@pkg/war/sight"
local strategy = require "@pkg/war/strategy"
local forces = require "@pkg/war/forces"
local force = require "@pkg/war/force"
local fire = require "@pkg/war/fire"
local scars = require "@pkg/war/scars"
local squads = require "@pkg/war/squads"
local units = require "@pkg/units"
local enemies = require "@pkg/strategy/enemies"
local posture = require "@pkg/strategy/posture"
local goals = require "@pkg/strategy/goals"
local memory = require "@pkg/strategy/memory"

local metrics = {}

-- A threat answered: a force fights within this reach of home. A threat
-- that has not been seen for so long is over.
local ANSWER_REACH = 45
local OVER_SECONDS = 30
local TRACE_SECONDS = 60
-- What one event of a trace holds, in characters, and the most unit chunks a trace sends.
local TRACE_CHUNK = 3600
local TRACE_CHUNKS = 12

local field_thinks, idle_thinks = 0, 0
-- The idle thinks by force job and state, to say where the idle share comes from.
local idle_by_job: { [string]: number } = {}
-- The main army's spread (nine in ten of it within) while it marches and in
-- the first seconds of a fight, summed over the thinks sampled.
local CONTACT_SECONDS = 20
local march_sum, march_thinks, contact_sum, contact_thinks = 0, 0, 0, 0
local reported_minute = -1
local traced = -math.huge
local attacks = 0
local answered, response_total, unanswered = 0, 0, 0
-- The open threat: when it began, when it was last seen, whether answered.
local open: { began: number, seen: number, answered: boolean, at: world.Point }? = nil
local tracing = c3.seat.options.trace == "1"
-- Refused commands by reason since the last report.
local refused: { [string]: number } = {}
local REFUSED = Enums.BotEventKind.Refused :: any

-- The idle share is counted on at most this many members of a force a think.
local IDLE_SAMPLE = 256

local function jobs(): string
   local hands = world.economy.peasants
   if hands == nil then
      return ""
   end
   return string.format(
      "food %d, wood %d, stone %d, gold %d, iron %d, coal %d, mines %d, building %d, idle %d",
      hands.food,
      hands.wood,
      hands.stone,
      hands.gold,
      hands.iron,
      hands.coal,
      hands.mines,
      hands.building,
      hands.idle
   )
end

local function posted_count(): number
   local count = 0
   for _, unit in world.soldiers do
      if units.owner(unit.id) == "post" then
         count += 1
      end
   end
   return count
end

-- Soldiers in no force, at no post and not waiting at the muster, by owner.
local function outside(): string
   local in_force: { [number]: boolean } = {}
   for _, f in forces.list do
      for _, unit in f.units do
         in_force[unit.id] = true
      end
   end
   local by: { [string]: number } = {}
   for _, unit in world.soldiers do
      if in_force[unit.id] then
         continue
      end
      local owner = units.owner(unit.id) or (if unit.squad_id ~= 0 then "squad" else "none")
      by[owner] = (by[owner] or 0) + 1
   end
   local parts: { string } = {}
   for owner, count in by do
      parts[#parts + 1] = owner .. " " .. count
   end
   table.sort(parts)
   return table.concat(parts, ", ")
end

local function bank(): number
   local R = Enums.ResourceKind
   local stock = world.stock
   return (stock[R.Food] or 0)
      + (stock[R.Wood] or 0)
      + (stock[R.Stone] or 0)
      + (stock[R.Gold] or 0)
      + (stock[R.Iron] or 0)
      + (stock[R.Coal] or 0)
end

local function defence()
   local hit: sight.Threat? = nil
   for _, threat in sight.threats do
      if threat.hits then
         hit = threat
         break
      end
   end
   local now = world.seconds
   if hit then
      if open == nil then
         open = { began = now, seen = now, answered = false, at = { x = hit.x, z = hit.z } }
      end
   end
   local current = open
   if current == nil then
      return
   end
   if hit then
      current.seen = now
   end
   if not current.answered then
      for _, f in forces.list do
         if f.state == "engage" and world.distance(f.center, current.at) <= ANSWER_REACH then
            current.answered = true
            answered += 1
            response_total += now - current.began
            c3.report("defence", {
               deployed = f.since <= current.began,
               seconds = now - current.began,
               force = f.id,
               job = f.job,
            })
            break
         end
      end
   end
   if now - current.seen >= OVER_SECONDS then
      if not current.answered then
         unanswered += 1
         c3.report("defence", { seconds = -1, force = 0, job = "" })
      end
      open = nil
   end
end

local function trace()
   if not tracing or world.seconds - traced < TRACE_SECONDS then
      return
   end
   traced = world.seconds
   local parts: { string } = {}
   for _, f in forces.list do
      for _, unit in f.units do
         parts[#parts + 1] = string.format("%d,%d,%d", math.round(unit.x), math.round(unit.z), f.id)
      end
   end
   local summary: { string } = {}
   for _, f in forces.list do
      local goal = f.goal
      summary[#summary + 1] = string.format(
         "%d,%s,%s,%d,%d,%d,%d,%d",
         f.id,
         f.job,
         f.state,
         math.round(f.center.x),
         math.round(f.center.z),
         f.count,
         math.round(if goal then goal.x else 0),
         math.round(if goal then goal.z else 0)
      )
   end
   local enemies: { string } = {}
   for _, group in sight.groups do
      enemies[#enemies + 1] = string.format(
         "%d,%d,%d,%d",
         math.round(group.x),
         math.round(group.z),
         math.round(group.strength),
         if group.visible then 1 else 0
      )
   end
   local peasants: { string } = {}
   for _, peasant in world.peasants do
      peasants[#peasants + 1] = string.format("%d,%d", math.round(peasant.x), math.round(peasant.z))
   end
   -- An event holds a few thousand characters: the units go in chunks of
   -- their own, and only so many of them.
   local chunk: { string }, size, chunks = {}, 0, 0
   local function flush()
      if #chunk == 0 then
         return
      end
      chunks += 1
      c3.report("trace-units", { units = table.concat(chunk, ";") })
      table.clear(chunk)
      size = 0
   end
   for _, part in parts do
      if size + #part + 1 > TRACE_CHUNK then
         flush()
         if chunks >= TRACE_CHUNKS then
            break
         end
      end
      chunk[#chunk + 1] = part
      size += #part + 1
   end
   flush()
   local function capped(list: { string }): string
      local text = table.concat(list, ";")
      if #text <= TRACE_CHUNK then
         return text
      end
      return string.sub(
         text,
         1,
         (string.find(text, ";", TRACE_CHUNK - 40, true) or TRACE_CHUNK) - 1
      )
   end
   c3.report("trace", {
      forces = capped(summary),
      enemies = capped(enemies),
      home_x = world.home.x,
      home_z = world.home.z,
   })
   c3.report("trace-peasants", { peasants = capped(peasants) })
end

-- A town-defence fight: when the concentrated army first fights the mass,
-- the share of the field army within the fighting radius of its middle,
-- then the soldiers each side lost in the window after.
local FIGHT_RADIUS = 70
local FIGHT_WINDOW = 120
local DIED = Enums.BotEventKind.Died :: any
local SEEN_DYING = Enums.BotEventKind.SeenDying :: any
local contact: { center: world.Point, at: number, own: number, theirs: number }? = nil
local was_engaged = false

local function town_fights()
   local main = forces.by_job.main
   local engaged = main ~= nil and forces.defence ~= nil and main.state == "engage"
   if engaged and not was_engaged and contact == nil and main then
      -- The fighting body is the main army's block; a guard or reserve
      -- standing beside it in the town is not in it.
      local field, near = 0, 0
      for _, unit in world.soldiers do
         local owner = units.owner(unit.id)
         if owner == "post" or owner == "muster" then
            continue
         end
         field += 1
      end
      for _, unit in main.units do
         if world.distance(unit, main.center) <= FIGHT_RADIUS then
            near += 1
         end
      end
      contact = { center = main.center, at = world.seconds, own = 0, theirs = 0 }
      c3.report(
         "town-contact",
         { share = if field > 0 then near / field else 0, near = near, field = field }
      )
   end
   was_engaged = engaged
   local open = contact
   if open == nil then
      return
   end
   local events = world.events
   if events then
      for index = 1, events.count do
         local kind = events:kind(index) :: any
         local at = events:position(index)
         if world.distance({ x = at.x, z = at.z }, open.center) > FIGHT_RADIUS then
            continue
         end
         if kind == DIED then
            local fact = world.fact_of(world.name(events:definition(index)))
            if
               fact
               and fact.armed
               and not fact.building
               and fact.usage ~= Enums.ObjectUsage.Peasant
            then
               open.own += 1
            end
         elseif kind == SEEN_DYING and events:slot(index) ~= c3.seat.slot then
            local fact = world.fact_of(world.name(events:definition(index)))
            if
               fact
               and fact.armed
               and not fact.building
               and fact.usage ~= Enums.ObjectUsage.Peasant
            then
               open.theirs += 1
            end
         end
      end
   end
   if world.seconds - open.at >= FIGHT_WINDOW then
      c3.report("town-fight", { own = open.own, theirs = open.theirs })
      contact = nil
   end
end

function metrics.think()
   town_fights()
   fire.report()
   scars.report()
   local events = world.events
   if events then
      for index = 1, events.count do
         if (events:kind(index) :: any) == REFUSED then
            local reason = events:reason(index) .. "." .. events:other(index)
            refused[reason] = (refused[reason] or 0) + 1
         end
      end
   end
   local main = forces.by_job.main
   if main and main.count > 0 and main.strength > 0 and main.launched == world.seconds then
      attacks += 1
   end
   if world.seconds >= strategy.peace_end then
      -- A force of thousands is counted on an even sample, each standing
      -- for its stride.
      for _, f in forces.list do
         if f.job == "guard" then
            continue
         end
         local list = f.units
         local stride = math.max(1, #list // IDLE_SAMPLE)
         for index = 1, #list, stride do
            local unit = list[index]
            field_thinks += stride
            if unit.order == nil and f.state ~= "engage" then
               idle_thinks += stride
               local key = f.job .. ":" .. f.state
               idle_by_job[key] = (idle_by_job[key] or 0) + stride
            end
         end
      end
   end
   if main and main.count >= 50 then
      if main.state == "march" then
         march_sum += main.p90
         march_thinks += 1
      elseif main.state == "engage" and world.seconds - main.since <= CONTACT_SECONDS then
         contact_sum += main.p90
         contact_thinks += 1
      end
   end
   defence()
   trace()
   local minute = math.floor(world.minutes)
   if minute == reported_minute then
      return
   end
   reported_minute = minute
   local set = squads.formable
   local foot, squadded = 0, 0
   for _, unit in world.soldiers do
      if set[unit.definition] then
         foot += 1
         if unit.squad_id ~= 0 then
            squadded += 1
         end
      end
   end
   local idle_parts: { string } = {}
   for key, count in idle_by_job do
      if field_thinks > 0 and count / field_thinks >= 0.01 then
         idle_parts[#idle_parts + 1] = string.format("%s %.0f%%", key, 100 * count / field_thinks)
      end
   end
   table.sort(idle_parts)
   local refusals: { string } = {}
   for reason, count in refused do
      refusals[#refusals + 1] = reason .. ":" .. count
   end
   table.clear(refused)
   local primary = enemies.primary
   c3.report("metrics", {
      refused = table.concat(refusals, " "),
      idle_by = table.concat(idle_parts, ", "),
      -- Orders a fighting part of the main army gets per think of its fight: a
      -- squad told to move loses its standing and stops fighting to walk.
      -- Soldiers held out of every force: at Hetman's posts and waiting at the muster.
      posted = posted_count(),
      waiting = squads.waiting,
      outside = outside(),
      fight_orders = if main and main.fight_parts > 0
         then main.fight_moves / main.fight_parts
         else 0,
      minute = minute,
      idle = if field_thinks > 0 then idle_thinks / field_thinks else 0,
      squads = if foot > 0 then squadded / foot else 0,
      foot = foot,
      soldiers = #world.soldiers,
      peasants = #world.peasants,
      attacks = attacks,
      answered = answered,
      unanswered = unanswered,
      response = if answered > 0 then response_total / answered else -1,
      bank = bank(),
      stance = strategy.stance,
      odds = strategy.odds,
      posture = posture.current :: string,
      posture_switches = posture.switches,
      -- State changes of every force: an army that turns back and forth.
      force_changes = force.changes,
      first_pressure_s = math.round(posture.first_pressure_s),
      unlocated = sight.unlocated,
      enemy_profile = if primary then primary.profile :: string else "none",
      distinct_places = goals.distinct_place_count(),
      far_mine_raids = goals.far_mine_raids,
      failed_repeats = goals.failed_repeats,
      failed_repeats_after_two = goals.failed_repeats_after_two,
      ops_started = goals.ops_started,
      ops_succeeded = goals.ops_succeeded,
      ops_failed = goals.ops_failed,
      op_intents = memory.opened,
      op_failures = memory.failed,
      op_repeats_after_two = memory.repeats_after_two,
      op_skipped = memory.skipped,
      food = world.stock[Enums.ResourceKind.Food] or 0,
      wood = world.stock[Enums.ResourceKind.Wood] or 0,
      stone = world.stock[Enums.ResourceKind.Stone] or 0,
      gold = world.stock[Enums.ResourceKind.Gold] or 0,
      iron = world.stock[Enums.ResourceKind.Iron] or 0,
      coal = world.stock[Enums.ResourceKind.Coal] or 0,
      population = world.economy.population or 0,
      housing = world.economy.housing or 0,
      -- The peasants by what they do: the economy's split.
      jobs = jobs(),
      march_p90 = if march_thinks > 0 then march_sum / march_thinks else -1,
      contact_p90 = if contact_thinks > 0 then contact_sum / contact_thinks else -1,
   })
end

return metrics
