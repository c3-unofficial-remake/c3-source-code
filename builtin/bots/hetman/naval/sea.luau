--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The sea as the public map shows it, revisited when opponents move: the water body the home
-- landmass touches that leads to the enemies, the home shores on it, and
-- for each enemy whether land leads to it or only that water. Nothing
-- here is the team's knowledge but a shore's danger, read where it is
-- asked for.
local Enums = require "@lib/enums"
local vec = require "@lib/vec"
local world = require "@pkg/world"
type Point = world.Point

-- A shore as the modules use it: the land point, the water point a ship
-- stands at by it, its landmass and water body.
export type Shore = {
   id: number,
   x: number,
   z: number,
   mooring: Point,
   landmass: number,
   water: number,
}
-- An enemy across the sea: its landmass and the shores of it on the sea.
export type Across = { slot: number, start: Point, landmass: number, shores: { Shore } }

local sea = {
   -- The water body the bot sails, 0 when it has none.
   water = 0,
   useful_water = {} :: { [number]: boolean },
   landmass = 0,
   -- The home shores on it, the nearest home first.
   shores = {} :: { Shore },
   -- Reachable overseas opponents by slot. A crossing takes priority
   -- until a land opponent is located.
   across = {} :: { [number]: Across },
   cut = false,
   -- A hidden hostile start leaves the map's coast unresolved.  This is a
   -- bounded reconnaissance state, rather than evidence that the enemy is
   -- on the home landmass.  Ports may fund a small scout fleet while the
   -- roster remains hidden; ferries still wait for a located shore.
   provisional = false,
   recon = {} :: { Point },
   by_land = {} :: { [number]: boolean },
   revision = 0,
   -- Whether an enemy start is across the sea: only then are ports, ships
   -- and ferries worth their price. Where every start shares the home
   -- landmass the army walks.
   coastal = false,
}

-- The most shores read at once.
local SHORES = 256
-- A nearest query sorts from its circle's centre: wide enough for the map.
local WIDE = 100000
local port_shore: Shore?
local mapped_moved, mapped_players, mapped_home = -1, -1, -1
local mapped_at = -math.huge
local TOPOLOGY_REFRESH_SECONDS = 30

function sea.shore(rows: ShoreRows, index: number): Shore
   local at, mooring = rows:position(index), rows:mooring(index)
   return {
      id = rows:id(index),
      x = at.x,
      z = at.z,
      mooring = { x = mooring.x, z = mooring.z },
      landmass = rows:landmass(index),
      water = rows:water(index),
   }
end

local function shores(filter: ShoreFilter): { Shore }
   local rows = c3.map.shores(filter)
   local list: { Shore } = {}
   for index = 1, rows.count do
      list[#list + 1] = sea.shore(rows, index)
   end
   return list
end

function sea.think()
   local home = world.landmass(world.home)
   if
      world.starts_moved == mapped_moved
      and #world.opponents == mapped_players
      and home == mapped_home
      and world.seconds - mapped_at < TOPOLOGY_REFRESH_SECONDS
   then
      return
   end
   if mapped_moved ~= world.starts_moved or mapped_home ~= home then
      port_shore = nil
   end
   mapped_at, mapped_moved, mapped_players, mapped_home =
      world.seconds, world.starts_moved, #world.opponents, home
   sea.revision += 1
   table.clear(sea.useful_water)
   table.clear(sea.shores)
   table.clear(sea.across)
   table.clear(sea.recon)
   table.clear(sea.by_land)
   sea.water, sea.coastal, sea.cut, sea.provisional = 0, false, false, false
   sea.landmass = home
   if home == 0 then
      return
   end
   local at = vec.xz(world.home.x, world.home.z)
   local mine = shores { landmass = home, at = at, radius = WIDE, nearest = true, limit = SHORES }
   -- Each water body the home coast touches, by how much of it, and which
   -- of them also touch an enemy's landmass.
   local touched: { [number]: number } = {}
   for _, shore in mine do
      touched[shore.water] = (touched[shore.water] or 0) + 1
   end
   local leads: { [number]: number } = {}
   local unknown_count = 0
   local known_by_slot: { [number]: Point } = {}
   for index, start in world.enemy_starts do
      known_by_slot[world.enemy_slots[index]] = start
   end
   for _, slot in world.opponents do
      local start = known_by_slot[slot]
      if start == nil then
         unknown_count += 1
         continue
      end
      local landmass = world.landmass(start)
      if landmass ~= home and landmass > 0 then
         local theirs = shores {
            landmass = landmass,
            at = vec.xz(start.x, start.z),
            radius = WIDE,
            nearest = true,
            limit = SHORES,
         }
         for _, shore in theirs do
            if touched[shore.water] then
               leads[shore.water] = (leads[shore.water] or 0) + 1
            end
         end
         sea.across[slot] = { slot = slot, start = start, landmass = landmass, shores = theirs }
      else
         sea.by_land[slot] = true
      end
   end
   -- The body that leads to an enemy across it, else the one the coast
   -- touches most: the coast's own sea, which an enemy on the same land
   -- may sail too.
   local best, most = 0, 0
   for water, count in leads do
      if count > most then
         best, most = water, count
      end
   end
   if best == 0 then
      for water, count in touched do
         if count > most then
            best, most = water, count
         end
      end
   end
   if best == 0 then
      return
   end
   sea.water = best
   sea.useful_water[best] = true
   for water in leads do
      sea.useful_water[water] = true
   end
   for _, shore in mine do
      if shore.water == best then
         sea.shores[#sea.shores + 1] = shore
      end
   end
   for slot, across in sea.across do
      local kept = {}
      for _, shore in across.shores do
         if shore.water == best then
            kept[#kept + 1] = shore
         end
      end
      across.shores = kept
      if #kept == 0 then
         sea.across[slot] = nil
      end
   end
   sea.cut = next(sea.across) ~= nil and next(sea.by_land) == nil
   -- Unknown starts are deliberately treated as a provisional coast.  This
   -- enables a bounded port/scout investment on hidden-island maps without
   -- inventing a landing destination or ferry manifest.
   if unknown_count > 0 and next(sea.across) == nil then
      -- A lake with no other shore is not a reason to build a navy.
      local other = shores { water = best, at = at, radius = WIDE, nearest = true, limit = SHORES }
      for _, shore in other do
         if shore.landmass ~= home and shore.landmass > 0 then
            table.insert(sea.recon, shore.mooring)
         end
      end
      sea.provisional = #sea.recon > 0
   end
   sea.coastal = next(sea.across) ~= nil or sea.provisional
   c3.report("sea", {
      water = best,
      shores = #sea.shores,
      across = next(sea.across) ~= nil,
      provisional = sea.provisional,
      unknown = unknown_count,
      cut = sea.cut,
      revision = sea.revision,
   })
end

-- Whether the bot plays at sea at all.
function sea.used(): boolean
   return sea.water ~= 0 and #sea.shores > 0 and sea.coastal
end

-- The home shore on the sea nearest a point.
function sea.nearest(point: Point): Shore?
   local best: Shore?, least = nil, math.huge
   for _, shore in sea.shores do
      local far = world.distance(shore, point)
      if far < least then
         best, least = shore, far
      end
   end
   return best
end

-- Route lengths over the map's cells, from a point, by land or by water;
-- the map does not change, so each is asked for once. Each is a buffer of
-- the whole map: only a few are kept.
local FIELDS_KEPT = 8
local fields: { [string]: buffer } = {}
local field_count = 0
local function field(from: Point, medium: C3ObjectMedium): buffer
   local key = math.floor(from.x) .. "," .. math.floor(from.z) .. ":" .. tostring(medium)
   local known = fields[key]
   if known then
      return known
   end
   if field_count >= FIELDS_KEPT then
      table.clear(fields)
      field_count = 0
   end
   local found = c3.query.distances(vec.xz(from.x, from.z), medium)
   fields[key] = found
   field_count += 1
   return found
end

local function cell(point: Point): number?
   local map = c3.map
   local column = math.floor((point.x - map.origin.x) / map.cell_size)
   local row = math.floor((point.z - map.origin.z) / map.cell_size)
   if column < 0 or row < 0 or column >= map.columns or row >= map.rows then
      return nil
   end
   return row * map.columns + column
end

-- The route from one point to another by land or by water, nil where the
-- medium does not lead there.
function sea.route(from: Point, to: Point, medium: C3ObjectMedium): number?
   local index = cell(to)
   if index == nil then
      return nil
   end
   local length = buffer.readf32(field(from, medium), index * 4)
   return if length >= 0 then length else nil
end

-- How much of the sea lies round a water point, 0 to 1: a mooring in a
-- narrow inlet has land on most sides.
local OPEN_CELLS = 2
function sea.openness(point: Point): number
   local index = cell(point)
   if index == nil then
      return 0
   end
   local map = c3.map
   local column, row = index % map.columns, index // map.columns
   local open, all = 0, 0
   for r = row - OPEN_CELLS, row + OPEN_CELLS do
      for c = column - OPEN_CELLS, column + OPEN_CELLS do
         all += 1
         if c >= 0 and r >= 0 and c < map.columns and r < map.rows then
            local at = r * map.columns + c
            if
               buffer.readu8(map.cells, at) == 1
               and buffer.readi32(map.regions, at * 4) == sea.water
            then
               open += 1
            end
         end
      end
   end
   return open / all
end

-- Where the enemy is met at sea: by the shore of the sea nearest each
-- enemy's start.
local function enemy_waters(): { Point }
   local points: { Point } = {}
   for _, start in world.enemy_starts do
      local rows = c3.map.shores {
         water = sea.water,
         at = vec.xz(start.x, start.z),
         radius = WIDE,
         nearest = true,
         limit = 1,
      }
      if rows.count > 0 then
         local mooring = rows:mooring(1)
         points[#points + 1] = { x = mooring.x, z = mooring.z }
      end
   end
   return points
end

-- A water route counts for this share of a land route: the peasants who
-- build the port and the soldiers who guard it walk, the ships sail.
local WATER_SHARE = 0.5
-- A mooring with less open sea round it than this share counts so many
-- world units longer for each share it lacks.
local OPEN_ENOUGH = 0.5
local CLOSED_COST = 200

-- The home shore for the port: near the base by land, with open sea in
-- front of it, and the shortest sail to the enemy's waters.
function sea.port_shore(): Shore?
   if port_shore then
      return port_shore
   end
   local targets = enemy_waters()
   local best: Shore?, least = nil, math.huge
   -- A sail is as long either way: one field from each enemy's waters
   -- answers every shore, where one from each shore would be a buffer of
   -- the map a shore.
   local sails: { buffer } = {}
   for _, target in targets do
      sails[#sails + 1] = c3.query.distances(vec.xz(target.x, target.z), Enums.ObjectMedium.Water)
   end
   for _, shore in sea.shores do
      local walk = sea.route(world.home, shore, Enums.ObjectMedium.Land)
      local index = cell(shore.mooring)
      if walk and index then
         local sail = 0
         for _, lengths in sails do
            local length = buffer.readf32(lengths, index * 4)
            sail = math.max(sail, if length >= 0 then length else math.huge)
         end
         local closed = math.max(0, OPEN_ENOUGH - sea.openness(shore.mooring)) * CLOSED_COST
         local score = walk + sail * WATER_SHARE + closed
         if score < least then
            best, least = shore, score
         end
      end
   end
   port_shore = best or sea.nearest(world.home)
   local chosen = port_shore
   if chosen then
      c3.report("port-site", {
         shore = chosen.id,
         x = chosen.x,
         z = chosen.z,
         open = math.floor(sea.openness(chosen.mooring) * 100) / 100,
      })
   end
   return port_shore
end

return sea
