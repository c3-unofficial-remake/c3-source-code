--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The fleet: the warships as one body.
--   station  ride by the home port
--   retreat  fall back to the port from a fight it is losing
--   defend   meet enemy warships off the home coast and by the own ferries
--   mass     gather out of their reach while the enemy warships that hold
--            the home waters or a landing's crossing outweigh the fleet
--   clear    sink the enemy warships on a landing's crossing before the
--            ferries sail (war/landing.luau)
--   escort   sail with the loaded ferries of a landing
--   cover    fire on the enemy that comes at the troops a landing put ashore
--   strike   sink what the team knows on the sea and shell what stands by
--            it: ships, fishing boats, ferries, coastal buildings and men
--   patrol   sail the enemy's coast to find those
-- The fleet weighs itself against what the team knows: the enemy's ships
-- by their hit points and fire, and the fire of the buildings by a target,
-- so it does not sail under a coast's guns for a fishing boat. A ship worn
-- down goes home on its own.
local Enums = require "@lib/enums"
local vec = require "@lib/vec"
local Class = Enums.BotObjectClass
local world = require "@pkg/world"
type Point = world.Point
local intel = require "@pkg/war/intel"
local sea = require "@pkg/naval/sea"
local ships = require "@pkg/naval/ships"

type Ship = {
   id: number,
   x: number,
   z: number,
   health: number,
   maximum: number,
   hull: ships.Hull?,
   ordered: boolean,
}
type Target = {
   id: number,
   x: number,
   z: number,
   at: Point,
   class: C3BotObjectClass,
   visible: boolean,
   power: number,
   definition: number,
}

local fleet = {
   posture = "station",
   ships = 0,
   power = 0,
   -- The crossing of a planned landing and where its loaded ferries are
   -- at sea, set by war/landing.luau.
   crossing = nil :: { from: Point, to: Point }?,
   escort = nil :: Point?,
   -- Where troops of a landing stand ashore, set by war/forces.luau.
   beach = nil :: Point?,
   -- The power of the enemy warships seen lately holding the home waters
   -- or a landing's crossing, and whether they outweigh the fleet: the sea
   -- is lost then, and the ports train warships first (naval/ships).
   held_against = 0,
   lost = false,
   -- The escort's power the failure memory wants before the next landing
   -- wave after one lost at sea (war/landing sets it): the sea is lost
   -- while the fleet has less.
   needed = 0,
}

-- The odds over the enemy ships by it at which the fleet strikes a target,
-- meets enemy ships off its coast, and under which it breaks off; and the
-- seconds it stays home after.
local STRIKE_ODDS = 1.3
local REGAIN_MARGIN = 1.2
local DEFEND_ODDS = 0.8
local BREAK_ODDS = 0.6
local RETREAT_SECONDS = 45
-- How near the home coast and the own ferries an enemy warship is met, and
-- how near a target the enemy ships it counts stand.
local HOME_REACH = 80
local FERRY_GUARD = 50
local GUARD_REACH = 45
-- The seconds of a coast's fire, from what the team knows of its guns, the
-- fleet may take at a target, as a share of its hit points.
local EXPOSED_SECONDS = 30
local EXPOSED_SHARE = 0.3
-- The share of its hit points under which a ship goes home, and over which
-- it comes back.
local WORN = 0.35
local MENDED = 0.7
-- The least ships that patrol, the enemy shores it looks at, how near a
-- point the fleet has reached it, and the thinks between orders that did
-- not change.
local PATROL_SHIPS = 2
local PATROL_SHORES = 8
local ARRIVED = 14
local REORDER_THINKS = 8
-- How near a crossing an enemy warship holds it, past its own reach, and
-- how long one seen there is counted.
local CROSS_REACH = 50
local REACH_MARGIN = 10
local HOLDING_SECONDS = 90
-- The enemy ships read, what stands ashore round the fleet, and the coastal
-- buildings the team remembers further out.
local AFLOAT = 64
-- A nearest read sorts from its circle's centre: wide enough for the map.
local MAP_WIDE = 100000
local ASHORE_RADIUS = 160
local ASHORE_ROWS = 64
local HUNT_RADIUS = 600
local HUNTED = 48
-- What stands ashore is this much further than a ship as far.
local ASHORE_COST = 40

local worn: { [number]: boolean } = {}
local retreated = -math.huge
local patrol = 0
local last_target = 0
local last_point: Point?
local thinks = 0
-- The water point by a land point a ship may fire from, by the point's
-- coarse cell, and the cells with none near enough.
local shore_of: { [number]: Point } = {}
local dry: { [number]: boolean } = {}

-- The nearest cell of the home sea within a reach of a point, its middle.
local function water_by(point: Point, reach: number): Point?
   local map = c3.map
   local size, columns, rows = map.cell_size, map.columns, map.rows
   local column = math.floor((point.x - map.origin.x) / size)
   local row = math.floor((point.z - map.origin.z) / size)
   if column < 0 or row < 0 or column >= columns or row >= rows then
      return nil
   end
   local key = row * columns + column
   if dry[key] then
      return nil
   end
   local known = shore_of[key]
   if known then
      return known
   end
   local cells = math.ceil(reach / size)
   local best: Point?, least = nil, math.huge
   for r = math.max(0, row - cells), math.min(rows - 1, row + cells) do
      for c = math.max(0, column - cells), math.min(columns - 1, column + cells) do
         local index = r * columns + c
         if
            buffer.readu8(map.cells, index) == 1
            and buffer.readi32(map.regions, index * 4) == sea.water
         then
            local middle =
               { x = map.origin.x + (c + 0.5) * size, z = map.origin.z + (r + 0.5) * size }
            local far = world.distance(middle, point)
            if far < least and far <= reach then
               best, least = middle, far
            end
         end
      end
   end
   if best then
      shore_of[key] = best
   else
      dry[key] = true
   end
   return best
end

local function station(): Point
   local port = world.standing(world.ROLE.port)[1] or world.unfinished(world.ROLE.port)[1]
   local shore = sea.nearest(port or world.home)
   return if shore then shore.mooring else world.home
end

local function middle(list: { Ship }): Point
   local x, z = 0, 0
   for _, ship in list do
      x += ship.x
      z += ship.z
   end
   local count = math.max(1, #list)
   return { x = x / count, z = z / count }
end

local function to_segment(point: Point, from: Point, to: Point): number
   local dx, dz = to.x - from.x, to.z - from.z
   local length = dx * dx + dz * dz
   local t = if length > 0
      then math.clamp(((point.x - from.x) * dx + (point.z - from.z) * dz) / length, 0, 1)
      else 0
   return world.distance(point, { x = from.x + dx * t, z = from.z + dz * t })
end

-- How near a place an enemy warship of a hull threatens it.
local function reach_of(hull: ships.Hull?): number
   return math.max(CROSS_REACH, (if hull then hull.reach else 0) + REACH_MARGIN)
end

-- The enemy warships the team saw lately, read once a think: a crossing
-- and a point are weighed several times a think. Every one is read, not
-- the first few on the map, so the ships by a crossing are never left out.
type Seen = { target: Target, hull: ships.Hull? }
local warships: { Seen } = {}
local warships_tick = -1
local function lately_seen(): { Seen }
   if warships_tick == world.tick then
      return warships
   end
   warships_tick = world.tick
   local list: { Seen } = {}
   local clock = c3.turn()
   local known = c3.seen.objects { hostile = true, class = Class.Warship }
   for index = 1, known.count do
      local age = (clock.tick - known:seen_tick(index)) / clock.ticks_per_second
      if age > HOLDING_SECONDS then
         continue
      end
      local at = known:position(index)
      local hull = ships.hull(world.name(known:definition(index)))
      local visible = known:visible(index)
      list[#list + 1] = {
         hull = hull,
         target = {
            id = known:id(index),
            x = at.x,
            z = at.z,
            at = { x = at.x, z = at.z },
            class = Class.Warship,
            visible = visible,
            power = ships.power(hull, if visible then known:health(index) else nil),
            definition = known:definition(index),
         },
      }
   end
   warships = list
   return list
end

-- The enemy warships the team saw lately within their reach of a place,
-- by how far each stands from it, and their power. A ship seen there long
-- ago has sailed on.
local function seen_within(away: (Point) -> number): ({ Target }, number)
   local found: { Target } = {}
   local power = 0
   for _, seen in lately_seen() do
      local target = seen.target
      if away(target.at) <= reach_of(seen.hull) then
         power += target.power
         found[#found + 1] = target
      end
   end
   return found, power
end

-- The enemy warships the team saw lately on a crossing (its shores and the
-- sail between), and their power.
function fleet.holding(from: Point, to: Point): ({ Target }, number)
   return seen_within(function(point: Point): number
      return to_segment(point, from, to)
   end)
end

-- The power of the enemy warships the team saw lately within their reach
-- of a point.
function fleet.near(at: Point): number
   local _, power = seen_within(function(point: Point): number
      return world.distance(point, at)
   end)
   return power
end

-- Whether enemy warships hold a crossing the fleet cannot clear: loaded
-- ferries wait on their shore rather than sail into them.
function fleet.blocked(from: Point, to: Point): boolean
   local holders, power = fleet.holding(from, to)
   return #holders > 0 and fleet.power < power * STRIKE_ODDS
end

-- What the team knows on the sea and by it: enemy ships of every kind, and
-- the enemy's buildings and men a ship can fire on from the sea.
local function targets(center: Point, reach: number): ({ Target }, { Target })
   local afloat: { Target }, ashore: { Target } = {}, {}
   for _, class in { Class.Warship, Class.Ferry, Class.Ship } do
      -- The nearest first: a map-wide read cut at the first few would
      -- leave out the ships by the fleet.
      local known = c3.seen.objects {
         hostile = true,
         class = class,
         at = vec.xz(center.x, center.z),
         radius = MAP_WIDE,
         nearest = true,
         limit = AFLOAT,
      }
      for index = 1, known.count do
         local at = known:position(index)
         local visible = known:visible(index)
         local health = if visible then known:health(index) else nil
         afloat[#afloat + 1] = {
            id = known:id(index),
            x = at.x,
            z = at.z,
            at = { x = at.x, z = at.z },
            class = class,
            visible = visible,
            power = ships.power(ships.hull(world.name(known:definition(index))), health),
            definition = known:definition(index),
         }
      end
   end
   local listed: { [number]: boolean } = {}
   local near = c3.seen.objects {
      hostile = true,
      visible = true,
      at = vec.xz(center.x, center.z),
      radius = ASHORE_RADIUS,
      nearest = true,
      limit = ASHORE_ROWS,
   }
   for index = 1, near.count do
      local class = near:class(index)
      if class == Class.Warship or class == Class.Ferry or class == Class.Ship then
         continue
      end
      local at = near:position(index)
      local water = water_by({ x = at.x, z = at.z }, reach)
      if water then
         listed[near:id(index)] = true
         ashore[#ashore + 1] = {
            id = near:id(index),
            x = at.x,
            z = at.z,
            at = water,
            class = class,
            visible = true,
            power = 0,
            definition = near:definition(index),
         }
      end
   end
   local remembered = c3.seen.objects {
      hostile = true,
      class = Class.Building,
      at = vec.xz(center.x, center.z),
      radius = HUNT_RADIUS,
      nearest = true,
      limit = HUNTED,
   }
   for index = 1, remembered.count do
      local id = remembered:id(index)
      if listed[id] then
         continue
      end
      local at = remembered:position(index)
      local water = water_by({ x = at.x, z = at.z }, reach)
      if water then
         ashore[#ashore + 1] = {
            id = id,
            x = at.x,
            z = at.z,
            at = water,
            class = Class.Building,
            visible = remembered:visible(index),
            power = 0,
            definition = remembered:definition(index),
         }
      end
   end
   return afloat, ashore
end

-- The power of the enemy warships within a reach of a point.
local function enemy_power(afloat: { Target }, point: Point, reach: number): number
   local power = 0
   for _, ship in afloat do
      if ship.class == Class.Warship and world.distance(ship, point) <= reach then
         power += ship.power
      end
   end
   return power
end

-- A move by the home port is a plain one: attack-move readies the guns, and
-- a fleet that rides at its station so stays ready for good. Out at sea it
-- attack-moves.
local function move(list: { Ship }, point: Point, fresh: boolean, attacking: boolean?)
   local due: { number } = {}
   for _, ship in list do
      if
         (fresh or not ship.ordered or thinks % REORDER_THINKS == 0)
         and world.distance(ship, point) > ARRIVED
      then
         due[#due + 1] = ship.id
      end
   end
   if #due > 0 then
      c3.command.move {
         unit_ids = due,
         to = vec.xz(point.x, point.z),
         attack_move = attacking == true,
      }
   end
end

local function attack(list: { Ship }, target: Target)
   if target.id ~= last_target then
      c3.report("strike", {
         class = tostring(target.class),
         definition = world.name(target.definition),
         target = target.id,
         visible = target.visible,
         x = math.round(target.x),
         z = math.round(target.z),
      })
   end
   if target.id ~= last_target or thinks % REORDER_THINKS == 0 then
      local ids: { number } = {}
      for index, ship in list do
         ids[index] = ship.id
      end
      if target.visible then
         c3.command.attack { unit_ids = ids, target_id = target.id }
      else
         c3.command.move { unit_ids = ids, to = vec.xz(target.at.x, target.at.z), attack_move = true }
      end
      last_target = target.id
   end
end

local function set(posture: string)
   if fleet.posture == posture then
      return
   end
   c3.report(
      "fleet",
      { from = fleet.posture, to = posture, ships = fleet.ships, power = math.floor(fleet.power) }
   )
   fleet.posture = posture
   last_target, last_point = 0, nil
end

-- The point of the enemy's coast to look at next: the shores of the sea
-- nearest each enemy's start, in turn, where the coast's guns allow.
local function patrol_point(hit_points: number): Point?
   if sea.provisional and #sea.recon > 0 then
      return sea.recon[patrol % #sea.recon + 1]
   end
   local points: { Point } = {}
   for _, enemy in intel.enemies do
      if not enemy.alive or not enemy.start then
         continue
      end
      local rows = c3.map.shores {
         water = sea.water,
         at = vec.xz(enemy.start.x, enemy.start.z),
         radius = 100000,
         nearest = true,
         limit = PATROL_SHORES,
      }
      for index = 1, rows.count do
         if rows:water_danger(index) * EXPOSED_SECONDS <= hit_points * EXPOSED_SHARE then
            local mooring = rows:mooring(index)
            points[#points + 1] = { x = mooring.x, z = mooring.z }
         end
      end
   end
   if #points == 0 then
      return nil
   end
   return points[patrol % #points + 1]
end

local function safe(at: Point, hit_points: number): boolean
   return c3.query.danger(vec.xz(at.x, at.z), Enums.ObjectMedium.Water).buildings * EXPOSED_SECONDS
      <= hit_points * EXPOSED_SHARE
end

-- Whether the enemy warships seen lately off the home port or on a
-- landing's crossing outweigh the fleet: the sea is lost while they do.
-- Only the fleet's own count, never what it did not see.
local function held_waters(post: Point)
   local power = fleet.near(post)
   local crossing = fleet.crossing
   if crossing then
      local _, holding = fleet.holding(crossing.from, crossing.to)
      power = math.max(power, holding)
   end
   -- The sea once lost is held again only with a margin over the odds that
   -- lost it: at the line itself the ship lines swapped warships and
   -- ferries think by think.
   local odds = if fleet.lost then STRIKE_ODDS * REGAIN_MARGIN else STRIKE_ODDS
   local lost = power > 0 and fleet.power < power * odds or fleet.power < fleet.needed
   if lost ~= fleet.lost then
      c3.report("sea-control", {
         lost = lost,
         power = math.floor(fleet.power),
         enemy = math.floor(power),
         ships = fleet.ships,
      })
   end
   fleet.held_against, fleet.lost = power, lost
   ships.sea_wanted = if lost then math.max(power * STRIKE_ODDS, fleet.needed) else 0
end

-- The home mooring nearest the station that no enemy warship seen lately
-- reaches, the station itself while none does.
local function safe_station(post: Point): Point
   local seen = seen_within(function(_point: Point): number
      return 0
   end)
   local function reached(at: Point): boolean
      for _, ship in seen do
         if world.distance(ship, at) <= reach_of(ships.hull(world.name(ship.definition))) then
            return true
         end
      end
      return false
   end
   if not reached(post) then
      return post
   end
   local best: Point?, least = nil, math.huge
   for _, shore in sea.shores do
      local far = world.distance(shore.mooring, post)
      if far < least and not reached(shore.mooring) then
         best, least = shore.mooring, far
      end
   end
   return best or post
end

-- Only ships close enough to cover the embarkation are an escort.
function fleet.escort_power(at: Point): number
   local rows = c3.own.objects { class = Class.Warship }
   local power = 0
   for index = 1, rows.count do
      local point = rows:position(index)
      if
         not worn[rows:id(index)]
         and world.distance(at, { x = point.x, z = point.z }) <= GUARD_REACH
      then
         power += ships.power(ships.hull(world.name(rows:definition(index))), rows:health(index))
      end
   end
   return power
end

function fleet.think()
   if not sea.used() then
      return
   end
   thinks += 1
   local rows = c3.own.objects { class = Class.Warship }
   local ready: { Ship }, home: { Ship } = {}, {}
   local hit_points, reach = 0, 0
   fleet.power = 0
   for index = 1, rows.count do
      if not rows:can_take_orders(index) then
         continue
      end
      local at = rows:position(index)
      local ship: Ship = {
         id = rows:id(index),
         x = at.x,
         z = at.z,
         health = rows:health(index),
         maximum = math.max(1, rows:maximum_health(index)),
         hull = ships.hull(world.name(rows:definition(index))),
         ordered = (rows:order(index) :: any) ~= 0,
      }
      local share = ship.health / ship.maximum
      if share < WORN then
         worn[ship.id] = true
      elseif share >= MENDED then
         worn[ship.id] = nil
      end
      if worn[ship.id] then
         home[#home + 1] = ship
      else
         ready[#ready + 1] = ship
         hit_points += ship.health
         fleet.power += ships.power(ship.hull, ship.health)
         reach = math.max(reach, ship.hull and ship.hull.reach or 0)
      end
   end
   local afloat_ids: { [number]: boolean } = {}
   for index = 1, rows.count do
      afloat_ids[rows:id(index)] = true
   end
   for id in worn do
      if not afloat_ids[id] then
         worn[id] = nil
      end
   end
   fleet.ships = #ready
   local post = station()
   held_waters(post)
   move(home, post, false)
   if #ready == 0 then
      set "station"
      return
   end
   local center = middle(ready)
   local afloat, ashore = targets(center, math.max(reach * 0.9, 8))
   local near_fleet = enemy_power(afloat, center, GUARD_REACH)

   -- A visible enemy warship in reach of both is fought before the mission's
   -- target: a fleet that sails past it takes its fire.
   local function engage(target: Target)
      local best, least =
         target,
         world.distance(center, target) - (if target.class == Class.Warship then reach else 0)
      for _, ship in afloat do
         if ship.class ~= Class.Warship or not ship.visible then
            continue
         end
         local hull = ships.hull(world.name(ship.definition))
         local distance = world.distance(ship, center)
         if hull and distance <= reach and distance <= hull.reach and distance - reach < least then
            best, least = ship, distance - reach
         end
      end
      attack(ready, best)
   end

   if near_fleet > 0 and fleet.power < near_fleet * BREAK_ODDS then
      retreated = world.seconds
      set "retreat"
   end
   if world.economy.peace or world.seconds - retreated < RETREAT_SECONDS then
      if fleet.posture ~= "retreat" then
         set "station"
      end
      move(ready, safe_station(post), false)
      return
   end

   -- Enemy warships off the home coast and by the own ferries wherever
   -- they are: a ferry moored for a wave is the enemy fleet's easiest prey.
   local guarded: { { at: Point, reach: number } } = { { at = post, reach = HOME_REACH } }
   local ferries = c3.own.objects { class = Class.Ferry }
   for index = 1, ferries.count do
      local at = ferries:position(index)
      guarded[#guarded + 1] = { at = { x = at.x, z = at.z }, reach = FERRY_GUARD }
   end
   local intruder: Target?, nearest, near_to = nil, math.huge, post
   for _, ship in afloat do
      if ship.class ~= Class.Warship then
         continue
      end
      for _, guard in guarded do
         local far = world.distance(ship, guard.at)
         if far <= guard.reach and far < nearest then
            intruder, nearest, near_to = ship, far, guard.at
         end
      end
   end
   -- While the sea is lost it is met only by a fleet that weighs up to all
   -- that holds it: a ship or two sent at a part of them is sunk by the rest.
   if
      intruder
      and fleet.power >= enemy_power(afloat, near_to, HOME_REACH + GUARD_REACH) * DEFEND_ODDS
      and (not fleet.lost or fleet.power >= fleet.held_against * DEFEND_ODDS)
   then
      set "defend"
      engage(intruder)
      return
   end

   -- A landing's crossing is cleared before its ferries sail.
   local crossing = fleet.crossing
   if crossing and fleet.escort == nil then
      local holders, power = fleet.holding(crossing.from, crossing.to)
      if #holders > 0 and fleet.power >= power * STRIKE_ODDS then
         local first: Target?, closest = nil, math.huge
         for _, holder in holders do
            local far = world.distance(holder, center)
            if far < closest then
               first, closest = holder, far
            end
         end
         if first then
            set "clear"
            engage(first)
            return
         end
      end
   end

   -- While the sea is lost the fleet does not trickle into the enemy's
   -- fire or sail off on errands: it gathers out of the holders' reach
   -- until it outweighs them, and clears them then.
   if fleet.lost and fleet.escort == nil then
      if fleet.posture ~= "mass" then
         last_point = nil
      end
      set "mass"
      local haven = safe_station(post)
      local fresh = last_point == nil or world.distance(last_point, haven) > ARRIVED
      last_point = haven
      move(ready, haven, fresh)
      return
   end

   -- Loaded ferries at sea sail with the fleet beside them.
   local escort, beach = fleet.escort, fleet.beach
   if escort then
      local threat: Target?, closest = nil, math.huge
      for _, ship in afloat do
         local far = world.distance(ship, escort)
         if
            ship.visible
            and ship.class == Class.Warship
            and far <= GUARD_REACH
            and far < closest
         then
            threat, closest = ship, far
         end
      end
      if threat and fleet.power >= enemy_power(afloat, threat, GUARD_REACH) * DEFEND_ODDS then
         set "escort"
         engage(threat)
         return
      end
      -- Once alongside the beach, cover the first ranks while the
      -- remaining passengers are still aboard.
      if not beach or world.distance(escort, beach) > GUARD_REACH then
         set "escort"
         local fresh = last_point == nil or world.distance(last_point, escort) > ARRIVED
         last_point = escort
         move(ready, escort, fresh, true)
         return
      end
   end

   -- Troops put ashore are covered from the sea: the fleet fires on the
   -- enemy that comes at their beach, and rides off it while none does.
   if beach then
      local water = water_by(beach, math.max(reach * 0.9, 8))
      if
         water
         and safe(water, hit_points)
         and fleet.power >= enemy_power(afloat, water, GUARD_REACH) * DEFEND_ODDS
      then
         local defender: Target?, nearest_beach = nil, GUARD_REACH
         for _, land in ashore do
            if
               not land.visible
               or (
                  land.class ~= Class.Horse
                  and land.class ~= Class.Foot
                  and land.class ~= Class.Artillery
               )
            then
               continue
            end
            local distance = world.distance(land, beach)
            if distance < nearest_beach then
               defender, nearest_beach = land, distance
            end
         end
         set "cover"
         if defender then
            engage(defender)
         else
            local fresh = last_point == nil or world.distance(last_point, water) > ARRIVED
            last_point = water
            move(ready, water, fresh, true)
         end
         return
      end
   end

   -- Then the nearest target worth its risk: enemy ships before what stands
   -- ashore, each only where the fleet outweighs the warships by it and the
   -- coast's known guns do not cost it more than a share of itself.
   local best: Target?, least = nil, math.huge
   for _, list in { afloat, ashore } do
      for _, target in list do
         local far = world.distance(target.at, center) + (if list == ashore then ASHORE_COST else 0)
         if
            far < least
            and safe(target.at, hit_points)
            and fleet.power >= enemy_power(afloat, target.at, GUARD_REACH) * STRIKE_ODDS
         then
            best, least = target, far
         end
      end
   end
   if best then
      set "strike"
      engage(best)
      return
   end

   if #ready >= PATROL_SHIPS or (sea.provisional and #ready > 0) then
      local point = patrol_point(hit_points)
      if point then
         if fleet.posture == "patrol" and world.distance(center, point) <= ARRIVED then
            patrol += 1
            point = patrol_point(hit_points) or point
         end
         set "patrol"
         local fresh = last_point == nil or world.distance(last_point, point) > ARRIVED
         last_point = point
         move(ready, point, fresh, true)
         return
      end
   end
   set "station"
   move(ready, post, false)
end

return fleet
