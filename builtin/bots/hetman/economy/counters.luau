--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- A little evidence shifts a few queues. It takes a credible sample of the
-- opponent's estimated force to change the balance of the whole army.
local world = require "@pkg/world"
local enemies = require "@pkg/strategy/enemies"

export type Mix = { pike: number, cavalry: number, guns: number }
local counters = {}
local held: Mix = { pike = 0.65, cavalry = 0, guns = 0 }
local held_at = -math.huge
local HOLD_SECONDS = 75

function counters.mix(): Mix
   if world.seconds - held_at < HOLD_SECONDS then
      return held
   end
   held_at = world.seconds
   local foe = enemies.primary
   local seen = foe and foe.composition
   held = { pike = 0.65, cavalry = 0, guns = 0 }
   if foe and seen and seen.total > 0 then
      local weight = math.min(1, seen.total / math.max(300, foe.army))
      local target = math.clamp(0.42 + seen.horse_share - seen.shot_share * 0.25, 0.3, 0.85)
      held.pike += (target - held.pike) * weight
      held.cavalry = weight * seen.shot_share
      held.guns = weight
         * math.min(0.5, seen.gun_share + (if foe.profile == "turtle" then 0.35 else 0))
   end
   return held
end

return counters
