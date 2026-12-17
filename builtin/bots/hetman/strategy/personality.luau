--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The match's personality: which optional tactics this game plays. Each
-- tactic registers a weight, the share of games players use it in for the
-- match's setup, and is drawn once from the seat's seed, so games differ by
-- seed while a reloaded game draws the same.

local world = require "@pkg/world"
local personality = {}

export type Doctrine =
   "pressure17"
   | "mounted_disruption"
   | "protected_boom"
   | "transition18"
   | "crossing"

local weights: { [string]: () -> number } = {}
local drawn: { [string]: boolean } = {}

function personality.register(name: string, weight: () -> number)
   weights[name] = weight
end

-- A 32-bit product kept exact: a full one would pass a double's 53 bits.
local function mul(a: number, b: number): number
   local high = (a * bit32.rshift(b, 16)) % 65536
   return (high * 65536 + a * bit32.band(b, 65535)) % 4294967296
end

-- A share in [0, 1) from the seed and the tactic's name, so tactics draw
-- apart from each other.
local function roll(name: string): number
   local hash = bit32.bxor(c3.seat.seed, 2166136261)
   for i = 1, #name do
      hash = bit32.bxor(hash, string.byte(name, i))
      hash = mul(hash, 16777619)
   end
   hash = bit32.bxor(hash, bit32.rshift(hash, 15))
   hash = mul(hash, 2246822519)
   hash = bit32.bxor(hash, bit32.rshift(hash, 13))
   return hash / 4294967296
end

-- Stable review deadlines per desk and seat. The previous action time
-- anchors the draw, so an extra observation cannot move a pending review.
function personality.interval(name: string, seconds: number, last: number): number
   if last < 0 then
      return seconds
   end
   return seconds * (0.8 + 0.4 * roll(name .. "/" .. math.floor(last)))
end

function personality.on(name: string): boolean
   local on = drawn[name]
   if on == nil then
      local weight = weights[name]
      local share = if weight then weight() else 0
      local rolled = roll(name)
      on = rolled < share
      drawn[name] = on
      c3.report(
         "personality",
         { tactic = name, on = on, weight = share, roll = math.round(rolled * 1000) / 1000 }
      )
   end
   return on :: boolean
end

-- Only choose a line that the nation's enabled buildings actually
-- train. Keep a generic replacement and its national variant distinct.
function personality.opening(
   country: string?,
   peace: number,
   crossing: boolean,
   low: boolean
): Doctrine
   if crossing then
      return "crossing"
   end
   if not country then
      return "pressure17"
   end
   local nation = c3.data.nations[country]
   if not nation then
      return "pressure17"
   end
   local role = world.ROLE
   local enabled: { [string]: boolean } = {}
   local century = false
   for _, member in nation.members do
      enabled[member.id] = member.enabled
   end
   for _, research in nation.research do
      if research.enabled and research.century then
         century = true
      end
   end
   local mounted, advanced, foot = 0, false, 0
   for _, member in nation.members do
      if not member.enabled then
         continue
      end
      if
         member.ai_role ~= role.stable
         and member.ai_role ~= role.barracks
         and member.ai_role ~= role.barracks18
      then
         continue
      end
      for _, line in member.builds do
         if not line.product or not enabled[line.product] then
            continue
         end
         if member.ai_role == role.barracks18 then
            advanced = true
         elseif member.ai_role == role.stable then
            -- The normal catalog pass has only visited the starting
            -- workers. Read the enabled stable products before the draw.
            local name = country .. "/" .. line.product
            world.learn(name)
            local unit = world.fact_of(name)
            if unit and unit.mounted and unit.armed then
               mounted += 1
            end
         else
            foot += 1
         end
      end
   end

   local quiet = peace >= 8
   local boom = if quiet or low then 1.6 else 0.8
   local tech = if century and advanced and not low then (if quiet then 1.6 else 0.75) else 0
   local riding = if mounted > 0 and not low
      then math.min(1.5, 0.6 + mounted * 0.25) * (if quiet then 0.4 else 1)
      else 0
   local pressure = if foot > 0 then (if quiet then 0.35 else 1.3) else 0
   local draw = roll("opening/" .. country) * (boom + tech + riding + pressure)
   if draw < boom then
      return "protected_boom"
   end
   if draw < boom + tech then
      return "transition18"
   end
   if draw < boom + tech + riding then
      return "mounted_disruption"
   end
   return "pressure17"
end

return personality
