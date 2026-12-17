--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The game plan: what the setup allows, and the stance the picture calls
-- for now. A stance says how hard the forces push and what share of the
-- army stays home; it changes with the odds, with hysteresis, and with what
-- the enemy is seen doing.
local world = require "@pkg/world"
local levels = require "@pkg/levels"
local sight = require "@pkg/war/sight"
local sea = require "@pkg/naval/sea"
local opening = require "@pkg/opening"
local enemies = require "@pkg/strategy/enemies"
local posture = require "@pkg/strategy/posture"

-- prepare, build, press or attack.
export type Stance = string

local strategy = {
   stance = "prepare" :: Stance,
   -- Own field force over the enemies' estimate.
   odds = 1,
   -- The share of the field force the guard keeps, and its least.
   guard_share = 0.25,
   guard_least = 120,
   -- The odds the main army wants over a target's defence, by stance.
   wanted = 2,
   -- The riders wanted, and those the lines are asked to hire (economy/lines).
   riders = 0,
   short = 0,
   -- The setup: whether water lies between home and every enemy start,
   -- and when peace ends, in game seconds.
   water = false,
   peace_end = 0,
   -- What the enemy is read to be doing: "even", "rush" (its army on own
   -- ground early), "raid" (small fast groups at the peasants), "boom" (it
   -- raises its army slower than the bot does) or "turtle" (its army stays
   -- home). The reading moves the strike odds, the guard and the riders.
   reading = "even",
   -- The plan picked from the setup (PLANS), and whether a timed push is on.
   plan = "pressure",
   pushing = false,
   riders_lead = false,
   -- The riders the forces had at their last think (strategy.lack).
   riders_have = 0,
}

-- The plans. strike: the odds an attack is called at; push: the minute of
-- the first timed push, or peace's end if later, then one every push_every
-- minutes, each lasting PUSH_SECONDS, in which the army goes at push_odds;
-- riders: the minute riders are first hired, -1 for a minute before peace
-- ends.
--   pressure  land, no long peace: riders raid early, the army pushes soon
--   boom      a long peace or a team's back seat: the economy first; the
--             army stays home before the first push unless it is far ahead
--   naval     water between the starts: land early and often
--   imperial  millions of resources: armies are cheap, so push often
type Plan = {
   strike: number?,
   first_push: number,
   push_every: number,
   push_odds: number,
   riders: number,
}
local PLANS: { [string]: Plan } = {
   pressure = { strike = nil, first_push = 8, push_every = 6, push_odds = 1.0, riders = 3 },
   boom = { strike = 1.2, first_push = 14, push_every = 7, push_odds = 0.95, riders = -1 },
   naval = { strike = 1.2, first_push = 0, push_every = 8, push_odds = 1.0, riders = 0 },
   imperial = { strike = 1.1, first_push = 8, push_every = 5, push_odds = 0.9, riders = 4 },
}
-- The peace, in minutes, from which a land plan booms, and the odds over
-- the enemy in sight at which a boom goes before its first push.
local BOOM_PEACE = 8
local BOOM_AHEAD = 2
local PUSH_SECONDS = 180
-- The plans' odds and timings are the impossible level's; a level that
-- strikes at higher odds scales them alike: its pushes and riders come
-- later, and its riders are fewer.
local TUNED_STRIKE = 1.3
local LEVEL_SCALE = levels.strike / TUNED_STRIKE

local WANTED: { [string]: number } = {
   prepare = math.huge,
   build = 2.2 * LEVEL_SCALE,
   press = 1.25 * LEVEL_SCALE,
   attack = 1.0 * LEVEL_SCALE,
}
-- The share of the army the guard keeps, by posture and enemy profile.
local GUARD_BY_POSTURE: { [string]: number } = {
   boom = 0.12,
   pressure = 0.14,
   all_in = 0.08,
   defend = 0.28,
}
local RUSHED_SHARE = 0.32
local RAIDED_SHARE = 0.22
-- The minute before which few riders are kept, and how long before peace
-- ends they are hired.
local RIDERS_EARLY = 8
local PEACE_LEAD = 120
local BOOM_STRIKE = 1.1
local RAIDERS_MORE = 24
local PRESSURE_RIDERS_MINUTE = 3

-- A land plan gives way to what the enemy is seen doing, once it held for
-- PLAN_HOLD seconds: a boom presses an enemy read booming that it is not
-- outnumbered by, and a pressure
-- that is past its first push and was outnumbered for OUTNUMBERED_SECONDS
-- by what it sees booms. A naval plan read against a boom lands at once.
local PLAN_HOLD = 240
local OUTNUMBERED_SECONDS = 60

local set_up = false
local plan_since = 0
local outnumbered_since: number? = nil
local loaded: string? = nil

local function setup()
   if set_up then
      return
   end
   set_up = true
   local clock = c3.turn()
   strategy.peace_end = c3.rules.peace_end_tick / clock.ticks_per_second
   local across = sea.cut
   strategy.water = across
   local plan, why = "pressure", "land"
   if across then
      plan, why = "naval", "water between"
   elseif opening.name == "millions" then
      plan, why = "imperial", "millions"
   elseif strategy.peace_end >= BOOM_PEACE * 60 then
      plan, why = "boom", "peace"
   end
   if
      not across
      and opening.name ~= "millions"
      and (opening.doctrine == "protected_boom" or opening.doctrine == "transition18")
   then
      plan, why = "boom", opening.doctrine
   end
   -- A forward town can apply pressure while the rear develops. On
   -- hidden starts or equal approaches the seeded opening breaks the tie.
   if
      world.ally_count > 0
      and (plan == "pressure" or plan == "boom")
      and strategy.peace_end < BOOM_PEACE * 60
   then
      local function approach(town: world.Point): number
         local nearest = math.huge
         for _, start in world.enemy_starts do
            if world.landmass(start) == world.landmass(town) then
               nearest = math.min(nearest, world.distance(start, town))
            end
         end
         return nearest
      end
      local own, ally = approach(world.home), math.huge
      for _, town in world.allies do
         ally = math.min(ally, approach(town))
      end
      if own + 24 < ally then
         plan, why = "pressure", "forward town"
      elseif ally + 24 < own then
         plan, why = "boom", "covered by ally"
      end
   end
   if loaded and PLANS[loaded] then
      plan, why = loaded, "loaded"
   end
   strategy.plan = plan
   c3.report("plan", {
      water = across,
      peace = strategy.peace_end,
      enemies = #world.enemy_starts,
      allies = world.ally_count,
      plan = plan,
      why = why,
   })
end

-- When the plan's first timed push starts; a lower level pushes later and
-- less often.
local function first_push(plan: Plan): number
   return math.max(strategy.peace_end, plan.first_push * 60 * LEVEL_SCALE, PUSH_SECONDS)
end

-- Whether a timed push of the plan is on: from its first every so many
-- minutes, for a while; a rush read keeps the army home instead.
local function pushing(plan: Plan): boolean
   if strategy.reading == "rush" then
      return false
   end
   local since = world.seconds - first_push(plan)
   if since < 0 then
      return false
   end
   if strategy.plan == "naval" and strategy.reading == "boom" then
      return true
   end
   return since % (plan.push_every * 60 * LEVEL_SCALE) < PUSH_SECONDS
end

local function adapt()
   if strategy.plan ~= "boom" and strategy.plan ~= "pressure" then
      return
   end
   local now = world.seconds
   local pressing = strategy.plan == "pressure" and now >= first_push(PLANS.pressure)
   if pressing and sight.enemy > 0 and strategy.odds < levels.press then
      outnumbered_since = outnumbered_since or now
   else
      outnumbered_since = nil
   end
   if now < strategy.peace_end or now - plan_since < PLAN_HOLD then
      return
   end
   local to, why
   if strategy.plan == "boom" and strategy.reading == "boom" and strategy.odds >= 1 then
      to, why = "pressure", "enemy booms"
   elseif outnumbered_since and now - outnumbered_since >= OUTNUMBERED_SECONDS then
      to, why = "boom", "outnumbered"
   end
   if to == nil then
      return
   end
   c3.report("plan", {
      from = strategy.plan,
      plan = to,
      why = why,
      odds = strategy.odds,
      own = sight.own,
      enemy = sight.enemy,
   })
   strategy.plan, plan_since, outnumbered_since = to, now, nil
end

local function stance_for(active: posture.Posture): Stance
   if world.seconds < strategy.peace_end then
      return "prepare"
   end
   if active == "all_in" then
      return "attack"
   end
   if active == "pressure" then
      return "press"
   end
   return "build"
end

function strategy.think(momentum: number?)
   setup()
   if strategy.water ~= sea.cut or (strategy.plan == "naval") ~= sea.cut then
      strategy.water = sea.cut
      strategy.plan = if sea.cut
         then "naval"
         elseif world.seconds < strategy.peace_end then "boom"
         else "pressure"
      plan_since, outnumbered_since = world.seconds, nil
      c3.report("plan", { water = sea.cut, plan = strategy.plan, why = "access changed" })
   end
   strategy.odds = sight.own / math.max(1, sight.enemy)
   local primary = enemies.primary
   local profile = if primary then primary.profile else "even"
   local reading = if profile == "raider" then "raid" else profile
   if reading ~= strategy.reading then
      c3.report(
         "reading",
         { from = strategy.reading, to = reading, own = sight.own, enemy = sight.enemy }
      )
      strategy.reading = reading
   end

   adapt()
   local plan = PLANS[strategy.plan]
   local strike = if plan.strike then plan.strike * LEVEL_SCALE else levels.strike
   if reading == "boom" then
      strike = math.min(strike, BOOM_STRIKE * LEVEL_SCALE)
   end
   local push = pushing(plan)
   local push_odds = plan.push_odds * LEVEL_SCALE - (if reading == "turtle" then 0.1 else 0)
   if push ~= strategy.pushing then
      strategy.pushing = push
      c3.report("push", { on = push, plan = strategy.plan, odds = strategy.odds })
   end

   -- An opening raid and a main-body push spend the same reserve.
   -- Let the riders go first until the army has its edge or the timed
   -- push begins. Local defence and relief are decided before this gate.
   -- With no riders there is no raid to wait for: the army held back
   -- for one stood at home the whole match.
   strategy.riders_lead = opening.doctrine == "mounted_disruption"
      and strategy.riders_have > 0
      and strategy.plan == "pressure"
      and world.seconds < first_push(plan)
      and strategy.odds < strike
   local held = strategy.plan == "boom"
      and world.seconds < first_push(plan)
      and not (sight.enemy > 0 and strategy.odds >= BOOM_AHEAD * LEVEL_SCALE)
   local active: posture.Posture = posture.think {
      plan = strategy.plan,
      held = held,
      peace_end = strategy.peace_end,
      pushing = push,
      push_odds = push_odds,
      strike = strike,
      momentum = momentum,
   }
   local stance = stance_for(active)
   if stance ~= strategy.stance then
      c3.report("stance", {
         stance = stance,
         posture = active :: string,
         odds = strategy.odds,
         own = sight.own,
         enemy = sight.enemy,
      })
      strategy.stance = stance
   end
   strategy.wanted = WANTED[stance]
   if push and stance == "attack" then
      strategy.wanted = math.min(strategy.wanted, push_odds)
   end

   local base_guard = GUARD_BY_POSTURE[active] or 0.12
   strategy.guard_share = if reading == "rush"
      then math.max(base_guard, RUSHED_SHARE)
      elseif reading == "raid" then math.max(base_guard, RAIDED_SHARE)
      else base_guard

   local peasants = false
   for _, target in sight.targets do
      if target.kind == "peasants" then
         peasants = true
      end
   end
   local riders_from = if plan.riders >= 0
      then plan.riders * LEVEL_SCALE
      else math.max(0, strategy.peace_end / 60 - 1)
   local raiding = active == "pressure" or strategy.plan == "pressure"
   if raiding and plan.riders >= 0 then
      riders_from = math.min(riders_from, PRESSURE_RIDERS_MINUTE * LEVEL_SCALE)
   end
   local early_scouts = not world.revealed
      and not strategy.water
      and strategy.peace_end == 0
      and world.minutes >= 2.5 * LEVEL_SCALE
   local riders = if strategy.water or (world.minutes < riders_from and not early_scouts)
      then 0
      elseif world.minutes < riders_from then 2
      elseif raiding then (if world.minutes < RIDERS_EARLY * LEVEL_SCALE
         then 12
         else RAIDERS_MORE)
      elseif world.minutes < RIDERS_EARLY * LEVEL_SCALE then 8
      elseif peasants or reading == "boom" or reading == "turtle" then RAIDERS_MORE
      else 12
   if
      opening.doctrine == "mounted_disruption"
      and raiding
      and riders > 2
      and world.seconds >= strategy.peace_end
   then
      riders = math.min(36, riders + 8)
   end
   strategy.riders = math.floor(riders / LEVEL_SCALE)
end

-- A continued match can be saved again before the first decision.
function strategy.save(): { plan: string, since: number }?
   local plan = if set_up then strategy.plan else loaded
   return if plan then { plan = plan, since = plan_since } else nil
end

function strategy.load(saved: { plan: string, since: number }?)
   if saved == nil then
      return
   end
   loaded, plan_since = saved.plan, saved.since
end

-- The riders the lines hire: what the riders force lacks, counted in by
-- war/forces once it has assigned its horse.
function strategy.lack(have: number)
   strategy.riders_have = have
   strategy.short = if world.seconds < strategy.peace_end - PEACE_LEAD
      then 0
      else math.max(0, strategy.riders - have)
end

return strategy
