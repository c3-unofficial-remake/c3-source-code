--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Strategic posture selection using Utility AI (IAUS-style bounded
-- considerations) with hysteresis: pressure, all_in, boom, defend.
-- Re-scored every RESCORE_SECONDS (or immediately on urgent threats / peace end)
-- from relative strength, economy comparison, game time, and enemy profile.
local Enums = require "@lib/enums"
local world = require "@pkg/world"
local levels = require "@pkg/levels"
local sight = require "@pkg/war/sight"
local picture = require "@pkg/war/picture"
local enemies = require "@pkg/strategy/enemies"

export type Posture = "pressure" | "all_in" | "boom" | "defend"

export type Context = {
   plan: string,
   -- The plan keeps the army home: no pressure, no all-in.
   held: boolean,
   peace_end: number,
   pushing: boolean,
   push_odds: number,
   strike: number,
   momentum: number?,
}

export type Saved = {
   current: string,
   since: number,
   switches: number,
   first_pressure_s: number,
   counter_until: number,
}

local posture = {
   current = "boom" :: Posture,
   since = 0,
   switches = 0,
   first_pressure_s = -1,
}

local function set_current(next_posture: Posture)
   posture.current = next_posture
end

local RESCORE_SECONDS = 10
local MIN_HOLD_SECONDS = 90
local HYSTERESIS_BONUS = 12
local BANK_FULL = 25000
local COUNTER_WINDOW = 90
local TUNED_STRIKE = 1.3
local LEVEL_SCALE = levels.strike / TUNED_STRIKE

type Scores = {
   pressure: number,
   all_in: number,
   boom: number,
   defend: number,
}

local scored_at = -1e9
local counter_until = -1e9
local had_rush_threat = false

local function score_of(scores: Scores, kind: Posture): number
   if kind == "pressure" then
      return scores.pressure
   elseif kind == "all_in" then
      return scores.all_in
   elseif kind == "boom" then
      return scores.boom
   else
      return scores.defend
   end
end

local function current_bank(): number
   local R = Enums.ResourceKind
   local stock = world.stock
   return (stock[R.Food] or 0) + (stock[R.Wood] or 0) + (stock[R.Stone] or 0) + (stock[R.Gold] or 0)
end

local function home_threat_strength(): number
   local threat = picture.intruding
   for _, t in sight.threats do
      if t.hits or world.distance(t, world.home) <= 100 then
         threat = math.max(threat, t.strength)
      end
   end
   return threat
end

local function score_all(ctx: Context): Scores
   local now = world.seconds
   local own = math.max(1, sight.own)
   local enemy_strength = math.max(1, sight.enemy)
   local rel = own / enemy_strength
   local primary = enemies.primary
   local profile: enemies.Profile = if primary then primary.profile else "even"
   local eco_ratio = if primary then primary.eco_ratio else 1
   local enemy_away = if primary then primary.army_away else false
   local threat = home_threat_strength()
   local threat_share = threat / math.max(100, own)
   local peace_active = now < ctx.peace_end
   local capped = world.full_since ~= nil
   local rich = ctx.plan == "imperial"
   local bank = current_bank()
   local momentum = math.clamp(ctx.momentum or 0, -1, 1)

   local press_gate = levels.press
   local counter_odds = press_gate * 1.25
   local min_all_in_odds = levels.strike * 0.72

   -- Track rush/heavy-incursion recoil to open a counter-attack window.
   if profile == "rush" or threat_share >= 0.4 then
      had_rush_threat = true
   elseif had_rush_threat and threat_share < 0.15 and rel >= counter_odds then
      had_rush_threat = false
      counter_until = now + COUNTER_WINDOW
   end

   -- 1. Defend utility
   local u_home = math.clamp(threat / math.max(100, own * 0.6), 0, 1)
   local u_rush = if profile == "rush"
      then 1
      elseif profile == "raider" and threat > 0 then 0.7
      else 0
   local u_outnumbered = math.clamp((press_gate * 1.18 - rel) / 0.45, 0, 1)
   local defend = 14 + u_home * 40 + u_rush * 48 + u_outnumbered * 26
   if threat == 0 and rel >= levels.strike and profile ~= "rush" then
      defend -= 22
   end
   if peace_active then
      defend -= 35
   end

   -- 2. Pressure & raids utility (scaled by difficulty so lower levels press later and at higher odds)
   local u_boom_punish = (
      if profile == "boom" then 1 elseif profile == "turtle" then 0.72 else 0.15
   ) / LEVEL_SCALE
   local u_away = if enemy_away and profile ~= "rush" then 1 / LEVEL_SCALE else 0
   local u_trade = math.clamp(1 - math.abs(rel - (press_gate + 0.25)) / 0.65, 0, 1)
   local u_eco_behind = math.clamp((1.05 - eco_ratio) / 0.4, 0, 1)
      * (if rel >= press_gate then 1 else 0.25)
   local u_mid = if world.minutes >= 4 * LEVEL_SCALE and world.minutes <= 22
      then 1
      elseif world.minutes >= 3 * LEVEL_SCALE then 0.55
      else 0.2
   local pressure = 14
      + u_boom_punish * 40
      + u_away * 24
      + u_trade * 14
      + u_eco_behind * 14
      + u_mid * 10
      + momentum * 8
   if rel < press_gate then
      pressure -= 42 * math.clamp((press_gate - rel) / math.max(0.25, press_gate * 0.5), 0.35, 1)
   end
   if profile == "rush" then
      pressure -= 24
   end
   if threat_share >= 0.45 then
      pressure -= 35
   end
   if peace_active or ctx.held then
      pressure -= 50
   end

   -- 3. Timing all-in utility
   local u_edge = math.clamp((rel - ctx.strike * 0.85) / 0.55, 0, 1)
   local u_overwhelming = math.clamp((rel - ctx.strike * 1.2) / 0.85, 0, 1)
   local u_cap = if (capped or rich or (bank >= BANK_FULL and world.minutes >= 12 * LEVEL_SCALE))
         and rel >= counter_odds
      then 1
      else 0
   local u_push = if ctx.pushing and rel >= ctx.push_odds then 1 else 0
   local u_counter = if now <= counter_until and rel >= counter_odds then 1 else 0
   local u_boom_kill = if profile == "boom"
         and rel >= ctx.strike
         and world.minutes >= 6 * LEVEL_SCALE
      then 1
      else 0
   local all_in = 8
      + u_edge * 44
      + u_overwhelming * 14
      + u_cap * 24
      + u_push * 22
      + u_counter * 20
      + u_boom_kill * 22
      + momentum * 6
   if LEVEL_SCALE > 1 then
      all_in -= 12 * (LEVEL_SCALE - 1)
   end
   if peace_active or ctx.held or rel < min_all_in_odds or threat_share >= 0.4 then
      all_in -= 45
   end
   if world.minutes < 5 * LEVEL_SCALE and not rich and ctx.peace_end == 0 then
      all_in -= 30
   end

   -- 4. Boom / tech utility
   local u_peace = if peace_active then 1 else 0
   local u_early = if world.minutes < 4.5 * LEVEL_SCALE
         and profile ~= "boom"
         and profile ~= "rush"
      then 1.0
      else 0.15
   local u_parity = if profile == "even"
         and eco_ratio >= 0.95
         and rel >= press_gate
         and rel < levels.strike
      then 0.85
      else 0
   local u_turtle_eco = if profile == "turtle" and rel < counter_odds then 0.65 else 0
   local boom = 18
      + 24 * (LEVEL_SCALE - 1)
      + u_peace * 55
      + u_early * 28
      + u_parity * 20
      + u_turtle_eco * 14
   if profile == "boom" and rel >= press_gate then
      boom -= 45 / LEVEL_SCALE
   end
   if capped or rich then
      boom -= 30
   end
   if threat_share >= 0.35 then
      boom -= 25
   end

   return {
      pressure = math.clamp(pressure, 0, 100),
      all_in = if sight.unlocated > 0 and not (primary and primary.start)
         then 0
         else math.clamp(all_in, 0, 100),
      boom = math.clamp(boom, 0, 100),
      defend = math.clamp(defend, 0, 100),
   }
end

function posture.think(ctx: Context): Posture
   local now = world.seconds
   local primary = enemies.primary
   local profile: enemies.Profile = if primary then primary.profile else "even"
   local own = math.max(1, sight.own)
   local rel = own / math.max(1, sight.enemy)
   local threat_share = home_threat_strength() / math.max(100, own)
   local peace_ended = ctx.peace_end > 0
      and now >= ctx.peace_end
      and posture.current == "boom"
      and posture.since < ctx.peace_end
   local urgent_defend = threat_share >= 0.4 or (profile == "rush" and posture.current ~= "defend")
   local urgent_boom_punish = profile == "boom"
      and posture.current == "boom"
      and now >= ctx.peace_end
      and rel >= levels.press

   if
      not urgent_defend
      and not urgent_boom_punish
      and not peace_ended
      and now - scored_at < RESCORE_SECONDS
   then
      return posture.current
   end
   scored_at = now

   local scores = score_all(ctx)

   local current: Posture = posture.current
   local best: Posture = current
   local best_score = score_of(scores, current)
      + (if urgent_defend or urgent_boom_punish or peace_ended then 0 else HYSTERESIS_BONUS)
   local function consider(candidate: Posture, value: number)
      if candidate ~= current and value > best_score then
         best, best_score = candidate, value
      end
   end
   consider("pressure", scores.pressure)
   consider("all_in", scores.all_in)
   consider("boom", scores.boom)
   consider("defend", scores.defend)

   local can_switch = urgent_defend
      or urgent_boom_punish
      or peace_ended
      or (now - posture.since >= MIN_HOLD_SECONDS)
   if best ~= current and can_switch then
      local previous: string = current
      set_current(best)
      posture.since = now
      posture.switches += 1
      if
         posture.first_pressure_s < 0
         and (best == "pressure" or best == "all_in")
         and now >= ctx.peace_end
      then
         posture.first_pressure_s = now
      end
      c3.report("posture", {
         from = previous,
         to = best :: string,
         score = math.round(score_of(scores, best)),
         profile = profile :: string,
         odds = math.round((own / math.max(1, sight.enemy)) * 100) / 100,
         eco = math.round((if primary then primary.eco_ratio else 1) * 100) / 100,
      })
   end
   return posture.current
end

function posture.note_pressure()
   if posture.first_pressure_s < 0 then
      posture.first_pressure_s = world.seconds
   end
end

function posture.save(): Saved
   return {
      current = posture.current :: string,
      since = posture.since,
      switches = posture.switches,
      first_pressure_s = posture.first_pressure_s,
      counter_until = counter_until,
   }
end

function posture.load(saved: Saved)
   local c = saved.current
   if c == "pressure" then
      set_current "pressure"
   elseif c == "all_in" then
      set_current "all_in"
   elseif c == "boom" then
      set_current "boom"
   elseif c == "defend" then
      set_current "defend"
   end
   posture.since = saved.since
   posture.switches = saved.switches
   posture.first_pressure_s = saved.first_pressure_s
   counter_until = saved.counter_until
end

return posture
