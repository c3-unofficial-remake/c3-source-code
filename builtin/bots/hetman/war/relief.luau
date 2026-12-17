--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- A visible threat to an ally has a useful intervention window. A force
-- arriving later can pin the attacker on another front instead.
local world = require "@pkg/world"
local vec = require "@lib/vec"
local sight = require "@pkg/war/sight"
local force = require "@pkg/war/force"

export type Call = {
   ally: number,
   attacker: number,
   point: world.Point,
   strength: number,
   need: number,
   deadline: number,
   eta: number?,
   reserve_eta: number?,
}
local relief = { call = nil :: Call? }
local reviewed = -math.huge
local REVIEW_SECONDS = 10

local function arrival(f: force.Force, to: world.Point): number?
   if f.count == 0 or f.state == "retreat" or f.held_back.on then
      return nil
   end
   local speed = math.huge
   for _, unit in f.units do
      local fact = world.fact(unit)
      if fact and fact.speed > 0 and not fact.artillery then
         speed = math.min(speed, fact.speed)
      end
   end
   if speed == math.huge then
      return nil
   end
   local route = c3.query.route(
      vec.xz(f.center.x, f.center.z),
      vec.xz(to.x, to.z),
      { known_buildings = true, danger_weight = 0.5 }
   )
   return if route.reachable then route.length / speed + 15 else nil
end

function relief.review(main: force.Force, reserve: force.Force, safe: boolean)
   if not safe or world.ally_count == 0 then
      relief.call = nil
      return
   end
   if world.seconds - reviewed < REVIEW_SECONDS then
      return
   end
   reviewed = world.seconds
   local best: Call?
   local land = world.landmass(world.home)
   for ally, town in world.allies do
      if land == 0 or world.landmass(town) ~= land then
         continue
      end
      local enemy, mass = 0, nil :: sight.Group?
      for _, group in sight.groups do
         if
            group.landmass ~= land
            or group.confidence < 0.6
            or world.distance(group, town) > 70
         then
            continue
         end
         enemy += group.strength * group.confidence
         if not mass or group.strength > mass.strength then
            mass = group
         end
      end
      if not mass or enemy < 200 then
         continue
      end
      local defending = sight.allied(town, 90)
      local need = 1.2 * enemy - defending
      if need <= 0 or (best and need <= best.need) then
         continue
      end
      -- A surviving garrison buys time, a bare town needs help immediately.
      local horizon = 45 + 85 * math.min(1, defending / enemy)
      best = {
         ally = ally,
         attacker = mass.owner,
         point = { x = mass.x, z = mass.z },
         strength = enemy,
         need = need,
         deadline = horizon,
         eta = nil,
         reserve_eta = nil,
      }
   end
   if best then
      best.eta = arrival(main, best.point)
      best.reserve_eta = arrival(reserve, best.point)
   end
   relief.call = best
end

function relief.can_send(call: Call, f: force.Force): boolean
   local eta = if f.job == "reserve" then call.reserve_eta else call.eta
   return eta ~= nil
      and eta <= call.deadline
      and f.strength >= call.need
      and f.state ~= "retreat"
      and not f.held_back.on
end

return relief
