--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- How a soldier is told to walk. An attack-move draws its weapon as the
-- order starts, and the weapon stays drawn until a plain move lowers it:
-- so a walk goes with an attack-move only where an enemy can be met, and
-- a soldier that comes to rest on own ground gets one plain move there.
-- An enemy can be met off own ground, at either end of the walk, and on
-- it while one is in sight there. A soldier on a plain
-- move still fights what attacks it.
-- And an order is given once: a soldier told to go where it was last told
-- to go walks a step and turns back, so it is told again only when the
-- place changes, or when it stands idle clearly off it, and then not
-- every think.
local vec = require "@lib/vec"
local world = require "@pkg/world"
type Point = world.Point

local orders = {}

-- Two places this near are one place; an idle soldier this far past its
-- task's slack from its place is off it, and is told again no sooner than
-- so many seconds after the last time.
local BAND = 3
local OFF = 15
local AGAIN_SECONDS = 20
-- Where each unit was last told to go, when, and whether with a plain
-- move; forgotten with the unit.
type Told = { x: number, z: number, at: number, calm: boolean }
local last: { [number]: Told } = {}
local PRUNE_SECONDS = 30
local pruned = 0

-- Whether a unit, or a squad by one of its men, its middle and whether any
-- of it still walks, is to be told to go to a place: it is further from it
-- than the slack, and it was not told this place before, or stands idle
-- clearly off it, or walks there on a plain move while the walk is calm
-- no longer: an enemy came in sight on own ground, and a soldier on a
-- plain move walks past one that cuts down peasants beside it.
function orders.due(
   id: number,
   at: Point,
   idle: boolean,
   to: Point,
   slack: number,
   calm: boolean,
   replace_mode: boolean?,
   passing: boolean?
): boolean
   local far = world.distance(at, to)
   local was = last[id]
   if replace_mode and not idle and was and was.calm ~= calm then
      return true
   end
   -- A defender walking through its station can still be on a march past it.
   -- Check where it was sent before counting it as arrived.
   if far <= slack and not passing then
      return false
   end
   if was == nil or world.distance(was, to) > BAND then
      return true
   end
   if not idle then
      return was.calm and not calm
   end
   return far > slack + OFF and world.seconds - was.at >= AGAIN_SECONDS
end

-- Sends the units to a point, with a plain move where the walk is calm.
function orders.move(ids: { number }, to: Point, calm: boolean, facing: vector?)
   if #ids == 0 then
      return
   end
   c3.command.move {
      unit_ids = ids,
      to = vec.xz(to.x, to.z),
      facing = facing,
      attack_move = if calm then nil else true,
   }
   for _, id in ids do
      local was = last[id]
      if was ~= nil and world.distance(was, to) <= BAND then
         was.x, was.z, was.at, was.calm = to.x, to.z, world.seconds, calm
      else
         last[id] = { x = to.x, z = to.z, at = world.seconds, calm = calm }
      end
   end
end

function orders.think()
   if world.seconds - pruned >= PRUNE_SECONDS then
      pruned = world.seconds
      local living: { [number]: boolean } = {}
      for _, entity in world.own do
         living[entity.id] = true
      end
      for id in last do
         if not living[id] then
            last[id] = nil
         end
      end
   end
end

return orders
