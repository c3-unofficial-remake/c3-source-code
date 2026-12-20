--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Staging a scenario's match over @engine/server:
-- objects placed now, for a slot, in a country; facing in degrees
-- clockwise from +z. Names are as a map names objects, "country/name"
-- for another country's.
local client = require "@engine/client"
local cinema = require "@lib/cinema"
local scenario = require "@engine/scenario"
local server = require "@engine/server"

local stage = {}

export type Placing = { slot: number?, country: string?, facing: number? }
export type Grid = {
   slot: number?,
   country: string?,
   facing: number?,
   columns: number?,
   spacing: number?,
}

-- The country each slot's objects come from where a placing names none (stage.countries).
local countries: { [number]: string } = {}
-- What this stage placed: clearing leaves it.
local staged: { [number]: boolean } = {}

local function keep(id: number): number
   staged[id] = true
   return id
end

-- The country of a slot's objects: the one stage.countries named, else the slot's own.
local function country_of(slot: number): string?
   if countries[slot] then
      return countries[slot]
   end
   for _, each in server.match.slots() do
      if each.slot == slot then
         return each.country
      end
   end
   return nil
end

local function definition(name: string, placing: Placing?): number
   local given: Placing = placing or {}
   local slot = given.slot or 1
   local country = given.country or countries[slot]
   return server.catalog.definition(if country then `{country}/{name}` else name, slot)
end

-- Whether the world knows an object by the name, for the slot (1 when
-- left out): an addon's objects only where the addon plays.
function stage.defined(name: string, slot: number?): boolean
   return (pcall(definition, name, { slot = slot }))
end

-- Names the country each slot's objects come from, by slot, where a
-- placing names none: a map editor's sides are not the scenario's.
function stage.countries(names: { string })
   table.clear(countries)
   for slot, name in names do
      countries[slot] = name
   end
end

-- Places one unit or building; answers its ID. Where something blocks
-- the spot, the nearest free one about it, else it clears what stands
-- there (what the stage placed stays) and looks again, wider; a spot it
-- cannot free raises saying so. A world is not the same twice.
function stage.unit(name: string, x: number, z: number, placing: Placing?): number
   local given: Placing = placing or {}
   local kind = definition(name, given)
   local why = ""
   local function at(px: number, pz: number): number?
      local placed, id = pcall(
         server.spawn,
         { definition = kind, slot = given.slot or 1, x = px, z = pz, facing = given.facing or 0 }
      )
      if placed then
         return keep(id)
      end
      why = tostring(id)
      return nil
   end
   local function near(rings: number, spacing: number): number?
      for ring = 0, rings do
         for step = 0, math.max(ring * 6 - 1, 0) do
            local turn = if ring == 0 then 0 else step / (ring * 6) * 2 * math.pi
            local id = at(x + math.cos(turn) * ring * spacing, z + math.sin(turn) * ring * spacing)
            if id then
               return id
            end
         end
      end
      return nil
   end
   local id = near(6, 1.5)
   for _, radius in { 8, 16 } do
      if id then
         break
      end
      stage.clear(x, z, radius)
      id = near(8, radius / 6)
   end
   if not id then
      error(`stage.unit: no room for {name} about {math.floor(x)}, {math.floor(z)} ({why})`, 2)
   end
   return id :: number
end

stage.building = stage.unit

-- Places one object at the first point from one to the other, a metre at
-- a time, where it may stand: a port where the shore lies. Raises where
-- none is.
function stage.along(
   name: string,
   x1: number,
   z1: number,
   x2: number,
   z2: number,
   placing: Placing?
): number
   local given: Placing = placing or {}
   local kind = definition(name, given)
   local steps = math.max(1, math.ceil(math.sqrt((x2 - x1) ^ 2 + (z2 - z1) ^ 2)))
   local why = ""
   for step = 0, steps do
      local t = step / steps
      local placed, id = pcall(server.spawn, {
         definition = kind,
         slot = given.slot or 1,
         x = x1 + (x2 - x1) * t,
         z = z1 + (z2 - z1) * t,
         facing = given.facing or 0,
      })
      if placed then
         return keep(id)
      end
      why = tostring(id)
   end
   error(`stage.along: {name} stands nowhere from {x1}, {z1} to {x2}, {z2}: {why}`, 2)
end

-- Places count units in rows about a point, columns a row (as square as
-- they fit when left out), spacing apart, the rows turned to the facing;
-- answers their IDs.
function stage.units(name: string, count: number, x: number, z: number, grid: Grid?): { number }
   local given: Grid = grid or {}
   local columns = if given.columns and given.columns > 0
      then given.columns
      else math.ceil(math.sqrt(count))
   local rows = math.ceil(count / columns)
   local spacing = given.spacing or 1.2
   local turn = math.rad(given.facing or 0)
   local ids = {}
   for index = 0, count - 1 do
      local across = (index % columns - (columns - 1) * 0.5) * spacing
      local back = -(index // columns - (rows - 1) * 0.5) * spacing
      table.insert(
         ids,
         stage.unit(
            name,
            x + across * math.cos(turn) + back * math.sin(turn),
            z - across * math.sin(turn) + back * math.cos(turn),
            given
         )
      )
      -- A big army takes several frames: one frame never holds it all.
      if index % 16 == 15 then
         client.time.frame()
      end
   end
   return ids
end

-- A wall piece or gate by its map name, its sprite after the last _
-- (eurswa_01), for the slot in its country (the slot's own when left out);
-- it joins the slot's walls beside it. Answers its ID.
function stage.wall(name: string, x: number, z: number, placing: Placing?): number
   local given: Placing = placing or {}
   local slot = given.slot or 1
   local base, sprite = string.match(name, "^(.-)_(%d+)$")
   assert(base and sprite, `stage.wall: {name} names no sprite`)
   local country = given.country or country_of(slot)
   return keep(server.editing.place {
      name = `{country}/{base}`,
      slot = slot,
      x = x,
      z = z,
      facing = given.facing or 0,
      wall = tonumber(sprite),
   })
end

-- Places scenery or a deposit by its map name; answers its ID.
function stage.scenery(name: string, x: number, z: number): number
   return keep(server.editing.place { name = name, x = x, z = z })
end

-- Takes away every unit and building of every slot.
function stage.clear_armies()
   local all = server.sets.query()
   local rows = all:rows()
   for index = 1, rows.count do
      if server.exists(rows:id(index)) then
         server.editing.remove(rows:id(index))
      end
   end
end

-- Takes away what stands within radius of a point: scenery, deposits,
-- units and buildings; what the stage placed stays.
function stage.clear(x: number, z: number, radius: number): number
   local removed = 0
   for _, id in server.editing.near(vector.create(x, 0, z), radius) do
      if not staged[id] and server.exists(id) then
         server.editing.remove(id)
         removed += 1
      end
   end
   return removed
end

-- The middle of what a slot owns, nil when it owns nothing: on a
-- generated map, its start point before any staging takes it away.
function stage.start(slot: number): vector?
   local owned = server.sets.query { slot = slot }
   local rows = owned:rows()
   local sum = vector.zero
   for index = 1, rows.count do
      sum += rows:position(index)
   end
   local at = if rows.count > 0 then sum / rows.count else nil
   return at
end

-- The units of a squad: an officer, a drummer and count troops, placed
-- about a point and formed into a squad of the troop; answers every ID.
-- Name a formation to require that exact shape and size.
function stage.squad(
   officer: string,
   drummer: string,
   troop: string,
   count: number,
   x: number,
   z: number,
   placing: Placing?,
   formationName: string?
): { number }
   local given: Placing = placing or {}
   local turn = math.rad(given.facing or 0)
   local function ahead(across: number, front: number): (number, number)
      return x + across * math.cos(turn) + front * math.sin(turn),
         z - across * math.sin(turn) + front * math.cos(turn)
   end
   local ox, oz = ahead(0, 4)
   local leader = stage.unit(officer, ox, oz, given)
   local dx, dz = ahead(2, 4)
   local ids = { leader, stage.unit(drummer, dx, dz, given) }
   for _, id in
      stage.units(
         troop,
         count,
         x,
         z,
         { slot = given.slot, country = given.country, facing = given.facing, spacing = 1.1 }
      )
   do
      table.insert(ids, id)
   end
   local country = given.country or country_of(given.slot or 1)
   -- Without a name, use the largest formation the troops fill.
   local formation: server.C3ScriptFormation? = nil
   for _, each in server.catalog.formations(assert(server.unit(leader)).definition) do
      if formationName then
         if each.name == formationName and each.units == count then
            formation = each
            break
         end
      elseif
         each.units <= count
         and (formation == nil or each.units > (formation :: server.C3ScriptFormation).units)
      then
         formation = each
      end
   end
   if formationName and not formation then
      error(`stage.squad: {officer} has no {formationName} for {count} troops`, 2)
   end
   assert(formation, `stage.squad: no formation of {officer} holds {count} troops or fewer`)
   local why = server.submit(given.slot or 1, {
      create_squad = {
         officer_id = leader,
         formation = formation.id,
         troop = `{country}/{troop}`,
      },
   })
   if why then
      error(`stage.squad: the squad did not form: {why}`, 2)
   end
   return ids
end

-- Where the scenario plays, as a point on the ground: the match given
-- (in the map editor, its map on the editor's world), around the point
-- given, else around the first country's start once every country
-- stands at its own.
function stage.play(match: scenario.C3ScriptScenarioMatch, at: vector?): vector
   scenario.play(match)
   if at then
      return vector.create(at.x, server.terrain.height(at), at.z)
   end
   local countries = if match.countries then #match.countries else 1
   cinema.wait_until(function()
      for slot = 1, countries do
         if stage.start(slot) == nil then
            return false
         end
      end
      return true
   end, 60, "every country stands at its start")
   return assert(stage.start(1))
end

-- Waits until the unit fires its next shot (timeout seconds, 30 when
-- left out) and answers that one shot as a target to follow: where it
-- flies, nil once it landed. Shots fired after it are not it.
function stage.next_shot(source: number, timeout: number?): () -> vector?
   -- A broadside fires many at once: the gun tells them apart.
   local fired: number?, node: number? = nil, nil
   cinema.wait_until(function()
      for _, projectile in server.combat.projectiles() do
         if projectile.source == source then
            fired, node = projectile.fired, projectile.node
            return true
         end
      end
      return false
   end, timeout or 30, "the next shot")
   return function(): vector?
      for _, projectile in server.combat.projectiles() do
         if
            projectile.source == source
            and projectile.fired == fired
            and projectile.node == node
         then
            return projectile.position
         end
      end
      return nil
   end
end

-- Whether every ferry given lies moored.
function stage.moored(ferries: { number }): boolean
   for _, id in ferries do
      local transport = server.components.Transport(id)
      if transport == nil or transport.moored == 0 then
         return false
      end
   end
   return true
end

-- A check that holds once every ferry given lies moored, or once none
-- has moved for seconds (3 when left out): one that ran aground where the
-- shore is not as planned is as far as it goes. For cinema.wait_until.
function stage.landed(ferries: { number }, seconds: number?): () -> boolean
   local last: { [number]: vector } = {}
   local since = client.time.now()
   return function(): boolean
      if stage.moored(ferries) then
         return true
      end
      local moving = false
      for _, id in ferries do
         local unit = server.unit(id)
         if unit then
            local before: vector? = last[id]
            if not before or vector.magnitude(unit.position - before) > 0.05 then
               moving = true
            end
            last[id] = unit.position
         end
      end
      if moving then
         since = client.time.now()
      end
      return client.time.now() - since >= (seconds or 3)
   end
end

-- A check that holds once the ferries given carry passengers and have
-- taken no more for seconds (3 when left out): a squad that finds no
-- room, or another ferry, does not hold the scene. For cinema.wait_until.
function stage.boarded(ferries: { number }, seconds: number?): () -> boolean
   local last = -1
   local since = client.time.now()
   return function(): boolean
      local count = stage.aboard(ferries)
      if count ~= last then
         last = count
         since = client.time.now()
      end
      return count > 0 and client.time.now() - since >= (seconds or 3)
   end
end

-- How many passengers the ferries given carry.
function stage.aboard(ferries: { number }): number
   local count = 0
   for _, id in ferries do
      local passengers = server.components.TransportPassenger(id)
      count += if passengers then #passengers else 0
   end
   return count
end

-- How many workers a mine holds.
function stage.inside(mine: number): number
   local inside = server.components.MineOccupant(mine)
   return if inside then #inside else 0
end

-- Lets the units fire at will, or holds their fire (staging, not an order).
function stage.open_fire(ids: { number })
   for _, id in stage.alive(ids) do
      server.combat.policy(id, (server.enums.CombatPolicyFlags.AutoAcquire :: any) :: number)
   end
end

function stage.hold_fire(ids: { number })
   for _, id in stage.alive(ids) do
      server.combat.policy(id, (server.enums.CombatPolicyFlags.Peace :: any) :: number)
   end
end

-- The ID lists given, in one.
function stage.all(...: { number }): { number }
   local all = {}
   for _, ids in { ... } do
      table.move(ids, 1, #ids, #all + 1, all)
   end
   return all
end

-- Check a whole formation before the match moves it. A repeated ID
-- would hide a missing unit in the count.
function stage.verify(ids: { number }, count: number, slot: number)
   assert(#ids == count, `stage.verify: slot {slot} has {#ids} of {count} units`)
   local seen: { [number]: boolean } = {}
   for index, id in ids do
      local unit = server.unit(id)
      assert(
         unit and unit.slot == slot,
         `stage.verify: unit {index} ({id}) is missing from slot {slot}`
      )
      assert(not seen[id], `stage.verify: slot {slot} repeats unit {id}`)
      seen[id] = true
   end
end

-- The IDs still standing.
function stage.alive(ids: { number }): { number }
   local living = {}
   for _, id in ids do
      if server.exists(id) then
         table.insert(living, id)
      end
   end
   return living
end

-- The middle of the IDs still standing, nil when none does.
function stage.centre(ids: { number }): vector?
   local sum, count = vector.zero, 0
   for _, id in ids do
      local unit = server.unit(id)
      if unit then
         sum += unit.position
         count += 1
      end
   end
   return if count > 0 then sum / count else nil
end

return table.freeze(stage)
