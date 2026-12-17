--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Raids by sea: while no landing of the main army is under way, a party of
-- its soldiers takes a ferry to the enemy's coast by an exposed part of its
-- economy (peasants, a mine, an outlying building) and goes ashore there,
-- where it is the landing force (war/forces) and fights what it can take.
-- The ferry comes back for the next party.
local Enums = require "@lib/enums"
local vec = require "@lib/vec"
local world = require "@pkg/world"
type Point = world.Point
type Entity = world.Entity
local units = require "@pkg/units"
local intel = require "@pkg/war/intel"
local sight = require "@pkg/war/sight"
local strategy = require "@pkg/war/strategy"
local landing = require "@pkg/war/landing"
local fleet = require "@pkg/naval/fleet"

local searaid = {
   -- The shore the last party landed at, the ground it falls back to, and
   -- when; the seconds it forms there.
   beach = nil :: Point?,
   landed_at = -math.huge,
   FORM_SECONDS = 20,
}

type Shore = { id: number, x: number, z: number, landmass: number, water: number }

local TASK = "searaid"
-- The party: so many soldiers, from an army of at least so many, nearest
-- the shore it leaves from; a target whose known defence is this many
-- times under its strength.
local PARTY = 40
local LEAST_ARMY = 90
local ODDS = 2
-- The party is taken from soldiers this near the shore it leaves from, and
-- is not raised with fewer than this share of it there.
local MUSTER_REACH = 120
local MUSTER_SHARE = 0.75
-- The first raid waits for this minute, and each next one so long.
local FIRST_MINUTE = 8
local EVERY_SECONDS = 150
-- A phase gives up after so long; a ferry or a soldier this near a shore
-- is at it; the ferry and the party are told again so often.
local GIVE_UP_SECONDS = 150
local AT_SHORE = 25
-- The ferry sails with this share of the party aboard, or after so long boarding.
local ABOARD_SHARE = 0.8
local BOARD_SECONDS = 90
local BOARD_LEAST = 0.5
local TELL_SECONDS = 12
local MOORED: number = Enums.BotFerryState.Moored :: any

-- "idle", "muster", "board", "sail" or "home".
local phase: string = "idle"
local since = -math.huge
local last_raid = -math.huge
local ferry_id: number? = nil
local here: Shore? = nil
local there: Shore? = nil
local party: { number } = {}
local target_kind = ""
local told = -math.huge

local function shore_of(rows: ShoreRows, index: number): Shore
   local at = rows:mooring(index)
   return {
      id = rows:id(index),
      x = at.x,
      z = at.z,
      landmass = rows:landmass(index),
      water = rows:water(index),
   }
end

type FerryRow = {
   id: number,
   x: number,
   z: number,
   aboard: number,
   capacity: number,
   state: number,
   free: boolean,
}

local function ferry_rows(): { FerryRow }
   local rows = c3.own.objects { class = Enums.BotObjectClass.Ferry }
   local list: { FerryRow } = {}
   for index = 1, rows.count do
      local at = rows:position(index)
      list[#list + 1] = {
         id = rows:id(index),
         x = at.x,
         z = at.z,
         aboard = rows:aboard(index),
         capacity = rows:capacity(index),
         state = rows:ferry(index) :: any,
         free = rows:can_take_orders(index),
      }
   end
   return list
end

local function find_ferry(): FerryRow?
   for _, row in ferry_rows() do
      if row.id == ferry_id then
         return row
      end
   end
   return nil
end

local function finish(why: string)
   if phase ~= "idle" and phase ~= "home" then
      c3.report("searaid", { phase = "ended", why = why, target = target_kind })
   end
   for _, id in party do
      if units.owner(id) == TASK then
         units.release(id)
      end
   end
   table.clear(party)
   if ferry_id then
      landing.reserved[ferry_id] = nil
   end
   ferry_id, here, there = nil, nil, nil
   phase, since = "idle", world.seconds
end

-- The best raid target across the water: peasants, a mine or a building of
-- an enemy on another landmass, the party can take, nearest home first.
local function pick(strength: number): sight.Target?
   local home_land = world.landmass(world.home)
   local best: sight.Target?, most = nil, 0
   for _, target in sight.targets do
      -- What an enemy who is out left behind is no raid's prize.
      if target.landmass == home_land or world.playing[target.owner] == false then
         continue
      end
      if target.kind ~= "peasants" and target.kind ~= "mine" and target.kind ~= "building" then
         continue
      end
      if target.defence * ODDS > strength then
         continue
      end
      local value = target.value * 0.5 ^ (world.distance(world.home, target) / 150)
      if value > most then
         best, most = target, value
      end
   end
   return best
end

-- Why no raid was raised, reported once a reason so often.
local SKIP_SECONDS = 30
local skipped: { [string]: number } = {}
local function skip(why: string, fields: { [string]: any }): boolean
   if world.seconds - (skipped[why] or -math.huge) >= SKIP_SECONDS then
      skipped[why] = world.seconds
      fields.phase, fields.why = "skipped", why
      c3.report("searaid", fields)
   end
   return false
end

local function plan(main: { Entity }): boolean
   local home_land = world.landmass(world.home)
   local free: FerryRow? = nil
   for _, row in ferry_rows() do
      if row.free and row.aboard == 0 and not landing.reserved[row.id] then
         free = row
         break
      end
   end
   if free == nil then
      return skip("no free ferry", {})
   end
   -- The party: loose soldiers, then whole squads, never guns.
   local soldiers: { Entity } = {}
   local squads: { [number]: { Entity } } = {}
   for _, unit in main do
      local fact = world.fact(unit)
      if
         unit.can_receive_orders
         and fact
         and not fact.artillery
         and world.landmass(unit) == home_land
      then
         if unit.squad_id == 0 then
            soldiers[#soldiers + 1] = unit
         else
            local members = squads[unit.squad_id] or {}
            members[#members + 1] = unit
            squads[unit.squad_id] = members
         end
      end
   end
   for _, members in squads do
      if #soldiers >= PARTY then
         break
      end
      for _, unit in members do
         soldiers[#soldiers + 1] = unit
      end
   end
   if #main < LEAST_ARMY or #soldiers < PARTY then
      return skip("army", { army = #main, soldiers = #soldiers })
   end
   local strength = 0
   for index = 1, PARTY do
      strength += intel.force(soldiers[index])
   end
   -- Only what the team has seen exposed: a party landed blind met the
   -- enemy's guard on its beach and fed it.
   local target = pick(strength)
   if target == nil then
      local known, across = 0, 0
      for _, one in sight.targets do
         known += 1
         if one.landmass ~= home_land then
            across += 1
         end
      end
      return skip(
         "no target",
         { strength = math.round(strength), targets = known, across = across }
      )
   end
   -- The shore by the target with the least fire on it among those a
   -- shore of home shares water with: a shore on a lake of the far island
   -- has none.
   local to: Shore?, from: Shore?, cost = nil, nil, math.huge
   local rows = c3.map.shores {
      landmass = target.landmass,
      at = vec.xz(target.x, target.z),
      nearest = true,
      limit = 8,
   }
   for index = 1, rows.count do
      local shore = shore_of(rows, index)
      local weight = world.distance(shore, target)
         + 4 * (rows:land_danger(index) + rows:water_danger(index))
      if weight >= cost then
         continue
      end
      local ours = c3.map.shores {
         landmass = home_land,
         water = shore.water,
         at = vec.xz(shore.x, shore.z),
         nearest = true,
         limit = 1,
      }
      if ours.count > 0 then
         to, from, cost = shore, shore_of(ours, 1), weight
      end
   end
   if to == nil or from == nil then
      local waters: { string } = {}
      for index = 1, rows.count do
         waters[#waters + 1] = tostring(rows:water(index))
      end
      local home_rows = c3.map.shores {
         landmass = home_land,
         at = vec.xz(target.x, target.z),
         nearest = true,
         limit = 4,
      }
      local home_waters: { string } = {}
      for index = 1, home_rows.count do
         home_waters[#home_waters + 1] = tostring(home_rows:water(index))
      end
      return skip("no shore by the target on home's water", {
         waters = table.concat(waters, ","),
         home_waters = table.concat(home_waters, ","),
         land = target.landmass,
         home = home_land,
      })
   end
   if #fleet.holding(from, to) > 0 then
      return skip("warships hold the crossing", {})
   end
   -- The party is the soldiers near the shore it leaves from: called from
   -- across the island they did not come aboard before the ferry left.
   table.sort(soldiers, function(a: Entity, b: Entity): boolean
      return world.distance(a, from) < world.distance(b, from)
   end)
   table.clear(party)
   for _, unit in soldiers do
      if world.distance(unit, from) > MUSTER_REACH then
         break
      end
      if #party >= PARTY and unit.squad_id == 0 then
         continue
      end
      if #party >= PARTY * 1.5 then
         break
      end
      party[#party + 1] = unit.id
   end
   if #party < PARTY * MUSTER_SHARE then
      local near = #party
      table.clear(party)
      return skip(
         "too few by the shore",
         { near = near, from_x = math.round(from.x), from_z = math.round(from.z) }
      )
   end
   local claimed: { number } = {}
   for _, id in party do
      if units.claim(TASK, "war", id) then
         claimed[#claimed + 1] = id
      end
   end
   party = claimed
   if #party == 0 then
      return false
   end
   ferry_id, here, there, target_kind = free.id, from, to, target.kind
   landing.reserved[free.id] = true
   phase, since, told, last_raid = "muster", world.seconds, -math.huge, world.seconds
   c3.report("searaid", {
      phase = "planned",
      target = target.kind,
      x = math.round(target.x),
      z = math.round(target.z),
      party = #party,
      from_x = math.round(from.x),
      from_z = math.round(from.z),
   })
   return true
end

local function near(point: Point, shore: Shore): boolean
   return world.distance(point, shore) <= AT_SHORE
end

-- Runs the raid in hand, or plans the next; main is the main army's members.
function searaid.think(main: { Entity })
   if not strategy.water then
      if phase ~= "idle" then
         finish "no water"
      end
      return
   end
   -- A landing of the main army takes every ferry.
   if landing.here ~= nil and landing.phase ~= "gather" then
      if phase ~= "idle" and phase ~= "sail" then
         finish "the army sails"
      end
      if phase == "idle" then
         return
      end
   end
   local now = world.seconds
   if phase == "idle" then
      if world.minutes < FIRST_MINUTE or now - last_raid < EVERY_SECONDS then
         return
      end
      plan(main)
      return
   end
   local ferry = find_ferry()
   local from, to = here, there
   if ferry == nil or from == nil or to == nil then
      finish "the ferry is lost"
      return
   end
   local current = phase
   local home = current == "home"
   if now - since > GIVE_UP_SECONDS and not home then
      finish("gave up " .. current)
      return
   end
   local tell = now - told >= TELL_SECONDS
   if tell then
      told = now
   end
   if current == "muster" or current == "board" then
      if tell then
         if not (ferry.state == MOORED and near(ferry, from)) and ferry.free then
            c3.command.land { ferry_ids = { ferry.id }, shore = from.id }
         end
         local walking: { number } = {}
         for _, id in party do
            local unit = world.own_by_id(id)
            if unit and unit.can_receive_orders then
               walking[#walking + 1] = id
            end
         end
         if ferry.state == MOORED and near(ferry, from) and #walking > 0 then
            if phase == "muster" then
               phase, since = "board", now
               c3.report("searaid", { phase = "board", party = #party })
            end
            c3.command.board { unit_ids = walking, ferry = ferry.id }
         elseif #walking > 0 then
            c3.command.move { unit_ids = walking, to = vec.xz(from.x, from.z) }
         end
      end
      -- A lone ferry does not sail past enemy warships the team knows on the
      -- crossing: one sank with its party aboard.
      local crossing_held = #fleet.holding(from, to) > 0
      if
         phase == "board"
         and ferry.aboard > 0
         and not crossing_held
         and (
            ferry.aboard >= #party * ABOARD_SHARE
            or now - since > BOARD_SECONDS and ferry.aboard >= #party * BOARD_LEAST
         )
      then
         phase, since = "sail", now
         c3.command.land { ferry_ids = { ferry.id }, shore = to.id }
         c3.report("searaid", { phase = "sail", aboard = ferry.aboard })
      end
      return
   end
   if current == "sail" then
      if ferry.state == MOORED and near(ferry, to) then
         c3.command.unload { ferry = ferry.id }
         searaid.beach, searaid.landed_at = { x = to.x, z = to.z }, now
         c3.report("searaid", {
            phase = "landed",
            aboard = ferry.aboard,
            target = target_kind,
            x = math.round(to.x),
            z = math.round(to.z),
            ids = table.concat(party, ","),
         })
         -- Ashore the party is the landing force's.
         for _, id in party do
            if units.owner(id) == TASK then
               units.release(id)
            end
         end
         table.clear(party)
         phase, since = "home", now
      elseif tell and ferry.free then
         c3.command.land { ferry_ids = { ferry.id }, shore = to.id }
      end
      return
   end
   -- Home: the empty ferry goes back and is the landing's again.
   if ferry.aboard == 0 or now - since > GIVE_UP_SECONDS then
      if tell and ferry.free then
         c3.command.land { ferry_ids = { ferry.id }, shore = from.id }
      end
      if near(ferry, from) or now - since > GIVE_UP_SECONDS then
         finish "home"
      end
   end
end

return searaid
