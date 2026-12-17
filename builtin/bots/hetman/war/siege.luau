--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The siege of a town that fires from its buildings: the guns shell it from
-- beyond that fire, the army waits just outside it and cuts down the
-- peasants who come out to rebuild, and closes once the fire is silenced.
-- The town falls building by building from its edge, barracks and stables
-- as much as its centres: a town is out only when nothing of it stands.
local Enums = require "@lib/enums"
local vec = require "@lib/vec"
local world = require "@pkg/world"
type Point = world.Point
type Entity = world.Entity
local units = require "@pkg/units"
local intel = require "@pkg/war/intel"
local memory = require "@pkg/strategy/memory"
local force = require "@pkg/war/force"
type Force = force.Force
type Goal = force.Goal

local siege = {
   -- The building under siege, and where the army and the guns stand for it.
   target = nil :: number?,
   -- The enemy whose town is under siege.
   owner = nil :: number?,
   stand = nil :: Point?,
   battery = nil :: Point?,
   -- Demand for a longer-range gun while the army holds at the edge.
   needs_guns = false,
   -- The target the stand and the battery were found for.
   placed = nil :: number?,
}

local TASK = "siege"
-- Peasants within this far of the enemy's start are its town's; the army
-- stands this far beyond the edge of the buildings' fire, found in steps
-- of so much along the line from the target to the army.
local TOWN = 130
local MARGIN = 6
local STEP = 2
local STEPS = 60
-- The guns are told again so often.
local SHELL_SECONDS = 15
-- A visible target whose health does not move for this long has either lost
-- its battery or is being repaired. Give the main army back to the planner
-- instead of holding a siege forever.
local PROGRESS_SECONDS = 90
local shelled = -math.huge
local reported = 0
local progress_target: number? = nil
local progress_health = 0
local progress_at = -math.huge

local function fire(point: Point): number
   return c3.query.danger(vec.xz(point.x, point.z), Enums.ObjectMedium.Land).buildings
end

-- The first point out of the buildings' fire on the line from a point to
-- the army, and so far beyond it.
local function out_of_fire(from: Point, toward: Point, beyond: number): Point?
   local dx, dz = toward.x - from.x, toward.z - from.z
   local length = math.sqrt(dx * dx + dz * dz)
   if length < 1 then
      return nil
   end
   dx, dz = dx / length, dz / length
   for index = 0, STEPS do
      local d = index * STEP
      local point = { x = from.x + dx * d, z = from.z + dz * d }
      if fire(point) <= 0 then
         return world.ground { x = point.x + dx * beyond, z = point.z + dz * beyond }
      end
   end
   return nil
end

-- The enemy's building nearest the army on its landmass: the siege peels
-- the town from its edge, and a player stands while any building does.
local function next_building(owner: number, army: Point): Entity?
   local enemy = intel.by_slot[owner]
   if enemy == nil then
      return nil
   end
   local land = world.landmass(army)
   local best: Entity?, least = nil, math.huge
   for _, building in enemy.buildings do
      if world.landmass(building) ~= land then
         continue
      end
      local far = world.distance(building, army)
      if far < least then
         best, least = building, far
      end
   end
   return best
end

local function guns_of(main: Force): { Entity }
   local list: { Entity } = {}
   for _, unit in main.units do
      local fact = world.fact(unit)
      if fact and fact.artillery then
         list[#list + 1] = unit
      end
   end
   for _, gun in world.guns do
      if units.owner(gun.id) == TASK then
         list[#list + 1] = gun
      end
   end
   return list
end

function siege.release()
   units.release_all(TASK)
   siege.target, siege.stand, siege.battery, siege.placed = nil, nil, nil, nil
   siege.needs_guns, siege.owner, reported, shelled = false, nil, 0, -math.huge
   progress_target, progress_health, progress_at = nil, 0, -math.huge
end

local function supplied(gun: Entity, minimum: number, land: number): boolean
   local fact = world.fact(gun)
   return fact ~= nil
      and fact.attack_range >= minimum
      and world.landmass(gun) == land
      and (world.stock[Enums.ResourceKind.Coal] or 0) >= fact.shot_coal
      and (world.stock[Enums.ResourceKind.Iron] or 0) >= fact.shot_iron
end

-- Travel time and time out of sight are not evidence that shells failed.
local function stalled(id: number, row: SeenRows?): boolean
   if not row or not row:visible(1) then
      progress_target = nil
      return false
   end
   local health = row:health(1)
   if progress_target ~= id or health < progress_health then
      progress_target, progress_health, progress_at = id, health, world.seconds
   end
   return world.seconds - progress_at >= PROGRESS_SECONDS
end

-- The siege's goal for the main army against an enemy's town: the edge
-- building where its fire does not reach, else the stand out of the fire
-- with the guns shelling, or the peasants that come out by it.
local function plan(main: Force, owner: number): Goal?
   -- The building in hand stays the target until it falls: re-picked by
   -- nearness, the army went back and forth between two of them.
   local enemy = intel.by_slot[owner]
   if not enemy then
      return nil
   end
   local edge: Entity?
   for _, building in enemy.buildings do
      if building.id == siege.target then
         edge = building
         break
      end
   end
   edge = edge or next_building(owner, main.center)
   if not edge then
      return nil
   end
   local id, target = edge.id, { x = edge.x, z = edge.z }
   if memory.held("siege:" .. id) then
      return nil
   end
   if siege.target ~= id then
      siege.release()
      siege.owner, siege.target = owner, id
   end
   if fire(target) <= 0 then
      local kind = world.fact(edge)
      local action = if kind and kind.capturable then "take" else "raze"
      siege.battery, siege.placed, siege.needs_guns = nil, nil, false
      units.release_all(TASK)
      return {
         kind = "attack",
         key = "siege:" .. action .. ":" .. id,
         x = target.x,
         z = target.z,
         target = id,
         why = "siege: exposed edge",
      }
   end
   -- The stand and the battery are found once a target: found again as
   -- the army shifts, they walked the guns about and never let them fire.
   if siege.placed ~= id or siege.stand == nil then
      siege.stand = out_of_fire(target, main.center, MARGIN)
      siege.battery = if siege.stand
         then out_of_fire(target, main.center, 0) or siege.stand
         else nil
      siege.placed = id
   end
   local stand, battery = siege.stand, siege.battery
   if not stand or not battery or fire(stand) > 0 or fire(battery) > 0 then
      c3.report("siege-blocked", { target = id, why = "no safe battery position" })
      return nil
   end
   local far, land = world.distance(battery, target), world.landmass(battery)
   local ready, firing = false, false
   for _, gun in guns_of(main) do
      if supplied(gun, far, land) then
         ready = true
         if supplied(gun, world.distance(gun, target), land) then
            firing = true
            break
         end
      end
   end
   siege.needs_guns = not ready
   if stalled(id, if firing then c3.seen.object(id) else nil) then
      c3.report("siege-stalled", { target = id, seconds = math.round(world.seconds - progress_at) })
      return nil
   end
   if not ready then
      return {
         kind = "hold",
         key = "siege:waiting:" .. id,
         x = stand.x,
         z = stand.z,
         why = "waiting for a supplied battery",
      }
   end
   -- The town's peasants the team knows of out of the fire are cut down,
   -- the nearest first: hundreds of them rebuild faster than the guns
   -- bring the town down.
   local peasants = enemy.peasants
   local prey: Entity?, least = nil, math.huge
   for _, peasant in peasants do
      local away = world.distance(peasant, main.center)
      if
         away < least
         and enemy
         and enemy.start
         and world.distance(peasant, enemy.start) <= TOWN
         and fire(peasant) <= 0
      then
         prey, least = peasant, away
      end
   end
   if prey then
      return {
         kind = "attack",
         key = "siege:peasants",
         x = prey.x,
         z = prey.z,
         why = "siege: the peasants",
      }
   end
   return {
      kind = "hold",
      key = "siege:" .. id,
      x = stand.x,
      z = stand.z,
      why = "siege: out of the town's fire",
   }
end

-- A siege under way is an attempt too. Check it before claiming or ordering
-- the battery, and end it when the same army would walk into the guns that
-- already beat it. nil lets the caller choose another goal.
local function allowed(main: Force, goal: Goal): Goal?
   local brought = memory.plan(main)
   local penalty, skip = memory.penalty(goal, "assault", brought, goal.key)
   if skip == nil then
      return goal
   end
   if skip ~= "held off" then
      memory.skip(main.job, "assault", "siege", goal, brought, penalty, skip)
   end
   return nil
end

-- The guns that outrange the fire: out of the army, to the battery at its
-- edge, and those in reach shell the target; the rest stay with the army.
-- Called only after the failure memory allows the siege (allowed).
function siege.command(main: Force)
   local id, stand, battery = siege.target, siege.stand, siege.battery
   if id == nil or stand == nil or battery == nil or siege.needs_guns then
      return
   end
   local held = c3.seen.object(id)
   if held == nil then
      return
   end
   local at = held:position(1)
   local target = { x = at.x, z = at.z }
   local far = world.distance(battery, target)
   local placing: { number } = {}
   local shelling: { number } = {}
   for _, gun in guns_of(main) do
      local fact = world.fact(gun)
      if
         fact
         and supplied(gun, far, world.landmass(battery))
         and units.claim(TASK, "war", gun.id)
      then
         if world.distance(gun, target) <= fact.attack_range then
            shelling[#shelling + 1] = gun.id
         else
            placing[#placing + 1] = gun.id
         end
      elseif units.owner(gun.id) == TASK then
         units.release(gun.id)
      end
   end
   if world.seconds - shelled >= SHELL_SECONDS then
      shelled = world.seconds
      if #placing > 0 then
         force.ordered(
            main,
            placing[1],
            c3.command.move { unit_ids = placing, to = vec.xz(battery.x, battery.z) }
         )
      end
      -- A battery beyond the guns' sight shells the ground the building
      -- stands on: an order at what the team does not see is refused.
      if #shelling > 0 and held:visible(1) then
         force.ordered(main, shelling[1], c3.command.attack { unit_ids = shelling, target_id = id })
      elseif #shelling > 0 then
         force.ordered(
            main,
            shelling[1],
            c3.command.move {
               unit_ids = shelling,
               to = vec.xz(target.x, target.z),
               attack_point = true,
            }
         )
      end
   end
   if reported ~= id then
      reported = id
      c3.report("siege", {
         target = id,
         x = math.round(target.x),
         z = math.round(target.z),
         stand_x = math.round(stand.x),
         stand_z = math.round(stand.z),
         guns = #placing + #shelling,
         battery = #placing + #shelling > 0,
         fire = math.round(fire(target)),
      })
   end
end

-- The guns shell a visible armed enemy building they outrange, in any
-- stance, from just inside their own reach and outside its fire: there
-- they lose nothing, and the army stays where its plan has it. They leave
-- it, and keep off for a while, when enemy soldiers come at them.
local BOMBARD = "bombard"
-- How far inside their reach the guns stand, and the foot that go with
-- them to stand just beyond the building's reach: from the guns' reach it
-- is out of their sight, and its ground shelled blind is not hit.
local SHORT = 3
local ESCORT = 6
local KEEP_OFF_SECONDS = 30
local bombarded = -math.huge
local kept_off = -math.huge
local battery: Force? = nil
-- The building the guns shell: begun on one they see, kept while it stands
-- where it was seen; armed buildings do not move.
local bombarding: number? = nil

local function stop_bombarding()
   units.release_all(BOMBARD)
   bombarding = nil
end

-- held: why the guns may not bombard now (a siege that takes them, peace,
-- a defence at home that needs every soldier); nil, they may.
function siege.bombard(main: Force, held: string?)
   if held ~= nil or siege.target ~= nil then
      stop_bombarding()
      return
   end
   local guns: { Entity } = {}
   for _, unit in main.units do
      local fact = world.fact(unit)
      if fact and fact.artillery then
         guns[#guns + 1] = unit
      end
   end
   for _, gun in world.guns do
      if units.owner(gun.id) == BOMBARD then
         guns[#guns + 1] = gun
      end
   end
   if #guns == 0 then
      stop_bombarding()
      return
   end
   local x, z = 0, 0
   for _, gun in guns do
      x += gun.x
      z += gun.z
   end
   local middle = { x = x / #guns, z = z / #guns }
   local land = world.landmass(middle)
   local now = world.seconds
   local escort: { Entity } = {}
   for _, soldier in world.soldiers do
      if units.owner(soldier.id) == BOMBARD then
         escort[#escort + 1] = soldier
      end
   end
   -- The guns and their escort as a force of their own, for whether
   -- soldiers come at them.
   local party = table.clone(guns)
   for _, soldier in escort do
      party[#party + 1] = soldier
   end
   local made = battery or force.new(0, "main", world.home)
   battery = made
   made.units, made.center, made.spread = party, middle, 0
   if now - kept_off < KEEP_OFF_SECONDS then
      return
   end
   if force.soldiers_coming(made) then
      kept_off = now
      stop_bombarding()
      return
   end
   local target: Entity?, reach, least = nil, 0, math.huge
   for _, building in world.strongholds do
      local fact = world.fact(building)
      if
         (building.visible or building.id == bombarding)
         and fact
         and fact.armed
         and fact.attack_range > 0
         and world.landmass(building) == land
      then
         local far = world.distance(building, middle)
         if far < least then
            target, reach, least = building, fact.attack_range, far
         end
      end
   end
   if target == nil then
      stop_bombarding()
      return
   end
   -- Their escort is loose foot only: a soldier taken out of a squad left
   -- the rest of it out of the army's orders. Without the whole escort the
   -- guns do not go: alone, they went out unguarded.
   if #escort < ESCORT then
      local foot: { Entity } = {}
      for _, unit in main.units do
         local fact = world.fact(unit)
         if
            fact
            and unit.squad_id == 0
            and not fact.artillery
            and not fact.mounted
            and units.owner(unit.id) ~= BOMBARD
         then
            foot[#foot + 1] = unit
         end
      end
      if #escort + #foot < ESCORT then
         stop_bombarding()
         return
      end
      table.sort(foot, function(a: Entity, b: Entity): boolean
         return world.distance(a, middle) < world.distance(b, middle)
      end)
      for index = 1, ESCORT - #escort do
         if units.claim(BOMBARD, "war", foot[index].id) then
            escort[#escort + 1] = foot[index]
         end
      end
      if #escort < ESCORT then
         stop_bombarding()
         return
      end
   end
   local at = { x = target.x, z = target.z }
   local outrange = reach + MARGIN + SHORT
   local chosen: { Entity } = {}
   local shortest = math.huge
   for _, gun in guns do
      local fact = world.fact(gun)
      if fact and supplied(gun, outrange, land) and units.claim(BOMBARD, "war", gun.id) then
         chosen[#chosen + 1] = gun
         shortest = math.min(shortest, fact.attack_range)
      elseif units.owner(gun.id) == BOMBARD then
         units.release(gun.id)
      end
   end
   if #chosen == 0 then
      bombarding = nil
      return
   end
   bombarding = target.id
   local away = world.distance(at, middle)
   if away < 1 then
      stop_bombarding()
      return
   end
   local stand_off = shortest - SHORT
   local stand = world.ground({
      x = at.x + (middle.x - at.x) / away * stand_off,
      z = at.z + (middle.z - at.z) / away * stand_off,
   }, land)
   local edge_off = reach + MARGIN
   local edge = world.ground({
      x = at.x + (middle.x - at.x) / away * edge_off,
      z = at.z + (middle.z - at.z) / away * edge_off,
   }, land)
   if fire(stand) > 0 then
      stop_bombarding()
      return
   end
   if now - bombarded < SHELL_SECONDS then
      return
   end
   bombarded = now
   local placing: { number } = {}
   local shelling: { number } = {}
   for _, gun in chosen do
      local far = world.distance(gun, at)
      if far <= (world.fact(gun) :: any).attack_range and fire(gun) <= 0 then
         shelling[#shelling + 1] = gun.id
      else
         placing[#placing + 1] = gun.id
      end
   end
   if #placing > 0 then
      c3.command.move { unit_ids = placing, to = vec.xz(stand.x, stand.z) }
   end
   if #escort > 0 then
      local ids: { number } = {}
      for _, soldier in escort do
         ids[#ids + 1] = soldier.id
      end
      c3.command.move { unit_ids = ids, to = vec.xz(edge.x, edge.z) }
   end
   -- Out of sight, they shell the ground it stands on: an order at what the
   -- team does not see is refused.
   if #shelling > 0 and target.visible then
      c3.command.attack { unit_ids = shelling, target_id = target.id }
   elseif #shelling > 0 then
      c3.command.move { unit_ids = shelling, to = vec.xz(at.x, at.z), attack_point = true }
   end
end

-- The enemy whose town fires on a point, if any: its buildings stand
-- within the town's reach of it.
local function town_at(point: Point): number?
   if fire(point) <= 0 then
      return nil
   end
   for slot, enemy in intel.by_slot do
      for _, building in enemy.buildings do
         if world.distance(building, point) <= TOWN then
            return slot
         end
      end
   end
   return nil
end

-- A siege is a tactic within an admitted operation. Every renewal must
-- pass the strategic veto and retreat gates before it can order the army.
function siege.direct(main: Force, directive: Goal): Goal?
   if directive.kind ~= "attack" then
      return directive
   end
   local owner = town_at(directive)
   if not owner then
      return directive
   end
   if siege.owner ~= owner then
      siege.release()
   end
   local goal = plan(main, owner)
   if goal then
      return allowed(main, goal)
   end
   if siege.target then
      memory.hold("siege:" .. siege.target, PROGRESS_SECONDS)
   end
   memory.hold(directive.key, PROGRESS_SECONDS)
   siege.release()
   return nil
end

return siege
