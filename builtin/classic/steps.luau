--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Classic, the map generator: the original's generator scripts on the
-- generator API. What goes where is decided here; every
-- whole-map pass is a `gen` call on a grid, and the script itself only
-- visits what a pass singled out.
local vec = require "@lib/vec"
local gen = require "@engine/gen"
local Presets = require "@vanilla/presets"
type GeneratorSetup = gen.GeneratorSetup
type GeneratedMap = gen.GeneratedMap
type GeneratorConfig = gen.GeneratorConfig
type GeneratorTerrain = gen.GeneratorTerrain
type GeneratorMask = gen.GeneratorMask
local floor, min, max, abs = math.floor, math.min, math.max, math.abs
local readu8, writeu8, readf32, readu32 =
   buffer.readu8, buffer.writeu8, buffer.readf32, buffer.readu32

-- The navigation tags of locked ground and of water.
local TERRAIN_TAG, WATER_TAG = 101, 87
-- The water's level: flat ground stands at zero.
local WATER_LEVEL = -0.5
-- The seasons as the generator numbers them.
local WINTER, DESERT = 2, 4
-- A start point's town stands two cells south of it.
local TOWN = vec.xz(0, 2)
-- How many points a mine is tried at, as the original tries.
local MINE_TRIES = 256
-- The size the original's densities were tuned on.
local REFERENCE_CELLS = 640
-- The peasants a start point gets, as a map's starting set stands them.
local START_PEASANTS = Presets.start_peasants
local PEASANTS_PER_PLAYER, PEASANT_SPACING, PEASANT_JITTER =
   START_PEASANTS.count :: number, START_PEASANTS.spacing :: number, START_PEASANTS.jitter :: number
-- Teammates that share a start: how far apart a team's seats stand, at most
-- and at least, and the open ground a seat's town needs around it.
local SEAT_SPACING, SEAT_SPACING_LEAST, SEAT_ROOM = 38, 26, 7
-- How far round a seat its wood and stone go, and how much of that ground
-- a seat wants its team's, most first: one by the map's edge or a shore
-- has little, so it is taken only where no better seat fits.
local SEAT_GROUND, SEAT_GROUND_SHARES = 20, { 0.8, 0.6, 0.4, 0 }
local PEASANTS = { "peaaus", "peaeng", "peapol", "pearus", "peasco", "peaspa", "peatur", "peaukr" }
-- A point of the map: x east, z south, the centre at zero.
type Point = vector
-- turn and mirror pose the pattern as gen.stamp takes them; Classic stands every pattern straight.
export type Placement = { name: string, at: vector, turn: number?, mirror: boolean? }
type Settings = {
   width: number,
   height: number,
   players: number,
   key0: number,
   key1: number,
   terrain: number,
   relief: number,
   mines: number,
   season: number,
   tiny: boolean,
   -- A shape's own mask files, game paths, in place of its terrain type's;
   -- how many points a mine is tried at.
   masks: { string }?,
   mine_tries: number,
   -- Mixed seasons: season is the map's own, summer, looks the seasons
   -- it mixes, and seasons a season a cell.
   mixed: boolean,
   looks: { number },
   seasons: buffer?,
}
type Group = { choices: { { name: string, frequency: number } }, sum: number }
type Selector = { groups: { [string]: Group }, rng: number }
type Terrain = {
   mask: string,
   pixels: buffer,
   heights: buffer,
   water: buffer,
   navigation: buffer,
   occupied: buffer,
   spawns: { Point },
}

-- The original rounds halves to even.
local function round(value: number): number
   local low = floor(value)
   local rest = value - low
   if rest ~= 0.5 then
      return rest > 0.5 and low + 1 or low
   end
   return low % 2 == 0 and low or low + 1
end

-- Whether a season value mixes the map: its data for the season regions.
local function mixes(season: any): boolean
   local data = season.data
   return data ~= nil and data["season-regions"] ~= nil and data["season-regions"].mix == true
end

-- The settings as the original's generator takes them, from the run's
-- picks: a value's number is the original's, a shape's terrain type or
-- mask files its landmass data, its mines' tries its data for the mines,
-- and a mixed map's seasons every one the generator offers.
local function settings(run: gen.GeneratorRun): Settings
   local setup, picked = run.setup, run.picked
   local landmass, mines = picked.shape.data.landmass, picked.shape.data.mines
   -- A shape whose maps are another field's values takes the picked one's
   -- masks, as an adapter's maps of a Workshop mod do.
   if landmass.from then
      landmass = picked[landmass.from].data.landmass
   end
   local cells = picked.size.value
   local mixed = mixes(picked.season)
   local looks: { number } = {}
   if mixed then
      for _, season in ipairs(run.offered "season") do
         if not mixes(season) then
            looks[#looks + 1] = season.value :: number
         end
      end
   else
      looks[1] = picked.season.value
   end
   return {
      width = cells,
      height = cells,
      players = setup.players,
      key0 = setup.seed_high,
      key1 = setup.seed_low,
      terrain = landmass.terrain or 0,
      masks = landmass.masks,
      relief = picked.relief.value,
      mines = picked.mines.value,
      mine_tries = mines and mines.tries or MINE_TRIES,
      season = if mixed then 0 else looks[1],
      mixed = mixed,
      looks = looks,
      -- The original's Tiny has rules of its own; a size is otherwise only its cells.
      tiny = picked.size.id == "tiny",
   }
end

-- Pattern groups ------------------------------------------------------------
local function selector(config: GeneratorConfig, rng: number): Selector
   local groups: { [string]: Group } = {}
   for _, group in ipairs(config.groups) do
      -- The original keeps the first group of a name.
      if not groups[group.name] then
         local choices, sum = {}, 0
         for index, choice in ipairs(group.choices) do
            choices[index] = { name = choice.pattern, frequency = choice.frequency }
            sum += choice.frequency
         end
         groups[group.name] = { choices = choices, sum = sum }
      end
   end
   return { groups = groups, rng = rng }
end

local function choose(from: Selector, name: string): string
   local group = from.groups[name]
   if not group then
      return ""
   end
   local remaining = gen.random(from.rng) * group.sum
   for _, choice in ipairs(group.choices) do
      if remaining < choice.frequency then
         return choice.name
      end
      remaining -= choice.frequency
   end
   return ""
end

-- A pattern that stood comes up a fifth as often from then on.
local function used(from: Selector, name: string, pattern: string)
   local group = from.groups[name]
   for _, choice in ipairs(group.choices) do
      if choice.name == pattern then
         local frequency = max(choice.frequency * 0.2, 0.0001)
         group.sum += frequency - choice.frequency
         choice.frequency = frequency
         return
      end
   end
   error("the group " .. name .. " has no pattern " .. pattern)
end

-- The mask ------------------------------------------------------------------
-- The most start points a mask is named for: a Workshop mod's masks seat
-- up to sixteen.
local MOST_STARTS = 16

-- How many players a mask file is named for, its name's leading count; nil
-- where it names none.
local function seats(mask: GeneratorMask): number?
   local count = tonumber(string.match(string.lower(mask.name), "^(%d+)pl"))
   return if count and count >= 1 and count <= MOST_STARTS then count else nil
end

-- The most players a terrain type's masks seat; zero where none names a count.
local function most_seats(terrain: GeneratorTerrain): number
   local most = 0
   for _, mask in ipairs(terrain.masks) do
      most = max(most, seats(mask) or 0)
   end
   return most
end

-- The mask files of a terrain type for a player count: those named for
-- the count, else for the next count that has any, and that count.
local function mask_names(terrain: GeneratorTerrain, players: number): ({ GeneratorMask }, number)
   for count = players, MOST_STARTS do
      local names = {}
      for _, mask in ipairs(terrain.masks) do
         if seats(mask) == count then
            names[#names + 1] = mask
         end
      end
      if #names > 0 then
         table.sort(names, function(first, second)
            return string.upper(first.name) < string.upper(second.name)
         end)
         return names, count
      end
   end
   error("no terrain mask of " .. terrain.path .. " seats " .. players .. " players", 0)
end

-- A shape past the terrain types the install has is one of those it has.
local function terrain_type(config: GeneratorConfig, p: Settings, rng: number): GeneratorTerrain
   local index = p.terrain
   if index >= #config.terrain_types then
      index = floor(gen.random(rng) * #config.terrain_types)
   end
   return config.terrain_types[index + 1]
end

-- A mask's image with its start markers taken out, and the markers as
-- points of the map.
type Mask = { name: string, image: buffer, width: number, height: number, spawns: { Point } }

-- count: the players the mask is named for; one named for more than the
-- original's eight keeps that many markers.
local function open_mask(mask: GeneratorMask, p: Settings, count: number): Mask
   local image, width, height = gen.image(mask.file)
   local spawns: { Point } = {}
   for index, marker in ipairs(gen.markers(image, width, height, max(8, count))) do
      spawns[index] = vec.xz(
         -(p.width // 2) + marker.x / width * p.width,
         -(p.height // 2) + marker.z / height * p.height
      )
   end
   return { name = mask.name, image = image, width = width, height = height, spawns = spawns }
end

local function read_mask(terrain: GeneratorTerrain, p: Settings, rng: number): Mask
   local names, count = mask_names(terrain, p.players)
   return open_mask(names[floor(gen.random(rng) * #names) + 1], p, count)
end

-- The shape's mask: one of its own files where it gives them, drawn as a
-- terrain type's are, else one of its terrain type's.
local function shape_mask(config: GeneratorConfig, p: Settings, rng: number): Mask
   local files = p.masks
   if not files then
      return read_mask(terrain_type(config, p, rng), p, rng)
   end
   local masks: { GeneratorMask } = {}
   for index, file in ipairs(files) do
      masks[index] = { name = string.match(file, "([^/]+)%.%a+$") or file, file = file }
   end
   return read_mask({ path = files[1], masks = masks }, p, rng)
end

-- The start points a parameters-only generation gives its players.
local function default_spawns(p: Settings, source: { Point }): { Point }
   local rng = gen.rng()
   local remaining, result = {}, {}
   for point = 1, #source do
      remaining[point] = point
   end
   for player = 0, p.players - 1 do
      gen.seed(rng, p.key1)
      for _ = 1, player + 9 do
         gen.random(rng)
      end
      local pick = floor(gen.random(rng) * #remaining) + 1
      local index = if p.players <= 4
         then player
         elseif player < p.players - 4 then player + 4
         else player - (p.players - 4)
      result[index + 1] = source[remaining[pick]]
      table.remove(remaining, pick)
   end
   return result
end

-- A byte table of a predicate.
local function flags(test: (number) -> boolean): buffer
   local table = buffer.create(256)
   for value = 0, 255 do
      writeu8(table, value, test(value) and 1 or 0)
   end
   return table
end

local function floats(value: (number) -> number): buffer
   local table = buffer.create(256 * 4)
   for index = 0, 255 do
      buffer.writef32(table, index * 4, value(index))
   end
   return table
end

-- The ground's height from a mask pixel's red and blue.
local WATER_DEPTH = floats(function(blue)
   return -1.1 * blue / 255
end)
local WATER_SLOPE = floats(function(red)
   return 1 + red / 255 * 3.5
end)
local GROUND = floats(function(red)
   if red == 255 or red == 191 then
      return 2.964 * red / 255
   end
   if red == 96 or red == 112 then
      return 2.964 / 2.25 * red / 255
   end
   if red == 48 or red == 88 then
      return -2.964 * red / 255
   end
   return 0
end)
local IS_WATER = flags(function(blue)
   return blue == 255
end)
local IS_DRY = flags(function(blue)
   return blue == 0
end)
local IS_WET = flags(function(blue)
   return blue > 0
end)

local function build_terrain(mask: Mask, p: Settings, coast: gen.GeneratorCoast): Terrain
   local width, height = p.width, p.height
   local image, image_width, image_height, spawns = mask.image, mask.width, mask.height, mask.spawns
   if #spawns < p.players then
      error(
         "the terrain mask "
            .. mask.name
            .. " has "
            .. #spawns
            .. " start points for "
            .. p.players
            .. " players",
         0
      )
   end
   local pixels = buffer.create(width * height * 4)
   gen.resample(pixels, width, height, image, image_width, image_height, 4)

   local heights = buffer.create((width + 1) * (height + 1) * 4)
   gen.lookup(heights, width + 1, height + 1, pixels, width, height, 4, 2, WATER_DEPTH, 0)
   gen.lookup(heights, width + 1, height + 1, pixels, width, height, 4, 0, WATER_SLOPE, 2)
   gen.lookup(heights, width + 1, height + 1, pixels, width, height, 4, 0, GROUND, 1)
   gen.smooth(heights, width + 1, height + 1, 0.125, 0.01, 100, 1)

   local water = buffer.create(((width + 1) // 2) * ((height + 1) // 2))
   gen.reduce(water, pixels, width, height, 2, 1, 4, 2)

   -- The sea floor is smoothed wherever water lies within two cells.
   local sea, near = buffer.create(width * height), buffer.create(width * height)
   gen.map_bytes(sea, pixels, width * height, IS_WATER, 4, 2)
   gen.grow(near, sea, width, height, 2)
   gen.smooth(heights, width + 1, height + 1, 0.5 / 0.35, -100, -0.01, 3, near, width)

   local navigation = buffer.create(width * height * 4)
   gen.map_bytes(sea, pixels, width * height, IS_WET, 4, 2)
   gen.lock_terrain(
      navigation,
      heights,
      sea,
      width,
      height,
      WATER_TAG,
      coast.water_height,
      TERRAIN_TAG,
      0.5,
      0.55
   )
   gen.fill_holes(navigation, width * 2, height * 2, TERRAIN_TAG, false)
   gen.fill_holes(navigation, width * 2, height * 2, TERRAIN_TAG, true)

   -- The pattern mask: locked ground, the shore and a border take no pattern.
   local occupied = buffer.create(width * height)
   gen.reduce(occupied, navigation, width * 2, height * 2, 2, 0)
   gen.threshold(occupied, width, height, heights, width + 1, -math.huge, coast.shore_height, 1)
   local border = 3
   for y = 0, height - 1 do
      if y < border or y > height - border then
         buffer.fill(occupied, y * width, 1, width)
      else
         buffer.fill(occupied, y * width, 1, border)
         buffer.fill(occupied, y * width + width - border + 1, 1, border - 1)
      end
   end
   return {
      mask = mask.name,
      pixels = pixels,
      heights = heights,
      water = water,
      navigation = navigation,
      occupied = occupied,
      spawns = spawns,
   }
end

-- Placement -------------------------------------------------------------------
-- stand and reserve take ground for a pattern and around a start point,
-- so a generator built on these parts may take it its own way.
export type Run = {
   p: Settings,
   terrain: Terrain,
   selector: Selector,
   rng: number,
   placements: { Placement },
   stand: (Run, string, vector) -> boolean,
   reserve: (Run, Point, number, number) -> (),
   mine_tries: number,
}

local function stand(run: Run, name: string, at: vector): boolean
   if not gen.stand(run.terrain.occupied, run.p.width, run.p.height, name, at) then
      return false
   end
   run.placements[#run.placements + 1] = { name = name, at = at }
   return true
end

-- The ground of a start point's town.
local function reserve(run: Run, point: Point, radius_x: number, radius_z: number)
   gen.ellipse(run.terrain.occupied, run.p.width, run.p.height, point + TOWN, radius_x, radius_z)
end

local function new_run(p: Settings, terrain: Terrain, from: Selector, rng: number): Run
   return {
      p = p,
      terrain = terrain,
      selector = from,
      rng = rng,
      placements = {},
      stand = stand,
      reserve = reserve,
      mine_tries = p.mine_tries,
   }
end

local function rotate(distance: number, angle: number): (number, number)
   local radians = angle * math.pi / 180
   return math.cos(radians) * distance, -math.sin(radians) * distance
end

-- The ground patterns that tile the whole map, one a 25 cell square.
local function tiled_patterns(p: Settings, from: Selector): { Placement }
   local result: { Placement } = {}
   local group = p.season == DESERT and "desert_tiles" or "tiles"
   for y = 0, p.height // 25 do
      for x = 0, p.width // 25 do
         local name = choose(from, group)
         if name ~= "" then
            result[#result + 1] = {
               name = name,
               at = vec.xz(x * 25 + 12 - p.width // 2 - 1, y * 25 + 12 - p.height // 2 - 1),
            }
            used(from, group, name)
         end
      end
   end
   return result
end

-- How far from its point a mine of a round stands; none past the last round.
local function mine_distance(round_index: number, p: Settings, spawns: number, rng: number): number?
   local ranges = if p.tiny
      then { { 14, 8 }, { 32, 10 }, { 70, 12 }, { 22, 16 } }
      elseif spawns <= 4 then { { 14, 8 }, { 32, 10 }, { 0, 0 }, { 70, 12 }, { 22, 16 } }
      else { { 14, 6 }, { 23, 10 }, { 39, 9 }, { 33, 9 } }
   local range = ranges[round_index + 1]
   if not range then
      return nil
   end
   if range[2] == 0 then
      return range[1]
   end
   return range[1] + gen.random(rng) * range[2]
end

local function setup_mines(
   run: Run,
   point: Point,
   first: number,
   last: number,
   density: number,
   spawns: number
)
   local p, rng = run.p, run.rng
   -- A density outside the original's case leaves its zeroed rounds.
   local rounds = ({ [0] = 3, [1] = 4, [2] = 5 })[density] or 0
   if last > 0 then
      rounds = min(rounds, last)
   end
   local groups = if p.season == DESERT
      then { "desert_mng", "desert_mni", "desert_mnc" }
      else { "mng", "mni", "mnc" }
   for mine_round = first, rounds - 1 do
      local origin = point
      -- Tiny has no room around its starts for the third round: it goes to the corners.
      if mine_round == 2 and spawns <= 4 and p.tiny then
         origin = vec.xz(
            if point.x <= 0 then -p.width // 2 + 24 else p.width // 2 - 24,
            if point.z <= 0 then -p.height // 2 + 24 else p.height // 2 - 24
         )
      end
      for _, group in ipairs(groups) do
         if run.selector.groups[group] then
            for _ = 1, run.mine_tries do
               local name = choose(run.selector, group)
               local distance = mine_distance(mine_round, p, spawns, rng)
               if distance then
                  local angle = gen.random(rng) * 360
                  -- The original stands an empty pattern without a mask and ends the attempts.
                  if name == "" then
                     break
                  end
                  local dx, dz = rotate(distance, angle)
                  if run.stand(run, name, vec.xz(round(origin.x + dx), round(origin.z + dz))) then
                     used(run.selector, group, name)
                     break
                  end
               end
            end
         end
      end
   end
end

-- Whether a pattern of the group stood.
local function place_near(
   run: Run,
   group: string,
   point: Point,
   minimum: number,
   random: number,
   tries: number
): boolean
   if not run.selector.groups[group] then
      return false
   end
   local name = choose(run.selector, group)
   if name == "" then
      return false
   end
   for attempt = 0, tries - 1 do
      local angle = gen.random(run.rng) * 360
      for inner = 0, 2 do
         local distance = minimum + gen.random(run.rng) * random + (attempt + inner) * 0.5
         local dx, dz = rotate(distance, angle)
         if run.stand(run, name, vec.xz(round(point.x + dx), round(point.z + dz))) then
            used(run.selector, group, name)
            return true
         end
      end
   end
   return false
end

-- The wood and stone around a start point, with the ground kept free for its town.
local function starting_resources(run: Run, point: Point)
   local p, rng = run.p, run.rng
   local desert = p.season == DESERT
   local stone = desert and "desert_stones" or "stones"
   local forests = if desert
      then { "desert_forests_medium", "desert_forests_big" }
      else {
         "forests_pinefir_medium",
         "forests_spruce_medium",
         "forests_pine_medium",
         "forests_pinefir_big",
         "forests_spruce_big",
         "forests_pine_big",
         "forests_pine_big_2",
      }
   local function forest(): string
      return forests[floor(gen.random(rng) * #forests) + 1]
   end
   place_near(run, desert and "desert_forests_big" or "stoneforests", point, 5, 3, 128)
   run.reserve(run, point, 12, 15)
   place_near(run, stone, point, 12, 3, 128)
   for _ = 1, 2 do
      place_near(run, forest(), point, 12, 3, 128)
   end
   place_near(run, stone, point, 16, 2, 128)
   place_near(run, forest(), point, 16, 2, 128)
   run.reserve(run, point, 22, 18)
end

-- Random starting points without allies nearby: the original's player at
-- start point n is generator player order[n]. Returns each generator
-- player's point; started is called with each as it is taken.
local function starting_points(run: Run, setup: GeneratorSetup, started: (Point) -> ()): { Point }
   local p, source, occupied, rng = run.p, run.terrain.spawns, run.terrain.occupied, run.rng
   local order = {}
   if p.players > 4 then
      for index = 4, p.players - 1 do
         order[#order + 1] = index
      end
      for index = 0, 3 do
         order[#order + 1] = index
      end
   else
      for index = 0, p.players - 1 do
         order[#order + 1] = index
      end
   end

   -- Every start point first reserves the ground of its player's start option.
   local assigned = setup.assigned and default_spawns(p, source) or nil
   for player = 1, min(#order, #source) do
      local point = if assigned then assigned[order[player] + 1] else source[player]
      for _, circle in ipairs(setup.reservations[order[player] + 1] or {}) do
         gen.circle(occupied, p.width, p.height, point + circle.at, circle.radius)
      end
   end

   local spawns: { Point } = {}
   for player = 1, p.players do
      spawns[player] = vector.zero
   end
   local function assign(player: number, index: number)
      local point = source[index + 1]
      spawns[order[player] + 1] = point
      gen.ellipse(occupied, p.width, p.height, point + TOWN, 5, 7)
      started(point)
   end

   local remaining = {}
   for index = 0, #source - 1 do
      remaining[#remaining + 1] = index
   end
   -- The lobby places allies (C3SpawnAssignment): here every player draws alike.
   for index = 1, #order do
      gen.seed(rng, p.key1)
      for _ = 1, index + 8 do
         gen.random(rng)
      end
      assign(index, table.remove(remaining, floor(gen.random(rng) * #remaining) + 1) :: number)
   end
   return spawns
end

-- Teammates that share a start -------------------------------------------
-- The cell of a point.
local function cell(p: Settings, point: Point): (number, number)
   return min(max(floor(point.x + p.width // 2), 0), p.width - 1),
      min(max(floor(point.z + p.height // 2), 0), p.height - 1)
end

-- Mixed seasons --------------------------------------------------------------
-- How far a slice's width strays from an even share, as a fraction of it.
local SLICE_SPREAD = 0.25
-- How many turns of the slices are tried to keep start points off their borders.
local SLICE_TURNS = 48
-- How wide the noise that bends slice borders is, in cells, and how far it
-- turns a cell's direction at most, in radians.
local BEND_SCALE, BEND = 96, 0.3
-- A landmass with at least this share of the land keeps the slices' split.
local MAINLAND = 0.6

-- A season a cell. The map splits from its centre into one slice a season
-- the generator offers, at most one a player, drawn by the seed where it
-- offers more, each about an even share
-- wide and the turn that keeps the mask's start points farthest from
-- their borders; borders bend with noise. A landmass smaller than the
-- mainland share takes one season, so an island never splits: its start
-- point's slice's, else the one most of it has; one whose start points lie
-- in different slices is land several players share and keeps the split.
-- The sea takes its nearest shore's.
local function mixed_seasons(run: Run): buffer
   local p, terrain = run.p, run.terrain
   -- Its own draws: the rest of the map is drawn as a map of one season draws it.
   local rng = gen.rng()
   gen.seed64(rng, p.key1, p.key0)
   local width, height, count = p.width, p.height, p.width * p.height
   -- The original's sequence runs from -1 to 1: its magnitude, from 0 to 1.
   local function draw(): number
      return abs(gen.random(rng))
   end
   local looks = table.clone(p.looks)
   for index = #looks, 2, -1 do
      local other = min(floor(draw() * index) + 1, index)
      looks[index], looks[other] = looks[other], looks[index]
   end
   -- Mixed mixes: two slices at least, even for one player.
   local slices = min(#looks, max(2, p.players))

   local widths, total = {}, 0
   for index = 1, slices do
      widths[index] = 1 + (draw() * 2 - 1) * SLICE_SPREAD
      total += widths[index]
   end
   local function angle_of(point: Point): number
      return math.atan2(point.z, point.x)
   end
   -- How well a turn suits the start points: slices holding one first, so
   -- every season has a start point's land, then the farthest from a border.
   local function off_border(from: number): number
      local nearest, held = math.huge, {}
      for _, point in ipairs(terrain.spawns) do
         local at = (angle_of(point) - from) % (2 * math.pi)
         local border = 0
         for index = 1, slices do
            local width = widths[index] / total * 2 * math.pi
            nearest = min(nearest, abs(at - border), abs(at - border - width))
            if at >= border and at < border + width then
               held[index] = true
            end
            border += width
         end
      end
      local holding = 0
      for _ in pairs(held) do
         holding += 1
      end
      return holding * 2 * math.pi + nearest
   end
   local turn, best = 0, -1
   local first = draw() * 2 * math.pi
   for index = 0, SLICE_TURNS - 1 do
      local from = first + index / SLICE_TURNS * 2 * math.pi
      local apart = off_border(from)
      if apart > best then
         turn, best = from, apart
      end
   end
   local starts, values = buffer.create(slices * 4), buffer.create(slices)
   for index = 1, slices do
      buffer.writef32(starts, (index - 1) * 4, turn)
      writeu8(values, index - 1, looks[index] + 1)
      turn += widths[index] / total * 2 * math.pi
   end

   local bend = buffer.create(count * 4)
   gen.noise(bend, width, height, p.key0, BEND_SCALE, 3, BEND)
   local slice = buffer.create(count)
   gen.sectors(slice, width, height, starts, slices, values, bend)

   local land = buffer.create(count)
   gen.map_bytes(land, terrain.pixels, count, IS_DRY, 4, 2)
   local dry = 0
   for at = 0, count - 1 do
      dry += readu8(land, at)
   end
   -- A landmass with a start point takes the season of its point's slice,
   -- so each season the slices hold lands someone; the others take the one
   -- most of them has.
   local seeds = buffer.create(#terrain.spawns * 4)
   for index, point in ipairs(terrain.spawns) do
      local x, y = cell(p, point)
      buffer.writeu32(seeds, (index - 1) * 4, y * width + x)
   end
   gen.unify(slice, land, width, height, math.ceil(dry * MAINLAND), seeds, #terrain.spawns)

   -- The sea forgets its slice and takes its nearest shore's, by plain
   -- distance: a coast, its beach and the shallows past it are the land's
   -- own season, as on a map of that season whole. Noisy step costs let
   -- another island's season reach a coast first.
   for at = 0, count - 1 do
      if readu8(land, at) == 0 and dry > 0 then
         writeu8(slice, at, 0)
      end
   end
   gen.spread(slice, width, height)
   local season_of = buffer.create(256)
   for value = 1, 255 do
      writeu8(season_of, value, value - 1)
   end
   local seasons = buffer.create(count)
   gen.map_bytes(seasons, slice, count, season_of)
   return seasons
end

-- The seasons again on the ground as the placed patterns leave it, before
-- any tile is laid: ground a pattern raises from the sea joins its
-- landmass's season, and the sea, beaches and shallows take their nearest
-- shore's, as on a map of that season whole.
local function settle_seasons(run: Run)
   local p, terrain = run.p, run.terrain
   local seasons = p.seasons :: buffer
   local width, height, count = p.width, p.height, p.width * p.height
   local heights = buffer.create(buffer.len(terrain.heights))
   buffer.copy(heights, 0, terrain.heights)
   local navigation = buffer.create(buffer.len(terrain.navigation))
   buffer.copy(navigation, 0, terrain.navigation)
   for _, placement in ipairs(run.placements) do
      gen.stamp(
         heights,
         navigation,
         width,
         height,
         placement.name,
         placement.at,
         placement.turn,
         placement.mirror,
         true
      )
   end
   local grid, land, dry = buffer.create(count), buffer.create(count), 0
   for y = 0, height - 1 do
      for x = 0, width - 1 do
         local at = y * width + x
         writeu8(grid, at, readu8(seasons, at) + 1)
         if
            readf32(heights, (y * (width + 1) + x) * 4) > WATER_LEVEL
            and readf32(heights, ((y + 1) * (width + 1) + x + 1) * 4) > WATER_LEVEL
         then
            writeu8(land, at, 1)
            dry += 1
         end
      end
   end
   local seeds = buffer.create(#terrain.spawns * 4)
   for index, point in ipairs(terrain.spawns) do
      local x, y = cell(p, point)
      buffer.writeu32(seeds, (index - 1) * 4, y * width + x)
   end
   gen.unify(grid, land, width, height, math.ceil(dry * MAINLAND), seeds, #terrain.spawns)
   if dry > 0 then
      for at = 0, count - 1 do
         if readu8(land, at) == 0 then
            writeu8(grid, at, 0)
         end
      end
      gen.spread(grid, width, height)
   end
   local season_of = buffer.create(256)
   for value = 1, 255 do
      writeu8(season_of, value, value - 1)
   end
   gen.map_bytes(seasons, grid, count, season_of)
end

local function season_at(p: Settings, point: Point): number
   local seasons = p.seasons
   if not seasons then
      return p.season
   end
   local x, y = cell(p, point)
   return readu8(seasons, y * p.width + x)
end

-- Calls place with the map's season the one at a point, as a whole map of it would be.
local function at_season(p: Settings, point: Point, place: () -> ())
   local season = p.season
   p.season = season_at(p, point)
   place()
   p.season = season
end

type Circle = { at: vector, radius: number }

-- Whether a circle round a point lies on the reached ground.
local function reached(p: Settings, reach: buffer, at: Point, radius: number): boolean
   local cx, cy = cell(p, at)
   local cells = math.ceil(radius)
   for dy = -cells, cells do
      for dx = -cells, cells do
         if dx * dx + dy * dy <= radius * radius then
            local x, y = cx + dx, cy + dy
            if
               x < 0
               or y < 0
               or x >= p.width
               or y >= p.height
               or readu8(reach, y * p.width + x) ~= 2
            then
               return false
            end
         end
      end
   end
   return true
end

-- Whether a seat's town and what its team's start options keep free
-- round it lie on the reached ground, with ground for its wood and stone.
local function roomy(
   p: Settings,
   reach: buffer,
   seat: Point,
   circles: { Circle },
   share: number
): boolean
   if not reached(p, reach, seat + TOWN, SEAT_ROOM) then
      return false
   end
   local cx, cy = cell(p, seat)
   local open, all = 0, 0
   for dy = -SEAT_GROUND, SEAT_GROUND, 2 do
      for dx = -SEAT_GROUND, SEAT_GROUND, 2 do
         if dx * dx + dy * dy <= SEAT_GROUND * SEAT_GROUND then
            all += 1
            local x, y = cx + dx, cy + dy
            if
               x >= 0
               and y >= 0
               and x < p.width
               and y < p.height
               and readu8(reach, y * p.width + x) == 2
            then
               open += 1
            end
         end
      end
   end
   if open < all * share then
      return false
   end
   for _, circle in ipairs(circles) do
      if not reached(p, reach, seat + circle.at, circle.radius) then
         return false
      end
   end
   return true
end

local function apart(seat: Point, taken: { Point }, spacing: number): boolean
   for _, other in ipairs(taken) do
      if vec.dist(seat, other) < spacing then
         return false
      end
   end
   return true
end

-- The ground a point's team reaches: what no pattern mask takes,
-- connected to the free cell nearest the point, marked 2.
local function reach_of(run: Run, point: Point): buffer
   local p = run.p
   local reach = buffer.create(p.width * p.height)
   buffer.copy(reach, 0, run.terrain.occupied)
   local px, py = cell(p, point)
   for radius = 0, 24 do
      for dy = -radius, radius do
         for dx = -radius, radius do
            local x, y = px + dx, py + dy
            if
               max(abs(dx), abs(dy)) == radius
               and x >= 0
               and y >= 0
               and x < p.width
               and y < p.height
               and readu8(reach, y * p.width + x) == 0
            then
               gen.flood(reach, p.width, p.height, x, y, 2)
               return reach
            end
         end
      end
   end
   return reach
end

-- A team's seats on its point's ground: a ring round the point, or round
-- a point between it and the middle of its ground where that does not
-- fit, as wide as the team needs, its seats as far apart as the ground
-- allows; else the nearest free places that keep apart.
local function team_seats(
   run: Run,
   point: Point,
   count: number,
   taken: { Point },
   rivals: { Point },
   circles: { Circle }
): { Point }
   local p = run.p
   local reach = reach_of(run, point)
   -- Seats first keep as far apart as what their start options place
   -- round them reaches, and at the least keep those places from
   -- overlapping.
   local extent = SEAT_ROOM
   for _, circle in ipairs(circles) do
      extent = max(extent, vector.magnitude(circle.at) + circle.radius)
   end
   local function clear(seat: Point, placed: { Point }): boolean
      for _, other in ipairs(placed) do
         if vec.dist(seat, other) < extent * 2 then
            for _, mine in ipairs(circles) do
               for _, theirs in ipairs(circles) do
                  if vec.dist(seat + mine.at, other + theirs.at) < mine.radius + theirs.radius then
                     return false
                  end
               end
            end
         end
      end
      return true
   end
   -- A seat stands nearer its own point than any other team's.
   local share = SEAT_GROUND_SHARES[1]
   local function fits(seat: Point, spacing: number, placed: { Point }): boolean
      if
         not apart(seat, taken, spacing)
         or not apart(seat, placed, SEAT_SPACING_LEAST)
         or not roomy(p, reach, seat, circles, share)
         or not clear(seat, placed)
      then
         return false
      end
      for _, rival in ipairs(rivals) do
         if vec.dist(seat, rival) < vec.dist(seat, point) + SEAT_SPACING_LEAST then
            return false
         end
      end
      return true
   end
   local away = vector.zero
   local nearest = math.huge
   for _, rival in ipairs(rivals) do
      if vec.dist(rival, point) < nearest then
         nearest = vec.dist(rival, point)
         away = vector.normalize(point - rival)
      end
   end
   local sum, cells = vector.zero, 0
   for y = 0, p.height - 1, 2 do
      for x = 0, p.width - 1, 2 do
         if readu8(reach, y * p.width + x) == 2 then
            local at = vec.xz(x - p.width // 2 + 0.5, y - p.height // 2 + 0.5)
            if vec.dist(at, point) < SEAT_SPACING * 2 then
               sum += at
               cells += 1
            end
         end
      end
   end
   local middle = if cells > 0 then sum / cells else point
   local turn = gen.random(run.rng) * math.pi * 2
   -- Rings first, each with the most ground a seat may want.
   for _, wanted in ipairs(SEAT_GROUND_SHARES) do
      share = wanted
      local spacing = max(SEAT_SPACING, extent * 2 + 2)
      while spacing >= SEAT_SPACING_LEAST do
         local radius = spacing / (2 * math.sin(math.pi / count))
         -- Round the point, else nearer the middle of its ground or farther from the nearest other team.
         local centres = {}
         for step = 0, 4 do
            centres[#centres + 1] = point + (middle - point) * (step / 4)
         end
         for step = 1, 4 do
            centres[#centres + 1] = point + away * (radius * step / 4)
         end
         for _, centre in ipairs(centres) do
            for rotation = 0, 11 do
               local seats = {}
               for member = 1, count do
                  local angle = turn
                     + rotation * math.pi / 6 / count
                     + (member - 1) * 2 * math.pi / count
                  local seat = vec.xz(
                     round(centre.x + math.cos(angle) * radius),
                     round(centre.z + math.sin(angle) * radius)
                  )
                  if not fits(seat, spacing, seats) then
                     break
                  end
                  seats[member] = seat
               end
               if #seats == count then
                  return seats
               end
            end
         end
         spacing -= 4
      end
   end
   -- No ring fits: the nearest free places that keep apart.
   for _, wanted in ipairs(SEAT_GROUND_SHARES) do
      share = wanted
      local candidates = {}
      for y = 0, p.height - 1, 3 do
         for x = 0, p.width - 1, 3 do
            local seat = vec.xz(x - p.width // 2, y - p.height // 2)
            if readu8(reach, y * p.width + x) == 2 and fits(seat, SEAT_SPACING_LEAST, {}) then
               candidates[#candidates + 1] = seat
            end
         end
      end
      table.sort(candidates, function(first, second)
         return vec.dist(first, point) < vec.dist(second, point)
      end)
      local seats = {}
      for _, seat in ipairs(candidates) do
         if fits(seat, SEAT_SPACING_LEAST, seats) then
            seats[#seats + 1] = seat
         end
         if #seats == count then
            return seats
         end
      end
   end
   return gen.fail("ui.map.limit.team_room", { count = tostring(count) })
end

-- The wood, stone and first mines round every seat of teams that share
-- starts: each step of starting_resources for every seat before the next,
-- so no seat's ground takes a teammate's.
local function shared_resources(run: Run, seats: { Point }, mined: (Point) -> ())
   local desert = run.p.season == DESERT
   local stone = desert and "desert_stones" or "stones"
   local forests = if desert
      then { "desert_forests_medium", "desert_forests_big" }
      else {
         "forests_pinefir_medium",
         "forests_spruce_medium",
         "forests_pine_medium",
         "forests_pinefir_big",
         "forests_spruce_big",
         "forests_pine_big",
         "forests_pine_big_2",
      }
   local function forest(): string
      return forests[floor(gen.random(run.rng) * #forests) + 1]
   end
   -- Whether a seat has wood or stone it reaches from its town.
   local stood: { [number]: boolean } = {}
   local function stand_near(
      group: string,
      index: number,
      minimum: number,
      random: number,
      tries: number
   )
      if
         place_near(run, group, seats[index], minimum, random, tries)
         and vec.dist(run.placements[#run.placements].at, seats[index]) < 30
      then
         stood[index] = true
      end
   end
   local function near(group: string, index: number, minimum: number, random: number)
      stand_near(group, index, minimum, random, 128)
   end
   -- The first mines, as the original places them before the wood and stone.
   for _, seat in ipairs(seats) do
      mined(seat)
   end
   -- A seat whose first mine of a kind found no ground takes one farther out.
   for _, group in
      ipairs(
         if desert then { "desert_mng", "desert_mni", "desert_mnc" } else { "mng", "mni", "mnc" }
      )
   do
      local names: { [string]: boolean } = {}
      for _, choice in
         ipairs(run.selector.groups[group] and run.selector.groups[group].choices or {})
      do
         names[choice.name] = true
      end
      for _, seat in ipairs(seats) do
         local found = false
         for _, placement in ipairs(run.placements) do
            if names[placement.name] and vec.dist(placement.at, seat) < 30 then
               found = true
               break
            end
         end
         for _ = 1, 12 do
            if found then
               break
            end
            found = place_near(run, group, seat, 8, 22, 48)
         end
      end
   end
   for index in ipairs(seats) do
      near(desert and "desert_forests_big" or "stoneforests", index, 5, 3)
   end
   for _, seat in ipairs(seats) do
      run.reserve(run, seat, 12, 15)
   end
   for index in ipairs(seats) do
      near(stone, index, 12, 3)
   end
   for _ = 1, 2 do
      for index in ipairs(seats) do
         near(forest(), index, 12, 3)
      end
   end
   for index in ipairs(seats) do
      near(stone, index, 16, 2)
   end
   for index in ipairs(seats) do
      near(forest(), index, 16, 2)
   end
   -- Crowded ground can leave a seat without any: smaller patterns, tried anew.
   local small = if desert
      then { "desert_forests_small", stone }
      else { "forests_pinefir_small", "forests_pine_small", stone }
   for index in ipairs(seats) do
      for attempt = 1, 16 do
         if stood[index] then
            break
         end
         stand_near(small[(attempt - 1) % #small + 1], index, 6, 16, 16)
      end
   end
   for _, seat in ipairs(seats) do
      run.reserve(run, seat, 22, 18)
   end
end

-- Each team on a start point of its own, its players seated together
-- round it: the start points and each point's seats, in order.
local function shared_starting_points(
   run: Run,
   setup: GeneratorSetup,
   mined: (Point) -> ()
): ({ Point }, { { Point } })
   local p, source, rng = run.p, run.terrain.spawns, run.rng
   local spawns: { Point }
   if setup.assigned then
      spawns = default_spawns(p, source)
   else
      spawns = {}
      local remaining = {}
      for index = 1, #source do
         remaining[index] = index
      end
      for player = 1, p.players do
         gen.seed(rng, p.key1)
         for _ = 1, player + 8 do
            gen.random(rng)
         end
         spawns[player] =
            source[table.remove(remaining, floor(gen.random(rng) * #remaining) + 1) :: number]
      end
   end

   -- Larger teams take their ground first; every other point keeps its own.
   local order = {}
   for point = 1, p.players do
      order[point] = point
   end
   table.sort(order, function(first, second)
      local a, b = setup.seated[first] or 1, setup.seated[second] or 1
      return if a ~= b then a > b else first < second
   end)
   -- What each point's seats' start options keep free, the seats in order.
   local first_seat: { number } = {}
   local seat_index = 1
   for point = 1, p.players do
      first_seat[point] = seat_index
      seat_index += max(setup.seated[point] or 1, 1)
   end
   local seats: { { Point } } = {}
   local taken: { Point } = {}
   for _, spawn in ipairs(spawns) do
      taken[#taken + 1] = spawn
   end
   for _, point in ipairs(order) do
      local count = max(setup.seated[point] or 1, 1)
      if count == 1 then
         seats[point] = { spawns[point] }
      else
         local others, circles = {}, {}
         for _, other in ipairs(taken) do
            if other ~= spawns[point] then
               others[#others + 1] = other
            end
         end
         for seat = first_seat[point], first_seat[point] + count - 1 do
            for _, circle in ipairs(setup.reservations[seat] or {}) do
               circles[#circles + 1] = circle
            end
         end
         local rivals = {}
         for other = 1, p.players do
            if other ~= point then
               rivals[#rivals + 1] = spawns[other]
            end
         end
         seats[point] = team_seats(run, spawns[point], count, others, rivals, circles)
         for _, seat in ipairs(seats[point]) do
            taken[#taken + 1] = seat
         end
      end
   end

   local occupied = run.terrain.occupied
   local index = 0
   for point = 1, p.players do
      for _, seat in ipairs(seats[point]) do
         index += 1
         for _, circle in ipairs(setup.reservations[index] or {}) do
            gen.circle(occupied, p.width, p.height, seat + circle.at, circle.radius)
         end
      end
   end
   for point = 1, p.players do
      for _, seat in ipairs(seats[point]) do
         gen.ellipse(occupied, p.width, p.height, seat + TOWN, 5, 7)
      end
   end
   local all = {}
   for point = 1, p.players do
      for _, seat in ipairs(seats[point]) do
         all[#all + 1] = seat
      end
   end
   if p.seasons then
      -- Each season's seats take its wood and stone together.
      local by: { [number]: { Point } } = {}
      for _, seat in ipairs(all) do
         local season = season_at(p, seat)
         by[season] = by[season] or {}
         table.insert(by[season], seat)
      end
      for season = 0, DESERT do
         local group = by[season]
         if group then
            at_season(p, group[1], function()
               shared_resources(run, group, mined)
            end)
         end
      end
   else
      shared_resources(run, all, mined)
   end
   return spawns, seats
end

-- As many patterns of a group as its frequency gives the map's area, each
-- tried at random points.
local function scatter(run: Run, group: string, frequency: number)
   local p = run.p
   if not run.selector.groups[group] then
      return
   end
   local area = p.width * p.height * frequency
   local needed = floor(area)
   if needed == 0 and frequency > 0 then
      needed = round(area)
   end
   -- A larger map gets fewer tries a pattern, so the time stays in bounds.
   local scale = 320 * 320 / (p.width * p.height)
   if scale < 1 then
      scale *= 0.65
   end
   local tries = floor(256 * scale)
   for _ = 1, needed do
      local name = choose(run.selector, group)
      if name ~= "" then
         local at = gen.scatter(run.terrain.occupied, p.width, p.height, name, tries, run.rng)
         if at then
            used(run.selector, group, name)
            run.placements[#run.placements + 1] = { name = name, at = at }
         end
      end
   end
end

-- Plateaus, mountains and hills a cell, by relief.
local RELIEFS = {
   { 0.000010, 0.000020, 0.000075 },
   { 0.000020, 0.000002, 0.000125 },
   { 0.000075, 0.000075, 0.000030 },
   { 0.000055, 0.000120, 0.000050 },
   { 0.000090, 0.000035, 0.000035 },
}
local PERFECT_PLAIN = 6

-- A pattern group and how often it stands a cell, in placing order.
type Groups = { { any } }

local function relief_groups(p: Settings, large: number, huge: number): Groups
   local flat = p.relief == PERFECT_PLAIN
   local relief = RELIEFS[flat and 1 or p.relief + 1]
   local plateau, mountains, hills = relief[1] * large, relief[2] * large, relief[3] * large
   if flat then
      plateau, mountains, hills = 0, 0, 0
   end
   local plain_huge = (flat and 0 or 0.0001 / 2) * huge
   local third = plateau / 3
   return if p.season == DESERT
      then {
         { "desert_mountains", mountains },
         { "desert_plateau_big", third },
         { "desert_plain_big", plain_huge },
         { "desert_plateau", third },
         { "desert_plateau_small", third },
      }
      else {
         { "mountains", mountains },
         { "plateau_big", third },
         { "plain_huge", plain_huge },
         { "ravine_big", plateau / 1.5 },
         { "plateau", third },
         { "plateau_small", third },
         { "hills_dark", hills / 2 },
         { "hills_light", hills / 2 },
      }
end

local function forest_groups(p: Settings, small: number, mid: number, large: number): Groups
   local forest_big, forest_mid, forest_small = 0.0009 * small, 0.0009 * mid, 0.00054 * large
   local stone1, stone2 = 0.00016 * small, 0.00012 * small
   local plain = p.relief == PERFECT_PLAIN and 0 or 0.0001 / 2
   local plain_small, plain_mid, plain_large = plain * 6 * small, plain * 2 * mid, plain * large
   if p.season == DESERT then
      forest_big, forest_mid, forest_small = forest_big / 2, forest_mid / 2, forest_small / 2
      return {
         { "desert_forests_big", forest_big / 4 },
         { "desert_forests_medium", forest_big / 4 },
         { "desert_stones", stone1 },
         { "desert_lake", plain * 35 },
         { "desert_plain_big", plain_large },
         { "desert_plain_medium", plain_mid },
         { "desert_forests_big", forest_mid / 6 },
         { "desert_forests_medium", forest_mid / 6 },
         { "desert_forests_unique", forest_mid / 6 },
         { "desert_stones", stone2 },
         { "desert_plain_big", plain_large },
         { "desert_plain_medium", plain_mid },
         { "desert_forests_small", forest_small / 2 },
         { "desert_plain_small", plain_small },
         { "desert_forests_big", forest_big / 8 },
         { "desert_forests_medium", forest_big / 8 },
      }
   end
   return {
      { "forests_pinefir_big", forest_big / 8 },
      { "forests_spruce_big", forest_big / 8 },
      { "forests_pine_big", forest_big / 8 },
      { "forests_pine_big_2", forest_big / 8 },
      { "stones", stone1 },
      { "plain_big", plain_large },
      { "plain_medium", plain_mid },
      { "forests_spruce_medium", forest_mid / 6 },
      { "forests_pinefir_medium", forest_mid / 6 },
      { "forests_pine_medium", forest_mid / 6 },
      { "stones", stone2 },
      { "plain_big", plain_large },
      { "plain_medium", plain_mid },
      { "forests_pinefir_small", forest_small / 4 },
      { "forests_pine_small", forest_small / 4 },
      { "swamp_big", plain_large },
      { "swamp_medium", plain_mid },
      { "swamp_small", plain_small },
      { "lake_big", 0 },
      { "lake_small", 0 },
      { "plain_small", plain_small },
   }
end

-- Tiles -----------------------------------------------------------------------
local tile_names: { string }?
local tile_indices: { [string]: number } = {}
local bitmaps: { low: buffer, high: buffer, width: number, height: number }?

local function tile(name: string): number?
   if not tile_names then
      local names = gen.tiles()
      tile_names = names
      for index, tile_name in ipairs(names) do
         tile_indices[tile_name] = index - 1
      end
   end
   return tile_indices[name]
end

-- A tile bitmap as a grid of tiles, rows from the map's north; zero where
-- a pixel names none.
local function tile_bitmap(file: string, valid: buffer): (buffer, number, number)
   local image, width, height = gen.image(file)
   local flipped = buffer.create(width * height)
   gen.map_bytes(flipped, image, width * height, valid, 4, 0)
   local grid = buffer.create(width * height)
   for y = 0, height - 1 do
      buffer.copy(grid, y * width, flipped, (height - 1 - y) * width, width)
   end
   return grid, width, height
end

local function tile_bitmaps(
   config: GeneratorConfig
): { low: buffer, high: buffer, width: number, height: number }
   if bitmaps then
      return bitmaps
   end
   tile ""
   local count = #(tile_names :: { string })
   local valid = buffer.create(256)
   for red = 0, 255 do
      writeu8(valid, red, red // 2 < count and red // 2 or 0)
   end
   local low, width, height = tile_bitmap(config.low_tiles, valid)
   local high, high_width, high_height = tile_bitmap(config.high_tiles, valid)
   if width ~= high_width or height ~= high_height then
      error("the low and high ground tile bitmaps differ in size", 0)
   end
   local loaded = { low = low, high = high, width = width, height = height }
   bitmaps = loaded
   return loaded
end

-- The original paints the shores and the locked slopes by the way they face.
local function paint_slopes(
   points: buffer,
   stride: number,
   padding: number,
   terrain: Terrain,
   p: Settings,
   coast: gen.GeneratorCoast
)
   local width, height, heights = p.width, p.height, terrain.heights
   local columns = width + 1
   local found, count = gen.find_slopes(heights, columns, height + 1, 0.01)
   for index = 0, count - 1 do
      local at = readu32(found, index * 4)
      local x, y = at % columns, at // columns
      local current = readf32(heights, at * 4)
      local dx = readf32(heights, (y * columns + max(x - 1, 0)) * 4)
         - readf32(heights, (y * columns + min(x + 1, width)) * 4)
      local dz = readf32(heights, (max(y - 1, 0) * columns + x) * 4)
         - readf32(heights, (min(y + 1, height) * columns + x) * 4)
      local angle = math.atan2(dz, dx) * 180 / math.pi
      local name: string?
      if
         readu8(terrain.pixels, (min(y, height - 1) * width + min(x, width - 1)) * 4 + 2) > 0
         and current < coast.shore_height
      then
         -- The coast's sector of the way the ground falls, from east round;
         -- the last takes every facing past the others.
         local facing, sector = angle + 180, 8
         for slice = 0, 6 do
            if facing >= slice * 45 - 22.5 and facing < (slice + 1) * 45 - 22.5 then
               sector = slice + 1
               break
            end
         end
         name = coast.tiles[sector]
      elseif
         x == width
         or y == height
         or readu8(
               terrain.navigation,
               min(y * 2, height * 2 - 1) * width * 2 + min(x * 2, width * 2 - 1)
            )
            ~= 0
      then
         if angle >= 120 and angle <= 170 then
            name = "rock7"
         elseif angle > 67.5 and angle <= 135 then
            name = "rock1"
         elseif angle < -135 or angle > 170 then
            name = "rock3"
         else
            name = "rock4"
         end
         local level = abs(current)
         if level > 2.7 then
            name = "rock8"
         elseif level > 2.4 then
            name = "rock4"
         elseif level < 0.1 then
            name = nil
         end
      end
      local painted = name and tile(name)
      if painted then
         writeu8(points, (padding + y) * stride + padding + x, painted)
      end
   end
end

local function build_tiles(
   config: GeneratorConfig,
   tiled: { Placement },
   placements: { Placement },
   terrain: Terrain,
   p: Settings
): buffer
   local width, height = p.width, p.height
   local extent = 1
   local seen: { [string]: boolean } = {}
   for _, list in ipairs { tiled, placements } do
      for _, placement in ipairs(list) do
         if not seen[placement.name] then
            seen[placement.name] = true
            local pattern = gen.pattern(placement.name)
            if pattern and pattern.tiles then
               extent = max(extent, pattern.width, pattern.height)
            end
         end
      end
   end

   -- The patterns stamp on the map with a margin, so one at the edge needs no clipping.
   local padding = extent + 1
   local padded_width, padded_height = width + padding * 2, height + padding * 2
   local stride, inner = padded_width + 1, padding * (padded_width + 1) + padding
   local cells = buffer.create(padded_width * padded_height * 4)
   for _, placement in ipairs(tiled) do
      gen.stamp_tiles(
         cells,
         padded_width,
         padded_height,
         placement.name,
         placement.at,
         placement.turn,
         placement.mirror
      )
   end
   local points = buffer.create(stride * (padded_height + 1))
   gen.tile_points(points, cells, padded_width, padded_height)
   paint_slopes(points, stride, padding, terrain, p, config.coast)

   local smoothed = buffer.create((width + 1) * (height + 1))
   gen.copy(smoothed, width + 1, 0, points, stride, inner, width, height, 1)
   local rng = gen.rng()
   gen.seed64(rng, p.key0, p.key1)
   gen.smooth_tiles(smoothed, width, height, rng)
   gen.copy(points, stride, inner, smoothed, width + 1, 0, width, height, 1)

   -- What no pattern painted takes the tile bitmaps' ground, low or high.
   local ground = tile_bitmaps(config)
   gen.choose(
      points,
      stride,
      inner,
      terrain.heights,
      width + 1,
      min(width, ground.width) + 1,
      min(height, ground.height) + 1,
      0.1,
      ground.low,
      ground.high,
      ground.width,
      ground.height
   )

   gen.tile_cells(cells, points, padded_width, padded_height)
   for _, placement in ipairs(placements) do
      gen.stamp_tiles(
         cells,
         padded_width,
         padded_height,
         placement.name,
         placement.at,
         placement.turn,
         placement.mirror
      )
   end
   local tiles = buffer.create(width * height * 4)
   gen.copy(
      tiles,
      width,
      0,
      cells,
      padded_width,
      padding * padded_width + padding,
      width,
      height,
      4
   )
   if p.seasons then
      gen.season_tiles(tiles, terrain.heights, width, height, DESERT, p.seasons)
   else
      gen.season_tiles(tiles, terrain.heights, width, height, p.season)
   end
   return tiles
end

-- The mark scatter_by_season sets on cells of other seasons, and the table taking it off.
local BLOCKED = 255
local UNBLOCK = buffer.create(256)
for value = 0, 255 do
   writeu8(UNBLOCK, value, if value == BLOCKED then 0 else value)
end

-- Scatters the desert's groups over only its cells and the others' over
-- the rest: every other cell counts as taken until they stand.
local function scatter_by_season(run: Run, groups: (Settings) -> Groups)
   local p, occupied, seasons = run.p, run.terrain.occupied, run.p.seasons :: buffer
   local count, season = p.width * p.height, p.season
   for _, desert in ipairs { false, true } do
      gen.occupy(occupied, seasons, count, DESERT, not desert, BLOCKED)
      p.season = if desert then DESERT else season
      for _, group in ipairs(groups(p)) do
         scatter(run, group[1], group[2])
      end
      gen.map_bytes(occupied, occupied, count, UNBLOCK)
   end
   p.season = season
end

-- The generator -------------------------------------------------------------
-- How much room the map has for patterns of each size, against the
-- reference map's: the densities scale by it.
local function densities(run: Run): (number, number, number, number)
   local occupied, width, height, rng = run.terrain.occupied, run.p.width, run.p.height, run.rng
   local small = gen.free_squares(occupied, width, height, 12, 32000, 4, rng) / 340
   local mid = gen.free_squares(occupied, width, height, 16, 32000, 4, rng) / 182
   local large = gen.free_squares(occupied, width, height, 24, 32000, 4, rng) / 74
   local huge = gen.free_squares(occupied, width, height, 29, 32000, 4, rng) / 55
   if width ~= REFERENCE_CELLS or height ~= REFERENCE_CELLS then
      local modifier = REFERENCE_CELLS / ((width + height) / 2)
      small, mid, large, huge = small * modifier, mid * modifier, large * modifier, huge * modifier
   end
   return small, mid, large, huge
end

-- The steps -----------------------------------------------------------------
-- What Classic's steps share through a run: the settings, the
-- original's data, its random sequence and pattern groups, and what each
-- step leaves for the next.
export type Base = {
   p: Settings,
   config: GeneratorConfig,
   rng: number,
   from: Selector,
   tiled: { Placement },
   run: Run,
   spawns: { Point },
   seats: { { Point } }?,
   mined: { Point },
   small: number,
   mid: number,
   large: number,
   huge: number,
   tiles: buffer,
}

-- Classic's state of a run, made by the first of its steps that runs.
local function base(run: gen.GeneratorRun): Base
   local found = run.classic
   if found then
      return found
   end
   local config = gen.config()
   local rng = gen.rng()
   local made =
      { p = settings(run), config = config, rng = rng, from = selector(config, rng) } :: any
   run.classic = made
   return made
end

-- A size of free square a pattern table counts a rate on, by its name.
local function density(state: Base, size: string): number
   if size == "small" then
      return state.small
   end
   if size == "mid" then
      return state.mid
   end
   if size == "large" then
      return state.large
   end
   if size == "huge" then
      return state.huge
   end
   error(`no free square size '{size}'`, 0)
end

-- A value's pattern table for the ground under way and the relief, as
-- groups and frequencies; nil where it gives none and Classic's stand.
local function table_groups(state: Base, data: any, p: Settings): Groups?
   local ground = data and data[if p.season == DESERT then "desert" else "temperate"]
   local rows = ground and ground[p.relief]
   if not rows then
      return nil
   end
   local groups: Groups = {}
   for index, row in ipairs(rows) do
      groups[index] = { row[1], row[3] * density(state, row[2]) }
   end
   return groups
end

-- Scatters a set of groups over the map, each season's ground its own where seasons vary.
local function scatter_groups(state: Base, groups: (Settings) -> Groups)
   local p, run = state.p, state.run
   if p.seasons then
      scatter_by_season(run, groups)
   else
      for _, group in ipairs(groups(p)) do
         scatter(run, group[1], group[2])
      end
   end
end

-- A start point's wood and stone as a value's placements give them: each
-- a pattern group or a list to draw one from, its distance, spread and
-- count, or the town's ground to keep free.
local function place_start(run: Run, point: Point, placements: { any })
   for _, place in ipairs(placements) do
      if place.reserve then
         run.reserve(run, point, place.reserve[1], place.reserve[2])
      else
         for _ = 1, place.count or 1 do
            local group = place.group
            if place.pick then
               group = place.pick[floor(gen.random(run.rng) * #place.pick) + 1]
            end
            place_near(run, group, point, place.distance, place.spread, 128)
         end
      end
   end
end

-- A value's start placements for a point's ground, else nil.
local function start_placements(data: any, p: Settings): { any }?
   return data and data[if p.season == DESERT then "desert" else "temperate"]
end

-- Every base step reads the fields the original's generator takes whole.
-- The start areas and the pattern steps take a forest type's tables too,
-- where the generator shows the forests field; without it they stand the
-- original's own.
local FIELDS = { "shape", "size", "relief", "mines", "season" }
local function reads(): { string }
   return table.clone(FIELDS)
end

local steps: { gen.StepDefinition } = {
   {
      id = "tiled-patterns",
      reads = reads(),
      run = function(run)
         local state = base(run)
         gen.seed(state.rng, state.p.key1)
         gen.random(state.rng)
         state.tiled = tiled_patterns(state.p, state.from)
      end,
   },
   {
      id = "landmass",
      reads = reads(),
      data = { shape = { required = true } },
      run = function(run)
         local state = base(run)
         local p, rng = state.p, state.rng
         gen.seed(rng, p.key1)
         state.run = new_run(
            p,
            build_terrain(shape_mask(state.config, p, rng), p, state.config.coast),
            state.from,
            rng
         )
      end,
   },
   {
      id = "season-regions",
      reads = reads(),
      run = function(run)
         local state = base(run)
         if state.p.mixed then
            state.p.seasons = mixed_seasons(state.run)
         end
      end,
   },
   {
      id = "start-areas",
      reads = reads(),
      run = function(run)
         local state = base(run)
         local p, r = state.p, state.run
         local placements = run.data "forests"
         local density_of = p.mines
         local source = r.terrain.spawns
         local function first_mines(point: Point)
            at_season(p, point, function()
               setup_mines(r, point, 0, 1, density_of, #source)
            end)
         end
         local function resourced(point: Point)
            at_season(p, point, function()
               local own = start_placements(placements, p)
               if own then
                  place_start(r, point, own)
               else
                  starting_resources(r, point)
               end
            end)
         end
         local spawns: { Point }
         local seats: { { Point } }? = nil
         if #run.setup.seated > 0 then
            spawns, seats = shared_starting_points(r, run.setup, first_mines)
         else
            spawns = starting_points(r, run.setup, function(point)
               first_mines(point)
               resourced(point)
            end)
         end
         -- The later mines go round every start point, a shared one's round each of its seats.
         local mined: { Point } = source
         if seats then
            mined = {}
            for _, point in ipairs(source) do
               local shared = table.find(spawns, point)
               if shared then
                  for _, seat in ipairs(seats[shared]) do
                     mined[#mined + 1] = seat
                  end
               else
                  mined[#mined + 1] = point
               end
            end
         end
         state.spawns, state.seats, state.mined = spawns, seats, mined
      end,
   },
   {
      id = "relief-patterns",
      reads = reads(),
      run = function(run)
         local state = base(run)
         gen.seed(state.rng, state.p.key1)
         state.small, state.mid, state.large, state.huge = densities(state.run)
         local data = run.data "forests"
         scatter_groups(state, function(at: Settings)
            return table_groups(state, data, at) or relief_groups(at, state.large, state.huge)
         end)
      end,
   },
   {
      id = "mines",
      reads = reads(),
      run = function(run)
         local state = base(run)
         local p, r = state.p, state.run
         local spawns = #r.terrain.spawns
         for _, point in ipairs(state.mined) do
            at_season(p, point, function()
               setup_mines(r, point, 1, 0, p.mines, spawns)
            end)
         end
      end,
   },
   {
      id = "forest-patterns",
      reads = reads(),
      run = function(run)
         local state = base(run)
         gen.seed(state.rng, state.p.key1)
         local data = run.data "forests"
         scatter_groups(state, function(at: Settings)
            return table_groups(state, data, at)
               or forest_groups(at, state.small, state.mid, state.large)
         end)
      end,
   },
   {
      id = "tiles",
      reads = reads(),
      run = function(run)
         local state = base(run)
         if state.p.seasons then
            settle_seasons(state.run)
         end
         -- The tiles read the mask's ground, before any pattern raises it.
         state.tiles =
            build_tiles(state.config, state.tiled, state.run.placements, state.run.terrain, state.p)
      end,
   },
   {
      id = "stamp",
      reads = reads(),
      run = function(run)
         local state = base(run)
         local p, terrain = state.p, state.run.terrain
         for _, placement in ipairs(state.run.placements) do
            gen.stamp(
               terrain.heights,
               terrain.navigation,
               p.width,
               p.height,
               placement.name,
               placement.at,
               placement.turn,
               placement.mirror
            )
         end
         gen.settle(terrain.heights, p.width, p.height)
         -- The original removes leaf trees in winter: their winter textures are green too.
         if p.seasons then
            gen.drop_objects("leaftree", p.seasons, p.width, p.height, WINTER)
         elseif p.season == WINTER then
            gen.drop_objects "leaftree"
         end
      end,
   },
   {
      id = "start-units",
      reads = reads(),
      run = function(run)
         local state = base(run)
         local p, terrain = state.p, state.run.terrain
         local draw = gen.rng()
         gen.seed(draw, p.key1)
         local x_offset = (PEASANTS_PER_PLAYER // 3) * PEASANT_SPACING * 0.5
         local z_offset = (PEASANTS_PER_PLAYER % 3) * PEASANT_SPACING * 0.5
         -- A starting unit's player is its seat, counted over every point's seats.
         local starts: { Point } = state.spawns
         if state.seats then
            starts = {}
            for _, point in ipairs(state.seats) do
               for _, seat in ipairs(point) do
                  starts[#starts + 1] = seat
               end
            end
         end
         for player, spawn in ipairs(starts) do
            for index = 0, PEASANTS_PER_PLAYER - 1 do
               local x = spawn.x
                  + (index // 3) * PEASANT_SPACING
                  + (0.5 - gen.random(draw)) * PEASANT_JITTER
                  - x_offset
               local z = spawn.z
                  + (index % 3) * PEASANT_SPACING
                  + (0.5 - gen.random(draw)) * PEASANT_JITTER
                  - z_offset
               gen.unit(
                  player - 1,
                  PEASANTS[(player - 1) % #PEASANTS + 1],
                  gen.ground(terrain.heights, p.width, p.height, vec.xz(x, z))
               )
            end
         end
      end,
   },
   {
      id = "shore",
      reads = reads(),
      run = function(run)
         local state = base(run)
         local p, terrain = state.p, state.run.terrain
         gen.shore_band(terrain.navigation, p.width * 2, p.height * 2)
         run.map = {
            width = p.width,
            height = p.height,
            heights = terrain.heights,
            tiles = state.tiles,
            navigation = terrain.navigation,
            water = terrain.water,
            water_block = 2,
            water_level = WATER_LEVEL,
            starts = state.spawns,
            seats = state.seats,
            season = p.season,
            seasons = p.seasons,
            name = terrain.mask,
         }
      end,
   },
   -- The start points a setup's players get when nobody has a team and no
   -- start option reserves ground: the points the lobby places players on.
   {
      id = "mask-starts",
      reads = reads(),
      data = { shape = { required = true } },
      run = function(run)
         local p = settings(run)
         local rng = gen.rng()
         gen.seed(rng, p.key1)
         run.starts = default_spawns(p, shape_mask(gen.config(), p, rng).spawns)
      end,
   },
}

-- Classic's steps and the helpers a step of another addon's that
-- follows them builds on.
return table.freeze {
   steps = steps,
   order = {
      "tiled-patterns",
      "landmass",
      "season-regions",
      "start-areas",
      "relief-patterns",
      "mines",
      "forest-patterns",
      "tiles",
      "stamp",
      "start-units",
      "shore",
   },
   layout = { "mask-starts" },
   -- Classic's state of a run, which a step that follows its steps reads and changes.
   state = base,
   TOWN = TOWN,
   round = round,
   rotate = rotate,
   stand = stand,
   reserve = reserve,
   place_near = place_near,
   scatter = scatter,
   most_seats = most_seats,
}
