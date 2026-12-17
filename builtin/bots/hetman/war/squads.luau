--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The muster: foot an officer can lead waits by the town until an officer
-- and his drummer form it into a squad, and only then joins a force. Foot
-- that no officer formed in its time joins a force loose. The officers and
-- drummers the waiting foot needs are trained ahead of it (economy/lines).
local Enums = require "@lib/enums"
local vec = require "@lib/vec"
local world = require "@pkg/world"
type Entity = world.Entity
type Point = world.Point
local units = require "@pkg/units"
local grid = require "@pkg/grid"
local intel = require "@pkg/war/intel"

local squads = {
   needs_officer = false,
   needs_drummer = false,
   -- How many foot wait at the muster.
   waiting = 0,
   -- The troops an officer, or the troop itself, forms into squads.
   formable = {} :: { [string]: boolean },
}

local TASK = "muster"
-- How near the officer his drummer and his foot must stand, how far from
-- the town the muster stands towards the enemy, how long foot waits for an
-- officer, and how long between two walks of one unit to the muster.
local REACH = 20
local MUSTER_AHEAD = 18
local WAIT_SECONDS = 150
local WALK_SECONDS = 20
local ARRIVED = 8
-- An officer and a drummer cost what two soldiers do and a barracks' time:
-- a pair is trained for a squad this large, and a squad smaller than the
-- least is formed only of foot that has waited half its time.
local PREFERRED = 72
local LEAST_FORMED = 36
squads.first_cohort = PREFERRED

-- When each waiting unit came, and when it was last sent to the muster.
local came: { [number]: number } = {}
local walked: { [number]: number } = {}
-- The size an officer asked for last and did not get: he asks for the next
-- smaller one.
local asked: { [number]: number } = {}
-- Troops that waited out their time once and join forces loose, by id.
local expired: { [number]: boolean } = {}
-- A refill command is useful only after its last one had time to admit and
-- pull nearby foot into the formation.
local refilled: { [number]: number } = {}
local REFILL_SECONDS = 30
local REFILL_SHARE = 0.8
local next_refill = 0

local function muster_point(): Point
   local home = world.home
   local nearest: Point?, least = nil, math.huge
   for _, start in world.enemy_starts do
      local far = world.distance(home, start)
      if far < least then
         nearest, least = start, far
      end
   end
   if nearest == nil or least <= 0 then
      return world.ground(home)
   end
   return world.ground {
      x = home.x + (nearest.x - home.x) / least * MUSTER_AHEAD,
      z = home.z + (nearest.z - home.z) / least * MUSTER_AHEAD,
   }
end

local function walk(list: { Entity }, to: Point)
   local ids: { number } = {}
   for _, unit in list do
      if
         world.distance(unit, to) > ARRIVED
         and world.seconds - (walked[unit.id] or -math.huge) >= WALK_SECONDS
      then
         walked[unit.id] = world.seconds
         ids[#ids + 1] = unit.id
      end
   end
   if #ids > 0 then
      c3.command.move { unit_ids = ids, to = vec.xz(to.x, to.z) }
   end
end

-- Whether a unit is formable foot waiting at the muster.
function squads.waits(id: number): boolean
   return units.owner(id) == TASK
end

-- Fill resets formation progress. Check resting squads near reserves in a
-- single pass, after recruiting new squads, and keep it out of combat.
local function refill(used: { [number]: boolean })
   if world.seconds < next_refill then
      return
   end
   next_refill = world.seconds + 8
   local rows = c3.own.squads()
   for id, at in refilled do
      if world.seconds - at >= REFILL_SECONDS then
         refilled[id] = nil
      end
   end
   local reach = c3.data.rules.officer_search_radius
   local spare: { [string]: grid.Grid<Entity> } = {}
   local indexed = false
   for index = 1, rows.count do
      local size, count, id = rows:size(index), rows:members(index), rows:id(index)
      if size <= 0 or count >= math.ceil(size * REFILL_SHARE) or refilled[id] then
         continue
      end
      if not indexed then
         indexed = true
         for _, soldier in world.soldiers do
            local owner = units.owner(soldier.id)
            if soldier.squad_id ~= 0 or used[soldier.id] or (owner and owner ~= TASK) then
               continue
            end
            local group: grid.Grid<Entity> = spare[soldier.definition] or grid.new(reach)
            spare[soldier.definition] = group
            grid.add(group, soldier, soldier.x, soldier.z)
         end
         if next(spare) == nil then
            return
         end
      end
      local x, z, n = 0, 0, 0
      local troop: Entity?
      for _, member in c3.own.squad_members(id) do
         local unit = world.by_id[member]
         if unit then
            x, z, n = x + unit.x, z + unit.z, n + 1
            if squads.formable[unit.definition] then
               troop = unit
            end
         end
      end
      if not troop or troop.order or not spare[troop.definition] then
         continue
      end
      local center = { x = x / n, z = z / n }
      local _, candidate = grid.nearest(spare[troop.definition], center.x, center.z, reach * reach)
      if not candidate or intel.near(center, 45) > 0 then
         continue
      end
      refilled[id] = world.seconds
      c3.command.combat { unit_ids = { troop.id }, kind = Enums.CombatEntityCommandKind.FillSquad }
      c3.report("squad-refill", { squad = id, members = count, size = size })
      return
   end
end

function squads.think()
   local officer = world.of_role[world.ROLE.officer]
   local recruitment = world.recruitment(officer)
   squads.needs_officer, squads.needs_drummer = false, false
   squads.waiting = 0
   -- Where the barracks' foot leads its own ranks (Ukraine's: no officer,
   -- each troop its own leader), one of the waiting soldiers forms them.
   local barracks_troop = world.of_role[world.ROLE.pikeman] or world.of_role[world.ROLE.musketeer]
   local self_led = false
   if
      barracks_troop and (recruitment == nil or not table.find(recruitment.troops, barracks_troop))
   then
      local own = world.recruitment(barracks_troop)
      if own and not own.needs_drummer and table.find(own.troops, barracks_troop) then
         recruitment, officer, self_led = own, barracks_troop, true
      end
   end
   if officer == nil or recruitment == nil or #recruitment.troops == 0 then
      units.release_all(TASK)
      return
   end
   local formable: { [string]: boolean } = {}
   for _, troop in recruitment.troops do
      formable[troop] = true
   end
   squads.formable = formable
   local sizes: { number } = {}
   for _, formation in recruitment.formations do
      if formation.group == 0 and not table.find(sizes, formation.units) then
         sizes[#sizes + 1] = formation.units
      end
   end
   table.sort(sizes, function(a: number, b: number): boolean
      return a > b
   end)
   local least = sizes[#sizes]
   if least == nil then
      return
   end
   local step = least
   for _, size in sizes do
      if size <= PREFERRED then
         step = size
         break
      end
   end
   local muster = muster_point()
   local home = world.landmass(world.home)

   local foot: { Entity }, officers: { Entity }, drummers: { Entity } = {}, {}, {}
   local oldest = 0
   local by_troop: { [string]: number } = {}
   -- A drummer bears no arms: the officers and drummers are among all own objects.
   for _, unit in world.own do
      local id = unit.id
      local definition = unit.definition
      if
         definition ~= officer
         and definition ~= recruitment.drummer
         and not formable[definition]
      then
         continue
      end
      if unit.squad_id ~= 0 or not unit.can_receive_orders or world.landmass(unit) ~= home then
         if units.owner(id) == TASK then
            units.release(id)
         end
         continue
      end
      if not self_led and (definition == officer or definition == recruitment.drummer) then
         if not units.claim(TASK, "war", id) then
            continue
         end
         if definition == officer then
            officers[#officers + 1] = unit
         else
            drummers[#drummers + 1] = unit
         end
      elseif formable[definition] and not expired[id] then
         local owner = units.owner(id)
         if owner ~= nil and owner ~= TASK then
            continue
         end
         came[id] = came[id] or world.seconds
         if world.seconds - came[id] > WAIT_SECONDS then
            expired[id] = true
            units.release(id)
            continue
         end
         -- Below Hetman's posts, which station soldiers from the waiting foot.
         units.claim(TASK, "economy", id)
         oldest = math.max(oldest, world.seconds - came[id])
         foot[#foot + 1] = unit
         by_troop[definition] = (by_troop[definition] or 0) + 1
      end
   end
   for id in came do
      if not world.by_id[id] then
         came[id], walked[id], expired[id] = nil, nil, nil
      end
   end
   for id in walked do
      if not world.by_id[id] then
         walked[id] = nil
      end
   end
   -- An officer's ask is kept while he lives.
   for id in asked do
      if not world.by_id[id] then
         asked[id] = nil
      end
   end
   squads.waiting = #foot
   walk(foot, muster)
   if self_led then
      -- Leaders from the foot at the muster, one for each squad it fills.
      table.sort(foot, function(a: Entity, b: Entity): boolean
         return world.distance(a, muster) < world.distance(b, muster)
      end)
      local leaders = if #foot >= least then math.max(1, math.floor(#foot / step)) else 0
      for index = 1, leaders do
         officers[index] = foot[(index - 1) * step + 1]
      end
   end

   -- Form what the officers can; a pair short of foot or apart walks to the muster.
   local used: { [number]: boolean } = {}
   local free_drummers = table.clone(drummers)
   local formed = 0
   for _, leader in officers do
      local drummer: Entity?
      if recruitment.needs_drummer then
         local best, least_far = 0, math.huge
         for index, candidate in free_drummers do
            local far = world.distance(candidate, leader)
            if far < least_far then
               best, least_far = index, far
            end
         end
         if best == 0 then
            walk({ leader }, muster)
            continue
         end
         drummer = table.remove(free_drummers, best)
      end
      local near: { [string]: { Entity } } = {}
      for _, unit in foot do
         if not used[unit.id] and world.distance(unit, leader) <= REACH then
            local list = near[unit.definition] or {}
            near[unit.definition] = list
            list[#list + 1] = unit
         end
      end
      local troop: string?, count = nil, 0
      for definition, list in near do
         if #list > count then
            troop, count = definition, #list
         end
      end
      local drummed = drummer == nil or world.distance(drummer, leader) <= REACH
      local size: number?
      for _, candidate in sizes do
         if
            candidate <= count
            and candidate < (asked[leader.id] or math.huge)
            and (candidate >= LEAST_FORMED or oldest >= WAIT_SECONDS / 2)
         then
            size = candidate
            break
         end
      end
      if troop and size and drummed then
         for _, formation in recruitment.formations do
            if formation.group == 0 and formation.units == size then
               c3.command.create_squad {
                  officer_id = leader.id,
                  formation = formation.id,
                  troop = troop,
               }
               if size > least then
                  asked[leader.id] = size
               else
                  asked[leader.id] = nil
               end
               local list = near[troop] :: { Entity }
               table.sort(list, function(a: Entity, b: Entity): boolean
                  return world.distance(a, leader) < world.distance(b, leader)
               end)
               for index = 1, size do
                  used[list[index].id] = true
               end
               formed += 1
               c3.report("squad", { units = size, troop = troop })
               break
            end
         end
      else
         walk(if drummer then { leader, drummer } else { leader }, muster)
      end
   end

   -- With two troop types in training neither may reach half a full
   -- squad before the older foot leaves. A single pair can lead either
   -- type, so start that pair as soon as the smaller formation is near.
   local wanted, largest = 0, 0
   for _, waiting in by_troop do
      largest = math.max(largest, waiting)
      wanted += math.floor((waiting + step / 2) / step)
   end
   if largest >= math.max(least, LEAST_FORMED / 2) then
      wanted = math.max(wanted, 1)
   end
   wanted -= formed
   refill(used)
   if self_led then
      return
   end
   squads.needs_officer = #officers - formed < wanted
   squads.needs_drummer = recruitment.needs_drummer
      and #drummers - formed < math.max(wanted, #officers - formed)
end

return squads
