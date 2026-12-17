--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The Renaissance mod's tournament maps (Workshop 3398700006), which this
-- addon requires: Tournament, a generator of Classic's steps on the mod's
-- tournament masks, read from the mod, with a mirror step of its own. As
-- the mod does, the mirror runs between two enemies' start points: one
-- half of the map keeps its patterns, the start areas and mines among
-- them, and the other half takes their reflection, so the enemies across
-- it have the same ground. The mod turns a pattern half round where it
-- cannot mirror one; a pattern here is mirrored.
local gen = require "@engine/gen"
local vec = require "@lib/vec"
local steps = require "@classic/steps"
local abs = math.abs

local GENERATOR = "tournament-terrain"
local MIRROR = "tournament-terrain/mirror"
-- Game paths, which the mod's folder holds.
local MASKS = {
   "data/gen/terrainmasks.dlc5/tournament/4pl_mask_tournament_1.tga",
   "data/gen/terrainmasks.dlc5/tournament/4pl_mask_tournament_2.tga",
}
-- The mod seats four at most and tries a mine at more points.
local MAXIMUM_PLAYERS = 4
local MINE_TRIES = 1024
-- Classic's seasons but Mixed, whose slices no mirror keeps.
local LAST_SEASON = 4
-- A reflected start point this near a start point is that point.
local NEAR = 2
-- The cells a pattern keeps from the mirror line, so none meets its reflection.
local AXIS_PADDING = 2

-- The mod's mirror modes: 1 across the vertical line, 2 across the
-- horizontal one, 3 through the centre. Each flips its axes, and a
-- straight pattern stands reflected in its pose: mirrored west to east,
-- then turned.
type Mode = { x: boolean, z: boolean, turn: number, mirror: boolean }
local MODES: { Mode } = {
   { x = true, z = false, turn = 0, mirror = true },
   { x = false, z = true, turn = 180, mirror = true },
   { x = true, z = true, turn = 180, mirror = false },
}

local function reflect(at: vector, mode: number, centre: vector): vector
   local by = MODES[mode]
   return vec.xz(
      if by.x then 2 * centre.x - at.x else at.x,
      if by.z then 2 * centre.z - at.z else at.z
   )
end

local function near(a: vector, b: vector): boolean
   return abs(a.x - b.x) < NEAR and abs(a.z - b.z) < NEAR
end

local function among(points: { vector }, at: vector): boolean
   for _, point in ipairs(points) do
      if near(point, at) then
         return true
      end
   end
   return false
end

-- Whether a mode takes each of the mask's two or four start points to another.
local function can_mirror(points: { vector }, mode: number, centre: vector): boolean
   if mode == 0 or (#points ~= 2 and #points ~= 4) then
      return false
   end
   for _, point in ipairs(points) do
      if not among(points, reflect(point, mode, centre)) then
         return false
      end
   end
   return true
end

-- The mode wanted if it holds, else the first that does, else none.
local function settle(wanted: number, holds: (number) -> boolean): number
   if wanted ~= 0 and holds(wanted) then
      return wanted
   end
   for mode = 1, 3 do
      if holds(mode) then
         return mode
      end
   end
   return 0
end

-- The mode across the longer side between two points, through the centre at a tie.
local function between(a: vector, b: vector): number
   local dx, dz = abs(a.x - b.x), abs(a.z - b.z)
   return if dx > dz then 1 elseif dz > dx then 2 else 3
end

-- The mirror that puts each player across from an enemy, by the teams;
-- else one the seed draws among those the mask's start points allow.
local function mirror_mode(
   spawns: { vector },
   teams: { number },
   points: { vector },
   centre: vector,
   seed: number,
   mask: number
): number
   local count = #spawns
   local function team(player: number): number
      return teams[player] or 0
   end
   local function enemies(a: number, b: number): boolean
      return team(a) == 0 or team(b) == 0 or team(a) ~= team(b)
   end
   -- Every player's reflection is an enemy's start point.
   local function players_mirror(mode: number): boolean
      for player, point in ipairs(spawns) do
         local across, found = reflect(point, mode, centre), false
         for other, at in ipairs(spawns) do
            if other ~= player and (count == 2 or enemies(player, other)) and near(at, across) then
               found = true
            end
         end
         if not found then
            return false
         end
      end
      return true
   end

   local mode = 0
   if count == 2 and enemies(1, 2) then
      mode = settle(between(spawns[1], spawns[2]), players_mirror)
   end
   if mode == 0 and count == 3 then
      for a = 1, count do
         for b = a + 1, count do
            if mode == 0 and enemies(a, b) then
               mode = settle(between(spawns[a], spawns[b]), function(candidate)
                  return near(spawns[b], reflect(spawns[a], candidate, centre))
               end)
            end
         end
      end
   end
   if count == 4 then
      -- Two teams of two: the mirror runs between the teams' centres.
      local first, second = team(1), -1
      local centres: { [number]: vector } = {}
      local sizes: { [number]: number } = {}
      for player, point in ipairs(spawns) do
         local current = team(player)
         if current ~= first and second < 0 then
            second = current
         end
         if current == first or current == second then
            centres[current] = (centres[current] or vector.zero) + point
            sizes[current] = (sizes[current] or 0) + 1
         end
      end
      if first ~= 0 and second > 0 and sizes[first] == 2 and sizes[second] == 2 then
         mode = settle(between(centres[first] / 2, centres[second] / 2), players_mirror)
      end
   end
   if mode ~= 0 and can_mirror(points, mode, centre) then
      return mode
   end

   local value = abs(seed + mask * 17 + count * 31 + #points * 13)
   return settle(value % 3 + 1, function(candidate)
      return can_mirror(points, candidate, centre)
   end)
end

-- A pattern's size and offset as a pose has it. A group may name a
-- pattern the library lacks, which stands nothing: a point.
type Shape = { width: number, height: number, offset: vector }
local POINT: Shape = { width = 0, height = 0, offset = vector.zero }
local posed: { [string]: Shape } = {}
local function pattern(name: string, turn: number, mirror: boolean): Shape
   local key = `{name}/{turn}/{mirror}`
   local found = posed[key]
   if not found then
      local read = gen.pattern(name, turn, mirror)
      found = if read
         then { width = read.width, height = read.height, offset = read.offset }
         else POINT
      posed[key] = found
   end
   return found
end

local function mirror(run: gen.GeneratorRun)
   local state = steps.state(run)
   local points = state.run.terrain.spawns
   if #points == 0 then
      return
   end
   -- The mask's start points sit on whole cells, so their centre is the line's.
   local low, high = points[1], points[1]
   for _, point in ipairs(points) do
      low = vec.xz(math.min(low.x, point.x), math.min(low.z, point.z))
      high = vec.xz(math.max(high.x, point.x), math.max(high.z, point.z))
   end
   local centre = (low + high) / 2
   local spawns, seats = state.spawns, state.seats
   local mask = 0
   for index, file in ipairs(MASKS) do
      if string.find(file, state.run.terrain.mask, 1, true) then
         mask = index - 1
      end
   end
   local mode = mirror_mode(spawns, run.setup.teams, points, centre, state.p.key1, mask)
   if mode == 0 then
      return
   end
   local by = MODES[mode]

   -- Where a point lies against the line: below zero on the west or north.
   local function side(at: vector): number
      return if by.x then at.x - centre.x else at.z - centre.z
   end
   -- The source is the half the mod takes, the west or north, unless a
   -- player's start point mirrors no player's: then that point's half, so
   -- that player keeps the start area it was given.
   local sign = -1
   for _, point in ipairs(spawns) do
      if not among(spawns, reflect(point, mode, centre)) then
         sign = if side(point) < 0 then -1 else 1
      end
   end
   local function inside(at: vector, width: number, height: number): boolean
      return side(at) * sign >= (if by.x then width else height) / 2 + AXIS_PADDING
   end

   -- Classic's steps stand every pattern straight.
   local kept: { steps.Placement } = {}
   for _, placement in ipairs(state.run.placements) do
      local straight = pattern(placement.name, 0, false)
      if inside(placement.at + straight.offset, straight.width, straight.height) then
         kept[#kept + 1] = placement
      end
   end
   local placements = table.clone(kept)
   for _, placement in ipairs(kept) do
      local straight, turned =
         pattern(placement.name, 0, false), pattern(placement.name, by.turn, by.mirror)
      placements[#placements + 1] = {
         name = placement.name,
         at = reflect(placement.at + straight.offset, mode, centre) - turned.offset,
         turn = by.turn,
         mirror = by.mirror,
      }
   end
   state.run.placements = placements

   -- Teammates that share a point on the copied half stand where the seats
   -- across from them reflect.
   if seats then
      for index, point in ipairs(spawns) do
         if side(point) * sign < 0 then
            for other, at in ipairs(spawns) do
               if other ~= index and near(reflect(at, mode, centre), point) then
                  for seat = 1, math.min(#seats[index], #seats[other]) do
                     seats[index][seat] = reflect(seats[other][seat], mode, centre)
                  end
               end
            end
         end
      end
   end
end

-- The mirror needs a shape whose start points mirror: it requires data
-- only the tournament gives, so no other shape is offered beside it.
gen.step { id = MIRROR, reads = { "shape" }, data = { shape = { required = true } }, run = mirror }

-- The tournament is the generator's one shape, so its settings show none.
gen.value("shape", {
   id = "tournament-terrain/tournament",
   label = "@tournament-terrain.shape",
   generators = { GENERATOR },
   data = {
      landmass = { masks = MASKS },
      ["mask-starts"] = { masks = MASKS },
      mines = { tries = MINE_TRIES },
      [MIRROR] = true,
   },
})

-- The mirror follows the last step that stands patterns.
local classic = gen.get "classic" :: gen.GeneratorDefinition
local order = table.clone(classic.steps)
table.insert(order, (table.find(order, "tiles") or error("Classic lays no tiles", 0)), MIRROR)
gen.register {
   id = GENERATOR,
   label = "@tournament-terrain.generator",
   fields = {
      "season",
      { id = "shape", default = "tournament-terrain/tournament" },
      "relief",
      "mines",
      "size",
   },
   steps = order,
   layout = classic.layout,
   limits = {
      { field = "start-points", maximum = MAXIMUM_PLAYERS },
      { field = "season", maximum = LAST_SEASON },
   },
}
