--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Landings: where water lies between the main army and its enemy, the army
-- gathers at a shore of its own facing the enemy's landmass, boards the
-- ferries, sails to a shore near the enemy town where the least known fire
-- reaches, and unloads. The ferries go back for the rest. Troops ashore on
-- another landmass are the landing force (war/forces), which fights there.
-- The army gathers off the ground where loaded ferries sank and out of
-- the reach of enemy warships seen there, and no wave boards or sails
-- under enemy warships its escort cannot clear: it waits while the fleet
-- gathers and clears them (naval/fleet).
local Enums = require "@lib/enums"
local vec = require "@lib/vec"
local world = require "@pkg/world"
type Point = world.Point
local intel = require "@pkg/war/intel"
local strategy = require "@pkg/war/strategy"
local opening = require "@pkg/opening"
local fleet = require "@pkg/naval/fleet"
local sea = require "@pkg/naval/sea"
local memory = require "@pkg/strategy/memory"
local scars = require "@pkg/war/scars"

export type Shore = sea.Shore
export type Contested = { land: number, x: number, z: number }
export type Phase = "gather" | "board" | "sail"
export type Manifest = {
   ferries: number,
   soldiers: number,
   drowned: number,
   landed: number,
   escort: number,
}

local landing = {
   -- The expedition under way: the shore it leaves from and the one it
   -- lands at, and what it does now.
   here = nil :: Shore?,
   there = nil :: Shore?,
   -- The shores near each end, nearest first: a shore has room for so many
   -- ferries, and a ferry refused at one tries the next.
   froms = {} :: { Shore },
   tos = {} :: { Shore },
   phase = "gather" :: Phase,
   since = 0,
   -- Waves landed.
   landed = 0,
   -- The nearest a loaded ferry came, and when.
   nearest = math.huge,
   neared = 0,
   -- The army's soldiers walking aboard, and the think that counted them.
   walking = 0,
   walked_at = -math.huge,
   -- When a ferry of the wave last unloaded at the far shore.
   unloaded_at = -math.huge,
   -- Ferries a raid by sea holds (war/searaid), by id: the landing leaves them be.
   reserved = {} :: { [number]: boolean },
   -- The slot of the enemy whose shore the crossing makes for, 0 where it
   -- carries men home. The landmass the crossing leaves from, nil for home: a
   -- taken island ships what its garrison does not keep (landing.ship).
   slot = 0,
   from = nil :: number?,
   -- A taken island whose garrison an enemy that landed there outmatches
   -- (war/forces): the next wave makes for it, wherever it was bound.
   contested = nil :: Contested?,
}

local MOORED: number = Enums.BotFerryState.Moored :: any
-- The least main army that sails, the share of it aboard before the
-- ferries cast off or the seconds they wait for it, how near a shore a
-- ferry or the army is at it, and the shores weighed at the far side.
local LEAST = 150
local MUSTER_STAY = 0.8
-- A low start's first wave sails smaller: one ferry's load, before the
-- enemy across the water has an army to meet it with.
local LOW_FIRST_LEAST = 100
-- How long before peace ends the first wave gathers and boards, so that it
-- casts off as peace ends.
local PEACE_LEAD = 120
local ABOARD_SHARE = 0.85
local BOARD_SECONDS = 90
local AT_SHORE = 25
local SHORES_WEIGHED = 48
local FORM_CLEARANCE = 90
-- The shores tried at each end, and how far from its first they may lie.
local SHORES_TRIED = 6
local SHORES_SPREAD = 70
-- How long the loaded ferries may come no nearer before the wave is
-- given up, and by how much nearer counts.
local STUCK_SECONDS = 75
local NEARER = 8
-- A wave that holds its shore so long after it unloaded landed; one with
-- nobody left ashore after so long was beaten there. A shore where waves
-- failed costs this much more a whole penalty.
local WAVE_HELD = 120
local WAVE_BEATEN = 15
local FAILED_SHORE = 200
-- A wave that loses this share of the men it boarded before they land,
-- and at least so many, was lost at sea, whatever lands.
local LOST_SHARE = 0.5
local LOST_LEAST = 10
-- The home shores weighed for the muster, and how much further from the
-- far shore than the nearest of them one may lie; what a muster costs for
-- each unit of scars at its moorings, and in reach of enemy warships seen
-- there lately; and how often a muster under them is weighed again.
local MUSTERS_WEIGHED = 8
local MUSTER_DETOUR = 120
local SCARRED_COST = 20
local THREATENED_COST = 400
local REMUSTER_SECONDS = 30
-- The fewest men of a taken island the ferries come for: one ferry's load.
local PARTY_LEAST = 30
landing.PARTY_LEAST = PARTY_LEAST
-- How long a party waits for the ferries to take it.
local PARTY_WAIT = 240
-- A wave held on its shore by the sea is told once a while.
local WAIT_REPORT_SECONDS = 30
-- The army that sails, and the wave under way as an operation (strategy/memory).
local sailing_plan: memory.Plan? = nil
local wave: number? = nil
local wave_sailed = math.huge
local passengers: { number } = {}
local transported_at = -math.huge
-- The men of the wave: boarded at the home shore, and drowned with a ferry
-- sunk under them; each ferry's men and place at the last think; the
-- escort that sailed with the wave.
local boarded, drowned = 0, 0
-- The wave was judged lost at sea; the ferries still at sea with it sail
-- on, and the next wave weighs its shores again once none does.
local lost = false
local carried: { [number]: { men: number, x: number, z: number } } = {}
local wave_escort = 0
local mustered_at = -math.huge
local wait_reported = -math.huge
-- A beachhead survives the home army recalling.  It is held and judged by
-- its own force until the hold window expires, so a recall cannot erase an
-- otherwise successful landing operation.
local beachhead: Shore? = nil
local beachhead_until = -math.huge
local BEACHHEAD_HOLD = 240

local unload_told: { [number]: number } = {}

-- Where the men of a taken island stand, for their walk to its shore, and
-- when their trip was planned.
local origin: Point = { x = 0, z = 0 }
local party_since = -math.huge

-- When each ferry was last told to sail where, by its id: the shore list,
-- the place in it, the command's number and when.
local told: { [number]: { to: { Shore }, index: number, number: number, at: number } } = {}
local TELL_SECONDS = 30

type FerryRow = {
   id: number,
   x: number,
   z: number,
   aboard: number,
   capacity: number,
   state: number,
   free: boolean,
}

local function ferries(): { FerryRow }
   for id in told do
      if not world.by_id[id] then
         told[id] = nil
      end
   end
   local rows = c3.own.objects { class = Enums.BotObjectClass.Ferry }
   local list: { FerryRow } = {}
   for index = 1, rows.count do
      if landing.reserved[rows:id(index)] then
         continue
      end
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

-- Sends a ferry to the first shore of a list with room for it.
local function sail(ferry: FerryRow, shores: { Shore })
   if #shores == 0 then
      return
   end
   local was = told[ferry.id]
   local index = 1
   if was and was.to == shores then
      if world.refused(was.number) then
         index = was.index % #shores + 1
      elseif world.seconds - was.at < TELL_SECONDS then
         return
      else
         index = was.index
      end
   end
   local number = c3.command.land { ferry_ids = { ferry.id }, shore = shores[index].id }
   told[ferry.id] = { to = shores, index = index, number = number, at = world.seconds }
end

local function near_any(point: Point, shores: { Shore }, reach: number): boolean
   for _, shore in shores do
      if world.distance(point, shore.mooring) <= reach then
         return true
      end
   end
   return false
end

local function around(first: Shore, landmass: number): { Shore }
   local rows = c3.map.shores {
      landmass = landmass,
      water = first.water,
      at = vec.xz(first.x, first.z),
      radius = SHORES_SPREAD,
      nearest = true,
      limit = SHORES_TRIED,
   }
   local list: { Shore } = { first }
   for index = 1, rows.count do
      if rows:id(index) ~= first.id then
         list[#list + 1] = sea.shore(rows, index)
      end
   end
   return list
end

-- The enemy starts across the water, while they play, nearest a point
-- first.
local function across(from: Point): { sea.Across }
   local list: { sea.Across } = {}
   for _, enemy in sea.across do
      list[#list + 1] = enemy
   end
   table.sort(list, function(a: sea.Across, b: sea.Across): boolean
      return world.distance(from, a.start) < world.distance(from, b.start)
   end)
   return list
end

-- The shore the army boards at for a far shore: on the landmass it leaves
-- from, near the far shore over the water, reachable by land from where
-- the army stands, off the ground where loaded ferries sank and out of
-- the reach of enemy warships seen lately.
local function muster_shore(there: Shore, land: number?, walk: Point?): Shore?
   local home_land = land or world.landmass(world.home)
   local walk_from = walk or world.home
   local rows = c3.map.shores {
      landmass = home_land,
      water = there.water,
      at = vec.xz(there.x, there.z),
      nearest = true,
      limit = MUSTERS_WEIGHED,
   }
   if rows.count == 0 then
      return nil
   end
   local best: Shore?, least, nearest = nil, math.huge, math.huge
   for index = 1, rows.count do
      local shore = sea.shore(rows, index)
      local far = world.distance(shore.mooring, there.mooring)
      nearest = math.min(nearest, far)
      if far > nearest + MUSTER_DETOUR then
         continue
      end
      if sea.route(walk_from, shore, Enums.ObjectMedium.Land) == nil then
         continue
      end
      local cost = far
         + scars.at(shore.mooring) * SCARRED_COST
         + (if fleet.near(shore.mooring) > 0 then THREATENED_COST else 0)
      if cost < least then
         best, least = shore, cost
      end
   end
   -- With none reached by land the nearest stands, as the army may yet.
   return best or sea.shore(rows, 1)
end

local unreachable_reported = false

-- The shore to land at by the enemy across the water nearest a point
-- that has a shore on the water body, the sea's by default, and that
-- enemy's slot.
local function far_shore(from: Point, water: number?): (Shore?, number)
   local on = water or sea.water
   -- Help for a taken island: the shore of it nearest the enemy there,
   -- carrying no enemy's slot, as a trip home does not.
   local contested = landing.contested
   if contested then
      local rows = c3.map.shores {
         landmass = contested.land,
         water = on,
         at = vec.xz(contested.x, contested.z),
         nearest = true,
         limit = 1,
      }
      if rows.count > 0 then
         return sea.shore(rows, 1), 0
      end
   end
   local enemy: Point?, slot, rows: ShoreRows? = nil, 0, nil
   for _, each in across(from) do
      local found = c3.map.shores {
         landmass = world.landmass(each.start),
         water = on,
         at = vec.xz(each.start.x, each.start.z),
         nearest = true,
         limit = SHORES_WEIGHED,
      }
      if found.count > 0 then
         enemy, slot, rows = each.start, each.slot, found
         break
      end
   end
   if enemy == nil or rows == nil then
      return nil, 0
   end
   local there: Shore?, best = nil, math.huge
   for index = 1, rows.count do
      local shore = sea.shore(rows, index)
      -- The first ranks disembark a few at a time. Leave room to form
      -- outside the garrison even when the town itself is under fog.
      local penalty, skip = memory.penalty(shore, "landing", sailing_plan)
      if skip then
         memory.skip("landing", "landing", "shore", shore, sailing_plan, penalty, skip)
         continue
      end
      local distance = world.distance(shore, enemy)
      local exposed = math.max(0, FORM_CLEARANCE - distance)
      local cost = distance
         + 3 * exposed
         + world.distance(world.home, shore) * 0.35
         + 4 * (rows:land_danger(index) + rows:water_danger(index))
         + intel.near(shore, 55) / 10
         + penalty * FAILED_SHORE
      if cost < best then
         there, best = shore, cost
      end
   end
   return there, slot
end

local function plan(): boolean
   local there, slot = far_shore(world.home)
   if there == nil then
      return false
   end
   local home_land = world.landmass(world.home)
   local here = muster_shore(there)
   if here == nil then
      -- No shore of home on the water by the enemy's: no ferry can cross.
      if not unreachable_reported then
         unreachable_reported = true
         c3.report(
            "landing",
            { phase = "no home shore", water = there.water, x = there.x, z = there.z }
         )
      end
      return false
   end
   landing.here, landing.there = here, there
   landing.slot, landing.from = slot, nil
   mustered_at = world.seconds
   fleet.crossing = { from = here.mooring, to = there.mooring }
   landing.froms, landing.tos = around(here, home_land), around(there, there.landmass)
   landing.phase, landing.since = "gather", world.seconds
   c3.report(
      "landing",
      { phase = "planned", x = there.x, z = there.z, from_x = here.x, from_z = here.z }
   )
   return true
end

-- Counts the wave's men by each ferry's: men who came aboard boarded, men
-- put back ashore at home did not, and the men of a ferry that sank
-- drowned, its place scarred.
local function count_men(list: { FerryRow })
   local present: { [number]: boolean } = {}
   for _, ferry in list do
      present[ferry.id] = true
      local was = carried[ferry.id]
      local before = if was then was.men else 0
      if ferry.aboard > before then
         boarded += ferry.aboard - before
      elseif ferry.aboard < before and near_any(ferry, landing.froms, AT_SHORE) then
         boarded = math.max(0, boarded - (before - ferry.aboard))
         unload_told[ferry.id] = nil
      elseif
         ferry.aboard < before
         and unload_told[ferry.id] ~= nil
         and near_any(ferry, landing.tos, AT_SHORE)
      then
         -- The manifest is delivered only after the ferry's reported load
         -- changes following an unload command.  A command request is not a
         -- landing outcome, and a sunk ferry remains a loss until then.
         unload_told[ferry.id] = nil
         if landing.unloaded_at < wave_sailed then
            landing.landed += 1
         end
         landing.unloaded_at = world.seconds
         c3.report("landing", {
            phase = "landed",
            x = landing.there and landing.there.x or ferry.x,
            z = landing.there and landing.there.z or ferry.z,
            aboard = before - ferry.aboard,
            wave = landing.landed,
            ferry = ferry.id,
         })
      end
      carried[ferry.id] = { men = ferry.aboard, x = ferry.x, z = ferry.z }
   end
   for id, was in carried do
      if present[id] then
         continue
      end
      carried[id] = nil
      if world.by_id[id] == nil and was.men > 0 then
         drowned += was.men
         scars.sunk(was)
      end
      unload_told[id] = nil
   end
end

-- Passenger identity, not the army still standing on the home shore,
-- determines what can be lost at sea or credited with holding the beach.
local function payload(list: { FerryRow }, aboard: number): memory.Plan
   local loaded: { [number]: boolean } = {}
   for _, ferry in list do
      if ferry.aboard > 0 then
         loaded[ferry.id] = true
      end
   end
   table.clear(passengers)
   local guns, strength = 0, 0
   for _, unit in world.own do
      if unit.inside and loaded[unit.inside] then
         table.insert(passengers, unit.id)
         local fact = world.fact(unit)
         if fact and fact.artillery then
            guns += 1
         end
         strength += intel.force(unit)
      end
   end
   return { soldiers = aboard - guns, guns = guns, strength = strength }
end

-- The wave lost at sea: its operation fails, or one is logged failed
-- where it drowned before it sailed, the failure memory's sea rule is told,
-- and the next wave weighs its shores and its muster again.
local function lost_at_sea(there: Shore)
   local _, enemy = fleet.holding((landing.here or there).mooring, there.mooring)
   local escort = if wave then wave_escort else fleet.power
   c3.report("landing", {
      phase = "lost at sea",
      boarded = boarded,
      drowned = drowned,
      x = there.x,
      z = there.z,
      escort = math.round(escort),
      enemy = math.round(enemy),
   })
   if wave then
      memory.close(wave, "failure", "lost at sea")
   else
      memory.note({
         job = "landing-wave",
         key = "shore:" .. there.id,
         family = "landing",
         kind = "shore",
         x = there.x,
         z = there.z,
         plan = sailing_plan or { soldiers = boarded, guns = 0, strength = 0 },
         judge = "owner",
      }, "failure", "lost at sea")
   end
   memory.lost_at_sea(escort, enemy)
   wave = nil
   lost = true
   beachhead, beachhead_until = nil, -math.huge
end

-- Whether the sea lets a wave board or sail: the failure memory's rule
-- after a wave lost at sea, and no enemy warships seen lately by the
-- crossing that the fleet cannot clear. Tells why not, once a while.
local function sea_open(here: Shore, there: Shore): boolean
   local _, enemy = fleet.holding(here.mooring, there.mooring)
   local penalty, why, needed = memory.sea(fleet.power, enemy)
   fleet.needed = needed
   if why then
      memory.skip("landing", "landing", "sea", there, sailing_plan, penalty, why)
      return false
   end
   if fleet.blocked(here.mooring, there.mooring) then
      if world.seconds - wait_reported >= WAIT_REPORT_SECONDS then
         wait_reported = world.seconds
         c3.report("landing", {
            phase = "wait",
            why = "warships by the crossing",
            enemy = math.round(enemy),
            escort = math.round(fleet.power),
            x = here.x,
            z = here.z,
         })
      end
      return false
   end
   return true
end

-- Whether men are aboard a ferry of the crossing.
local function aboard_any(): boolean
   for _, row in carried do
      if row.men > 0 then
         return true
      end
   end
   return false
end

-- Whether the enemy whose shore the crossing makes for is out: that enemy
-- lost, or the sea no longer leads there.
local function enemy_out(): boolean
   return landing.there ~= nil and landing.slot ~= 0 and sea.across[landing.slot] == nil
end

-- The crossing is given up for a new plan: the wave judged so far is
-- closed, as the shore it took is nobody's to hold now.
local function release(why: string)
   if wave then
      memory.close(wave, "unknown", why)
      wave = nil
   end
   local there = landing.there
   if there then
      c3.report("landing", { phase = "released", why = why, x = there.x, z = there.z })
   end
   landing.here, landing.there, landing.slot, landing.from = nil, nil, 0, nil
   landing.froms, landing.tos = {}, {}
   -- An unload asked for at a shore given up is no request of the next wave.
   table.clear(unload_told)
   landing.phase, landing.since = "gather", world.seconds
   fleet.crossing, fleet.escort = nil, nil
   beachhead, beachhead_until = nil, -math.huge
end

-- A wave at sea for an enemy who went out makes for the next enemy across
-- the water its ferries sail, or for the shore it left when there is none.
local function sail_on(list: { FerryRow })
   local here = landing.here :: Shore
   local x, z, loaded = 0, 0, 0
   for _, ferry in list do
      if ferry.aboard > 0 then
         x, z, loaded = x + ferry.x, z + ferry.z, loaded + 1
      end
   end
   local from = if loaded > 0 then { x = x / loaded, z = z / loaded } else here.mooring
   local next_shore, slot = far_shore(from, here.water)
   if wave then
      memory.close(wave, "unknown", "enemy out")
      wave = nil
   end
   local there: Shore = next_shore or here
   if next_shore == nil then
      slot = 0
      table.clear(unload_told)
   end
   landing.there, landing.slot = there, slot
   landing.tos = if slot == 0 then landing.froms else around(there, there.landmass)
   landing.nearest, landing.neared = math.huge, world.seconds
   fleet.crossing = { from = here.mooring, to = there.mooring }
   c3.report("landing", { phase = "sail on", enemy = slot, x = there.x, z = there.z })
end

-- A wave still at its shore for an enemy who went out boards on for the
-- next enemy across the water from it; with none, the men aboard go back
-- ashore and the crossing is given up, so they are the army's again.
local function board_on()
   local here = landing.here :: Shore
   local next_shore, slot = far_shore(here.mooring, here.water)
   if next_shore and aboard_any() then
      if wave then
         memory.close(wave, "unknown", "enemy out")
         wave = nil
      end
      landing.there, landing.slot = next_shore, slot
      landing.tos = around(next_shore, next_shore.landmass)
      fleet.crossing = { from = here.mooring, to = next_shore.mooring }
      c3.report("landing", { phase = "board on", enemy = slot, x = next_shore.x, z = next_shore.z })
      return
   end
   for _, ferry in ferries() do
      if ferry.aboard > 0 and ferry.state == MOORED then
         c3.command.unload { ferry = ferry.id }
      end
   end
   release "enemy out"
end

-- Whether the main army is sent to the shore: an expedition is planned
-- and has ferries. Returns where it gathers. brought: what the army brings.
function landing.muster(main_count: number, brought: memory.Plan): Point?
   sailing_plan = brought
   if landing.phase ~= "sail" and enemy_out() then
      board_on()
   end
   -- The ferries carry a taken island's men: the army waits for them.
   if landing.from ~= nil then
      return nil
   end
   -- A crossing not yet boarded turns to a taken island that needs help,
   -- and one for such help is given up once it needs none.
   local idle = landing.here ~= nil
      and landing.phase == "gather"
      and wave == nil
      and not aboard_any()
   if idle and (landing.contested ~= nil) ~= (landing.slot == 0) then
      release(if landing.contested then "island contested" else "island quiet")
   end
   if beachhead and world.seconds >= beachhead_until then
      beachhead, beachhead_until = nil, -math.huge
   end
   local holding_beachhead = beachhead ~= nil and world.seconds < beachhead_until
   -- A wave under way finishes whatever the stance; a new one waits for a
   -- stance that sends the army out, or for the plan's timed push.
   local under_way = landing.here ~= nil and landing.phase ~= "gather"
   local readying = strategy.stance == "prepare"
      and landing.landed == 0
      and world.seconds >= strategy.peace_end - PEACE_LEAD
   if
      not under_way
      and landing.contested == nil
      and (
         not strategy.water
         or (strategy.stance == "prepare" and not readying)
         or (strategy.stance == "build" and not strategy.pushing and not holding_beachhead)
      )
   then
      if not holding_beachhead and wave == nil then
         landing.here, landing.there, landing.slot, landing.from = nil, nil, 0, nil
         fleet.crossing, fleet.escort = nil, nil
      end
      fleet.needed = 0
      return nil
   end
   local least = if opening.low and landing.landed == 0 then LOW_FIRST_LEAST else LEAST
   -- A muster already called keeps gathering while the army is a share
   -- short of the least that called it: men lost to a raid or the guard
   -- called it off and on again.
   if landing.here ~= nil then
      least *= MUSTER_STAY
   end
   if main_count < least and landing.phase == "gather" then
      return nil
   end
   if landing.here == nil and not plan() then
      return nil
   end
   local here = landing.here
   return if here then { x = here.x, z = here.z } else nil
end

-- Whether soldiers of the army walked aboard at the home shore as this
-- think boarded them: a think that did not board them (a threat took the
-- army, the ferries are gone) leaves the army to its force.
function landing.boarding(): boolean
   return landing.walked_at == world.seconds and landing.phase == "board" and landing.walking > 0
end

-- Whether the ferries could ship a taken island's men now: they have a
-- crossing of that island's, or none of the army's is aboard or at sea.
function landing.free_for(land: number): boolean
   if landing.from ~= nil then
      return landing.from == land
   end
   if landing.here ~= nil and (landing.phase ~= "gather" or wave ~= nil or aboard_any()) then
      return false
   end
   return #ferries() > 0
end

-- Ships the men a taken island's garrison does not keep (war/forces): to
-- the next enemy across the water from it, or home when the sea leads to
-- none. They take the ferries when no wave of the army is aboard or at
-- sea, and the army waits for the ferries meanwhile. land: the island's
-- landmass; at: a point of it the men walk to its shore from. Returns the
-- shore they board at, nil while they do not.
function landing.ship(party: { world.Entity }, land: number, at: Point): Point?
   if landing.from ~= nil and landing.from ~= land then
      return nil
   end
   if landing.from == nil and landing.here ~= nil then
      local busy = landing.phase ~= "gather" or wave ~= nil or aboard_any()
      if busy or #party < PARTY_LEAST then
         return nil
      end
      release "taken island ships"
   end
   if landing.here == nil then
      if #party < PARTY_LEAST then
         return nil
      end
      local there, slot = far_shore(at)
      local here: Shore?
      if there then
         here = muster_shore(there, land, at)
      else
         -- Home: the island's shore nearest home, and the home shore
         -- nearest that.
         local rows = c3.map.shores {
            landmass = land,
            water = sea.water,
            at = vec.xz(world.home.x, world.home.z),
            nearest = true,
            limit = 1,
         }
         if rows.count > 0 then
            here = sea.shore(rows, 1)
            there = muster_shore(here :: Shore, world.landmass(world.home), world.home)
         end
         slot = 0
      end
      if here == nil or there == nil then
         return nil
      end
      origin = { x = at.x, z = at.z }
      party_since = world.seconds
      landing.here, landing.there, landing.slot, landing.from = here, there, slot, land
      landing.froms, landing.tos = around(here, land), around(there, there.landmass)
      landing.phase, landing.since = "gather", world.seconds
      mustered_at = world.seconds
      fleet.crossing = { from = here.mooring, to = there.mooring }
      c3.report("landing", {
         phase = "ship",
         enemy = slot,
         men = #party,
         x = there.x,
         z = there.z,
         from_x = here.x,
         from_z = here.z,
      })
   end
   if #party == 0 and landing.phase ~= "sail" and not aboard_any() then
      release "nobody to ship"
      return nil
   end
   -- A party the ferries do not take within so long goes back to its
   -- island's garrison, its men put ashore, and the next island ships.
   if landing.phase ~= "sail" and world.seconds - party_since > PARTY_WAIT then
      for _, ferry in ferries() do
         if ferry.aboard > 0 and ferry.state == MOORED then
            c3.command.unload { ferry = ferry.id }
         end
      end
      release "party waited"
      return nil
   end
   local here = landing.here :: Shore
   local far: { [world.Entity]: number } = {}
   for _, unit in party do
      far[unit] = world.distance(unit, here)
   end
   local sorted = table.clone(party)
   table.sort(sorted, function(a: world.Entity, b: world.Entity): boolean
      return far[a] < far[b]
   end)
   landing.think(sorted)
   return { x = here.x, z = here.z }
end

-- Moves the ferries and boards the army; ids are the main army's units on
-- the home landmass, nearest the shore first as war/forces lists them.
function landing.think(army: { world.Entity })
   transported_at = world.seconds
   landing.walking = 0
   local here, there = landing.here, landing.there
   if here == nil or there == nil then
      return
   end
   if #landing.froms == 0 then
      landing.froms, landing.tos = around(here, here.landmass), around(there, there.landmass)
      fleet.crossing = { from = here.mooring, to = there.mooring }
   end
   local list = ferries()
   count_men(list)
   if not lost and drowned >= LOST_LEAST and drowned >= boarded * LOST_SHARE then
      lost_at_sea(there)
   end
   if #list == 0 then
      fleet.escort = nil
      if wave and landing.unloaded_at < wave_sailed then
         lost_at_sea(there)
      end
   end
   local at_sea = false
   for _, ferry in list do
      if ferry.aboard > 0 then
         at_sea = true
      end
   end
   if lost and (landing.phase ~= "sail" or not at_sea) then
      lost = false
      fleet.escort = nil
      boarded, drowned = 0, 0
      -- A ferry of the old wave that disappears later is not a new wave's
      -- loss. Its count ended with this reset too.
      table.clear(carried)
      landing.here, landing.there, landing.slot, landing.from = nil, nil, 0, nil
      landing.phase, landing.since = "gather", world.seconds
      return
   end
   if #list == 0 then
      return
   end
   local now = world.seconds
   local aboard, room, moored, closest = 0, 0, 0, math.huge
   for _, ferry in list do
      if ferry.aboard > 0 then
         closest = math.min(closest, world.distance(ferry, there.mooring))
      end
      aboard += ferry.aboard
      room += ferry.capacity
      if ferry.state == MOORED then
         moored += 1
      end
   end
   -- Enemy warships come to the moorings of a muster no one boarded yet:
   -- the army gathers at another.
   if
      landing.phase ~= "sail"
      and aboard == 0
      and now - mustered_at >= REMUSTER_SECONDS
      and fleet.near(here.mooring) > 0
   then
      mustered_at = now
      local other = muster_shore(there, landing.from, if landing.from then origin else nil)
      if other and other.id ~= here.id then
         c3.report(
            "landing",
            { phase = "muster moved", x = other.x, z = other.z, from_x = here.x, from_z = here.z }
         )
         here = other
         landing.here, landing.froms = other, around(other, other.landmass)
         fleet.crossing = { from = other.mooring, to = there.mooring }
         landing.phase, landing.since = "gather", now
      end
   end
   local froms, tos = landing.froms, landing.tos
   if math.floor(now / 30) ~= math.floor((now - world.turn_seconds) / 30) then
      c3.report("landing-state", {
         phase = landing.phase,
         ferries = #list,
         moored = moored,
         aboard = aboard,
         room = room,
         closest = math.round(math.min(closest, 9999)),
         army = #army,
      })
   end

   if landing.phase == "sail" then
      if enemy_out() then
         sail_on(list)
         there, tos = landing.there :: Shore, landing.tos
      end
      local sailing = false
      -- The fleet sails beside the loaded ferries (naval/fleet).
      local x, z, loaded = 0, 0, 0
      for _, ferry in list do
         if ferry.aboard == 0 then
            if ferry.free then
               sail(ferry, froms)
            end
            continue
         end
         sailing = true
         x, z, loaded = x + ferry.x, z + ferry.z, loaded + 1
         local arrived = ferry.state == MOORED and near_any(ferry, tos, AT_SHORE)
         if arrived then
            local request = unload_told[ferry.id]
            if request == nil or world.refused(request) then
               local number = c3.command.unload { ferry = ferry.id }
               unload_told[ferry.id] = number
               c3.report("landing", {
                  phase = "unload-requested",
                  x = there.x,
                  z = there.z,
                  aboard = ferry.aboard,
                  ferry = ferry.id,
               })
            end
         elseif ferry.free then
            sail(ferry, tos)
         end
      end
      fleet.escort = if loaded > 0 then { x = x / loaded, z = z / loaded } else nil
      if closest < landing.nearest - NEARER then
         landing.nearest, landing.neared = closest, now
      end
      -- A moored ferry makes progress by disembarking passengers. It
      -- cannot improve the convoy's closest approach while it unloads.
      if not sailing or now - math.max(landing.neared, landing.unloaded_at) > STUCK_SECONDS then
         fleet.escort = nil
         if sailing then
            c3.report(
               "landing",
               { phase = "stuck", closest = math.round(closest), aboard = aboard }
            )
         end
         if wave and landing.unloaded_at < landing.since then
            memory.close(wave, "failure", "stuck at sea")
            wave = nil
            -- The next wave weighs the shores again, this one's failure with them.
            landing.here, landing.there, landing.slot, landing.from = nil, nil, 0, nil
         end
         landing.phase, landing.since = "gather", now
         -- A trip of a taken island's men, or one carrying men home, is
         -- one wave: the crossing is free for the army after it.
         if landing.here and (landing.from ~= nil or landing.slot == 0) then
            release "carried"
         end
      end
      return
   end

   -- Gather and board at the home shore. A ferry that stands by it without
   -- having moored there (built at a yard beside it) is sent to it too: the
   -- army boards only a moored ferry.
   for _, ferry in list do
      if
         ferry.free
         and ferry.aboard < ferry.capacity
         and (ferry.state ~= MOORED or not near_any(ferry, froms, AT_SHORE))
      then
         sail(ferry, froms)
      end
   end
   -- Soldiers aboard take no orders; those walking aboard have theirs.
   local near, ashore, walking = 0, 0, 0
   for _, unit in army do
      if not unit.can_receive_orders then
         continue
      end
      ashore += 1
      if unit.order and unit.order.kind == Enums.UnitOrderKind.Board then
         walking += 1
      end
      if world.distance(unit, here) <= AT_SHORE * 2 then
         near += 1
      end
   end
   landing.walking, landing.walked_at = walking, now
   if near > 0 and landing.phase == "gather" then
      -- The next wave must not settle the outcome of an earlier wave.
      if wave then
         return
      end
      boarded, drowned = 0, 0
      table.clear(carried)
      landing.phase, landing.since = "board", now
      c3.report("landing", { phase = "board", soldiers = #army, room = room })
   end
   if landing.phase ~= "board" then
      return
   end
   -- The ferries may take longer to reach the muster than to fill.
   -- Give the first passengers their boarding window even after a long
   -- approach, or a fleet sails as soon as the minimum party steps aboard.
   if aboard == 0 then
      landing.since = now
   end
   if not sea_open(here, there) then
      -- Men aboard at moorings the enemy warships reach go back ashore.
      if fleet.near(here.mooring) > 0 then
         for _, ferry in list do
            if ferry.aboard > 0 and ferry.state == MOORED and near_any(ferry, froms, AT_SHORE) then
               c3.command.unload { ferry = ferry.id }
            end
         end
      end
      return
   end
   local index = 1
   for _, ferry in list do
      local left = ferry.capacity - ferry.aboard
      if ferry.state ~= MOORED or not near_any(ferry, froms, AT_SHORE) or left <= 0 then
         continue
      end
      local ids: { number } = {}
      while left > 0 and index <= #army do
         local unit = army[index]
         index += 1
         if
            not unit.can_receive_orders
            or unit.order and unit.order.kind == Enums.UnitOrderKind.Board
         then
            continue
         end
         ids[#ids + 1] = unit.id
         left -= 1
      end
      if #ids > 0 then
         c3.command.board { unit_ids = ids, ferry = ferry.id }
         landing.walking += #ids
      end
   end
   local full = aboard >= room - 1
   -- Loaded ferries do not sail into enemy warships the fleet cannot clear
   -- off the crossing (sea_open, above): they wait on their shore while it
   -- tries.
   -- A taken island's men sail as few as they are.
   local minimum = if landing.from then 1 else math.min(room, 30)
   if
      aboard >= minimum
      and aboard > 0
      and now >= strategy.peace_end
      and (
         full
         or aboard >= (ashore + aboard) * ABOARD_SHARE
         or now - landing.since > BOARD_SECONDS
      )
   then
      landing.phase, landing.since = "sail", now
      landing.nearest, landing.neared = math.huge, now
      c3.report("landing", { phase = "sail", aboard = aboard, x = there.x, z = there.z })
      local plan = payload(list, aboard)
      wave = memory.open {
         job = "landing-wave",
         key = "shore:" .. there.id,
         family = "landing",
         kind = "shore",
         x = there.x,
         z = there.z,
         plan = plan,
         judge = "owner",
      }
      wave_sailed = now
      wave_escort = fleet.escort_power(here.mooring)
      for _, ferry in list do
         if ferry.aboard > 0 then
            sail(ferry, tos)
         end
      end
      local manifest_ferries = 0
      for _, ferry in list do
         if ferry.aboard > 0 then
            manifest_ferries += 1
         end
      end
      c3.report("landing", {
         phase = "manifest",
         op = wave or 0,
         ferries = manifest_ferries,
         soldiers = plan.soldiers,
         guns = plan.guns,
         identified = #passengers,
         escort = math.round(wave_escort),
         drowned = drowned,
         shore = there.id,
      })
   end
end

-- Once ferries have passengers, a recall of the main army cannot
-- suspend transport. A recalled army contributes no new boarding orders.
function landing.service()
   if landing.phase ~= "gather" and transported_at ~= world.seconds then
      landing.think {}
   end
end

function landing.judge()
   local id, there = wave, landing.there
   if not id or not there or landing.unloaded_at < wave_sailed or landing.phase == "sail" then
      return
   end
   local since = world.seconds - landing.unloaded_at
   if since < WAVE_BEATEN then
      return
   end
   local survived = 0
   for _, unit_id in passengers do
      local unit = world.by_id[unit_id]
      if unit and unit.can_receive_orders and world.landmass(unit) == there.landmass then
         survived += 1
      end
   end
   if survived > 0 and since < WAVE_HELD then
      return
   end
   if #passengers == 0 then
      memory.close(id, "unknown", "unidentified passengers")
   elseif survived == 0 then
      memory.close(id, "failure", "beaten on the shore")
      beachhead, beachhead_until = nil, -math.huge
      landing.here, landing.there, landing.slot, landing.from = nil, nil, 0, nil
   else
      local held = survived >= math.ceil(#passengers * 0.25)
      memory.close(
         id,
         if held then "success" else "partial",
         if held then "held the shore" else "survivors ashore"
      )
      if held then
         beachhead, beachhead_until = there, world.seconds + BEACHHEAD_HOLD
      end
   end
   c3.report(
      "landing",
      { phase = "judged", op = id, passengers = #passengers, survived = survived, seconds = since }
   )
   wave = nil
end

type Load = { ferry: number, men: number, x: number, z: number, unload: number? }
export type Saved = {
   here: Shore?,
   there: Shore?,
   phase: Phase,
   since: number,
   sailed: number?,
   wave: number?,
   passengers: { number },
   loads: { Load },
   boarded: number,
   drowned: number,
   escort: number,
   landed: number,
   unloaded: number?,
   beach: Shore?,
   held_until: number?,
   lost: boolean,
   nearest: number?,
   neared: number,
   slot: number?,
   from: number?,
   origin: Point?,
}

function landing.save(): Saved
   local loads: { Load } = {}
   for id, row in carried do
      table.insert(
         loads,
         { ferry = id, men = row.men, x = row.x, z = row.z, unload = unload_told[id] }
      )
   end
   return {
      here = landing.here,
      there = landing.there,
      phase = landing.phase,
      since = landing.since,
      sailed = if wave then wave_sailed else nil,
      wave = wave,
      passengers = passengers,
      loads = loads,
      boarded = boarded,
      drowned = drowned,
      escort = wave_escort,
      landed = landing.landed,
      unloaded = if landing.unloaded_at >= 0 then landing.unloaded_at else nil,
      beach = beachhead,
      held_until = if beachhead then beachhead_until else nil,
      lost = lost,
      nearest = if landing.nearest < math.huge then landing.nearest else nil,
      neared = landing.neared,
      slot = landing.slot,
      from = landing.from,
      origin = origin,
   }
end

function landing.load(saved: Saved)
   landing.here, landing.there, landing.phase, landing.since =
      saved.here, saved.there, saved.phase, saved.since
   wave, wave_sailed, passengers = saved.wave, saved.sailed or math.huge, saved.passengers
   boarded, drowned, wave_escort, lost = saved.boarded, saved.drowned, saved.escort, saved.lost
   landing.landed, landing.unloaded_at = saved.landed, saved.unloaded or -math.huge
   beachhead, beachhead_until = saved.beach, saved.held_until or -math.huge
   landing.nearest, landing.neared = saved.nearest or math.huge, saved.neared
   landing.slot, landing.from = saved.slot or 0, saved.from
   origin = saved.origin or origin
   for _, row in saved.loads do
      carried[row.ferry] = { men = row.men, x = row.x, z = row.z }
      if row.unload then
         unload_told[row.ferry] = row.unload
      end
   end
end

-- The current transport account is intentionally observable by the parent
-- war loop and tests.  A ferry counts as landed after its load actually
-- leaves the manifest, while the escort is the fleet power recorded when
-- that wave sailed.
function landing.manifest(): Manifest
   local ferries = 0
   for _, row in carried do
      if row.men > 0 then
         ferries += 1
      end
   end
   return {
      ferries = ferries,
      soldiers = boarded,
      drowned = drowned,
      landed = landing.landed,
      escort = wave_escort,
   }
end

return landing
