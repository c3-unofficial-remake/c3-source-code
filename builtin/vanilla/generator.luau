--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- What the map generator works from: its configuration, the terrain masks,
-- the tile smoothing lists, the environment objects' scales, and the
-- patterns. It reads the files as the original's generator scripts do
-- (generator/cfg), from the game and the Workshop mods a match loads:
-- generated maps do not depend on a player's overrides. The host answers
-- "path" with the file a path of the game names, a mod's over the game's,
-- whether or not it exists, and "list" and "text" as for the asset stage.
local C3 = require "@lib/shared"
local pack = require "@lib/pack"
local Cfg = require "@original/cfg"
type Cfg = Cfg.Cfg

local function path(relative: string): string
   relative = (string.gsub(relative, "\\", "/"))
   while string.sub(relative, 1, 2) == "./" do
      relative = string.sub(relative, 3)
   end
   return coroutine.yield("path", relative)
end

local function read(relative: string): { Cfg }
   return Cfg.parse(coroutine.yield("text", path(relative)))
end

local function list(directory: string): { string }
   local names = {}
   for entry in string.gmatch(coroutine.yield("list", directory) or "", "[^\n]+") do
      if string.sub(entry, -1) ~= "/" then
         names[#names + 1] = entry
      end
   end
   -- The original lists a folder without regard to case.
   table.sort(names, function(first, second)
      return string.upper(first) < string.upper(second)
   end)
   return names
end

local function required(node: Cfg, key: string, what: string): string
   return Cfg.value(node, key) or error("missing " .. what .. " value: " .. key, 0)
end

local function child(node: Cfg, key: string, what: string): Cfg
   return Cfg.child(node, key) or error("missing " .. what .. " child: " .. key, 0)
end

-- A cfg number: the reference reader keeps them at double precision.
local function number(text: string): number
   local digits = (string.gsub(text, ",", ""))
   return tonumber(digits) or error("invalid cfg number `" .. text .. "`", 0)
end

local function flag(text: string): boolean
   return string.lower(text) == "true"
end

-- Configuration --------------------------------------------------------------
-- Newest first: installs without the DLC5 update only have the base list,
-- which the original reads for older generator versions.
local TERRAIN_LISTS = { "TerrainTypesDLC5", "TerrainTypes" }

-- text: the configuration a match brings, else the game's own. The
-- terrain types and their masks are the game's own whatever a Workshop
-- mod lays over them, so the base game's shapes stay the original's; an
-- adapter brings a mod's maps. The pattern groups are
-- the mods' too, which they add to.
function C3.generator_config(text: string?, record: string): string
   local roots = text and Cfg.parse(text) or read "data/game/var/generator.cfg"
   if #roots ~= 1 then
      error("expected one generator cfg root", 0)
   end
   local root = roots[1]
   local own = if text then root else read("@game/data/game/var/generator.cfg")[1]
   local prefix = if text then "" else "@game/"
   local terrain: Cfg?
   for _, key in ipairs(TERRAIN_LISTS) do
      terrain = terrain or Cfg.child(own, key)
   end
   if not terrain then
      error(
         "the generator cfg lists no terrain types (" .. table.concat(TERRAIN_LISTS, " or ") .. ")",
         0
      )
   end

   local types: { C3GeneratorTerrainRow } = {}
   for index, item in ipairs(Cfg.list(terrain)) do
      local folder = required(item, "path", "generator cfg")
      local masks: { C3GeneratorMaskRow } = {}
      folder = prefix .. (string.gsub(string.gsub(folder, "\\", "/"), "^%./", ""))
      for _, name in ipairs(list(folder)) do
         if string.find(string.lower(name), "%.tga$") then
            masks[#masks + 1] = { name = name, file = path(folder .. "/" .. name) }
         end
      end
      types[index] = { path = folder, masks = masks }
   end

   -- Each layer's groups, the topmost first: a mod's group of a name wins,
   -- and another mod's groups stay, as New Terrain's under a mod that
   -- brings only its maps.
   local layers = { root }
   if not text then
      layers = {}
      for file in string.gmatch(coroutine.yield("layers", "data/game/var/generator.cfg"), "[^\n]+") do
         layers[#layers + 1] = Cfg.parse(coroutine.yield("text", file))[1]
      end
   end
   local groups: { C3GeneratorGroupRow } = {}
   for _, layer in ipairs(layers) do
      for _, group in ipairs(Cfg.list(child(layer, "Patterns", "generator cfg"))) do
         local choices: { C3GeneratorChoiceRow } = {}
         for at, item in ipairs(Cfg.list(child(group, "PatternList", "generator cfg"))) do
            choices[at] = {
               pattern = required(item, "Pattern", "generator cfg"),
               frequency = number(Cfg.value(item, "Freq") or "1"),
            }
         end
         groups[#groups + 1] =
            { name = required(group, "Name", "generator cfg"), choices = choices }
      end
   end
   local config: C3GeneratorConfigRow = { terrain_types = types, groups = groups }
   return pack(record, config)
end

-- Environment objects ----------------------------------------------------------
-- A prop's value or child by its key, as written or in lower case: the
-- original's editor may write a prop all in lower case.
local function value(node: Cfg, key: string): string?
   return Cfg.value(node, key) or Cfg.value(node, string.lower(key))
end
local function nested(node: Cfg, key: string): Cfg?
   return Cfg.child(node, key) or Cfg.child(node, string.lower(key))
end

-- A prop's section by its name, or by its class where the original's
-- editor wrote it unnamed.
local function root_named(roots: { Cfg }, name: string): Cfg?
   for _, root in ipairs(roots) do
      local class = if root.name == nil then value(root, "ClassName") else nil
      if root.name == name or (class ~= nil and string.lower(class) == name) then
         return root
      end
   end
   return nil
end

local function object(file: string): C3GeneratorObjectRow
   local roots = read(file)
   local row: C3GeneratorObjectRow = {
      collision_enabled = true,
      default_scale_x = 0.5,
      default_scale_y = 0.5,
      default_scale_z = 0.5,
      random_scale = false,
      minimum_scale_factor = 1,
      maximum_scale_factor = 1,
   }
   local collision = root_named(roots, "collisionmeshproperty")
   local enabled = collision and value(collision, "Enabled")
   if enabled then
      row.collision_enabled = flag(enabled)
   end

   local scale = root_named(roots, "scaleproperty")
   if scale then
      local default = nested(scale, "DefaultScale")
      local function at(node: Cfg?, key: string, fallback: number): number
         local text = node and value(node, key)
         return text and number(text) or fallback
      end
      row.default_scale_x, row.default_scale_y, row.default_scale_z =
         at(default, "X", 0.5), at(default, "Y", 0.5), at(default, "Z", 0.5)
      local random = value(scale, "RandomScale")
      row.random_scale = random ~= nil and flag(random)
      row.minimum_scale_factor, row.maximum_scale_factor =
         at(scale, "MinScaleFactor", 1), at(scale, "MaxScaleFactor", 1)
   end
   return row
end

-- The base name a prop file declares, as the scripts find it: the first
-- line that assigns it.
local function base_name(text: string): string
   for raw in string.gmatch(text .. "\n", "([^\r\n]*)\r?\n") do
      local line = string.match(raw, "^%s*(.-)%s*$") :: string
      local equals = string.find(line, "=", 1, true)
      if string.lower(string.sub(line, 1, 8)) == "basename" and equals then
         return (string.match(string.sub(line, equals + 1), "^%s*(.-)%s*$")) :: string
      end
   end
   return ""
end

-- The library ---------------------------------------------------------------
-- An object whose base name holds one of these keeps the scale it is
-- placed at.
local EXACT_SCALE_NAMES = { "terrainmesh", "stones" }

-- How a desert map shows the other seasons' tiles: the original's desert
-- routine, in its order (the first of several turning into one tile is
-- the one a desert tile turns back into). Its desert presets start the
-- summer palette's desert block.
local DESERT: C3GeneratorDesertRow = {
   first_preset = "desert1",
   tiles = {
      { from = "grass1", to = "sandsea5" },
      { from = "grass3", to = "test22" },
      { from = "grass5", to = "test22" },
      { from = "grass7", to = "desert6" },
      { from = "grass8", to = "desert6" },
      { from = "ground1", to = "test16" },
      { from = "test2", to = "ground1" },
      { from = "test1", to = "ground1" },
      { from = "test3", to = "ground1" },
      { from = "grass2", to = "desert11" },
      { from = "test7", to = "desert11" },
      { from = "test8", to = "desert11" },
      { from = "grass_ground1", to = "desert11" },
      { from = "grass_ground2", to = "sandsea5" },
      { from = "grass_ground3", to = "desert11" },
      { from = "rock1", to = "desert2" },
      { from = "rock3", to = "sandrock6" },
      { from = "rock4", to = "sandrock6" },
      { from = "rock5", to = "test22" },
      { from = "rock7", to = "desert4" },
      { from = "rock8", to = "test22" },
      { from = "rock9", to = "test23" },
      { from = "test0", to = "sandsea5" },
      { from = "test4", to = "sandsea5" },
      { from = "test6", to = "sandsea6" },
      { from = "test9", to = "desert6" },
      { from = "test12", to = "sandsea5" },
      { from = "test13", to = "sandsea6" },
      { from = "test14", to = "desert11" },
      { from = "sandrock2", to = "sandsea6" },
      { from = "sandrock3", to = "sandsea5" },
      { from = "sandrock4", to = "sandsea5" },
      { from = "grass10", to = "sandsea1" },
      { from = "test11", to = "sandsea1" },
      { from = "grass6", to = "sandsea1" },
      { from = "grass9", to = "sandsea1" },
      { from = "test5", to = "sandsea1" },
      { from = "alpha0a", to = "alpha0c" },
   },
   bare_rock = "rock8",
   bare_rock_tile = "desert2",
   bare_rock_low = 0.1,
   bare_rock_high = 2.9,
   bare_rock_gap_low = 1,
   bare_rock_gap_high = 1.8,
}

-- The generator's water and coast: the water and shore heights, and the
-- coast tile of each 45-degree sector of the way the ground falls, from
-- east round (right, right-bottom, bottom, left-bottom, left, left-top,
-- top, right-top).
local COAST: C3GeneratorCoastRow = {
   water_height = -0.25,
   shore_height = -0.1,
   tiles = {
      "sandsea6",
      "sandsea6",
      "sandsea1",
      "sandsea5",
      "sandsea6",
      "sandsea6",
      "sandsea1",
      "sandsea5",
   },
}

-- The seasons the terrain presets show apart, rising, in the engine's
-- season numbers; desert is the summer palette's desert block, where it
-- has one.
local SEASONS = { Summer = 0, Autumn = 1, Winter = 2, Spring = 3 }
local DESERT_SEASON = 4
local function seasons(presets: string, palette: { string }): { number }
   local found: { [number]: boolean } = {}
   for name in string.gmatch(presets, "SetName%s*=%s*(%w+)") do
      local season = SEASONS[name]
      if season then
         found[season] = true
      end
   end
   if
      found[SEASONS.Summer]
      and DESERT.first_preset ~= nil
      and table.find(palette, DESERT.first_preset :: string)
   then
      found[DESERT_SEASON] = true
   end
   local list: { number } = {}
   for season in pairs(found) do
      list[#list + 1] = season
   end
   table.sort(list)
   return list
end

function C3.generator_library(record: string): string
   local objects: { C3GeneratorObjectRow } = {}
   local known: { [string]: boolean } = {}
   local function add(file: string, stem: string)
      if known[string.lower(file)] then
         return
      end
      known[string.lower(file)] = true
      -- An object that does not read fails whoever places it, not the library.
      local read_row, result = pcall(object, file)
      local row: C3GeneratorObjectRow = if read_row
         then result
         else { error = tostring(result) } :: any
      row.stem, row.base_name = stem, base_name(coroutine.yield("text", path(file)))
      objects[#objects + 1] = row
   end
   for _, name in ipairs(list "data/objects/env") do
      local stem = string.match(name, "^(.*)%.[pP][rR][oO][pP]$")
      if stem then
         add("data/objects/env/" .. name, stem)
      end
   end
   -- A mod keeps its scenery in folders of its own and lists it in the
   -- scenery collection, its props written as .properties too.
   local collection: string = coroutine.yield("text", path "data/objects/env/env.objects")
   for listed in string.gmatch(collection, "PropertiesFileName%s*=%s*([^\r\n]+)") do
      local file = (
         string.gsub(
            string.gsub(string.match(listed, "^(.-)%s*$") :: string, "\\", "/"),
            "^%./",
            ""
         )
      )
      local lowered = string.lower(file)
      local props = string.sub(lowered, 1, 17) == "data/objects/env/"
         and (
            string.match(lowered, "%.prop$") ~= nil
            or string.match(lowered, "%.properties$") ~= nil
         )
      local stem = if props then string.match(file, "([^/]+)%.[^./]+$") else nil
      if stem then
         add(file, stem)
      end
   end

   local names: { string } = {}
   for index, tile in ipairs(read "data/terrain/tiles/tiles.lib") do
      names[index] = Cfg.value(tile, "TileBlockName")
         or error("the tile library contains a tile without TileBlockName", 0)
   end
   -- The summer palette's tiles: a map's tile numbers, which name the
   -- library's tiles in another order past the summer ones.
   local presets: string = coroutine.yield("text", path "data/terrain/tiles/terrain.presets")
   local palette: { string } = {}
   for tile in
      string.gmatch(
         string.match(presets, "section%.begin(.-)section%.end") or "",
         "%[%*%]%.TileBlock%s*=%s*([^%s]+)"
      )
   do
      palette[#palette + 1] = tile
   end
   local roots = read "data/gen/tilesmooth_scripts.cfg"
   if #roots ~= 1 then
      error("expected one tile smoothing root", 0)
   end
   local lists: { C3GeneratorSmoothListRow } = {}
   for index, item in
      ipairs(
         Cfg.list(Cfg.child(roots[1], "TileSmoothLists") or error("missing TileSmoothLists", 0))
      )
   do
      local groups: { C3GeneratorSmoothGroupRow } = {}
      for at, group in
         ipairs(Cfg.list(Cfg.child(item, "SmoothTiles") or error("missing SmoothTiles", 0)))
      do
         local choices: { C3GeneratorSmoothTileRow } = {}
         for position, choice in
            ipairs(Cfg.list(Cfg.child(group, "TileNames") or error("missing TileNames", 0)))
         do
            local tile, probability = Cfg.value(choice, "TileName"), Cfg.value(choice, "Prob")
            if not tile or not probability then
               error("incomplete smoothing tile", 0)
            end
            choices[position] = { tile_name = tile, probability = number(probability) }
         end
         groups[at] = { choices = choices }
      end
      lists[index] = { groups = groups }
   end
   local patterns: { C3GeneratorPatternFileRow } = {}
   for _, name in ipairs(list "data/pattern") do
      local stem = string.match(name, "^(.*)%.[pP][aA][tT][tT][eE][rR][nN]$")
      if stem then
         patterns[#patterns + 1] = { name = stem, file = path("data/pattern/" .. name) }
      end
   end
   local library: C3GeneratorLibraryRow = {
      objects = objects,
      tile_names = names,
      palette_tile_names = palette,
      smooth_lists = lists,
      low_tile_bitmap = path "data/gen/bitmap/ext/tile_lowground.bmp",
      high_tile_bitmap = path "data/gen/bitmap/ext/tile_highground.bmp",
      patterns = patterns,
      exact_scale_names = EXACT_SCALE_NAMES,
      desert = DESERT,
      coast = COAST,
      seasons = seasons(presets, palette),
   }
   return pack(record, library)
end

-- Patterns -------------------------------------------------------------------
-- The pattern library is one large file: its sections are found once, by
-- the name each declares, and a pattern's own is read when it is asked for.
local library: string?
local sections: { [string]: { number } }

-- The library has well over a million lines, so the index does not walk
-- them: it steps from one struct's opening or closing to the next, and
-- looks for a name only between those of a section's own level.
local function index()
   local text: string = coroutine.yield("text", path "data/pattern/pattern.lib")
   library, sections = text, {}
   local find, sub, byte, length = string.find, string.sub, string.byte, #text

   -- Whether only blanks follow a position on its line.
   local function ends_line(position: number): boolean
      while position <= length do
         local character = byte(text, position)
         if character == 10 then
            return true
         end
         if
            character ~= 32
            and character ~= 9
            and character ~= 13
            and character ~= 11
            and character ~= 12
         then
            return false
         end
         position += 1
      end
      return true
   end

   -- Where a position's line starts, and whether only blanks precede it there.
   local function line_start(position: number): (number, boolean)
      local blank = true
      position -= 1
      while position >= 1 do
         local character = byte(text, position)
         if character == 10 then
            break
         end
         if
            character ~= 32
            and character ~= 9
            and character ~= 13
            and character ~= 11
            and character ~= 12
         then
            blank = false
         end
         position -= 1
      end
      return position + 1, blank
   end

   local depth, start, name = 0, 1, nil :: string?
   local position = 1
   local opening, closing, naming =
      find(text, ".begin", 1, true), find(text, ".end", 1, true), find(text, "Name", 1, true)
   while opening or closing do
      local at: number = (opening and (not closing or opening < closing)) and opening
         or closing :: number
      -- A name the section's own level assigns before this struct edge.
      if depth == 1 then
         while naming and naming < position do
            naming = find(text, "Name", position, true)
         end
         while naming and naming < at do
            local _, leading = line_start(naming)
            local finish = find(text, "\n", naming, true) or length + 1
            if leading then
               local equals = find(text, "=", naming, true)
               if equals and equals < finish then
                  name = string.match(sub(text, equals + 1, finish - 1), "^%s*(.-)%s*$")
               end
            end
            naming = find(text, "Name", finish, true)
         end
      end
      if at == opening then
         if ends_line(at + 6) then
            if depth == 0 then
               start, name = line_start(at), nil
            end
            depth += 1
         end
         position = at + 6
         opening = find(text, ".begin", position, true)
      else
         local kind = (sub(text, at - 7, at - 1) == "section" and 7)
            or (sub(text, at - 6, at - 1) == "struct" and 6)
            or nil
         local leading = false
         if kind then
            local _, blank = line_start(at - kind)
            leading = blank
         end
         if leading and ends_line(at + 4) then
            depth -= 1
            if depth == 0 and name then
               local finish = find(text, "\n", at, true) or length
               sections[string.lower(name)] = { start, finish }
            end
         end
         position = at + 4
         closing = find(text, ".end", position, true)
      end
   end
end

local function vector(node: Cfg): C3GeneratorVectorRow
   local function at(key: string): number
      return number(required(node, key, "pattern"))
   end
   return { x = at "X", y = at "Y", z = at "Z", w = at "W" }
end

-- A pattern's metadata by its name, or nil where the library has none.
function C3.generator_pattern(name: string, record: string): string?
   if not library then
      index()
   end
   local range = sections[string.lower(name)]
   if not range then
      return nil
   end
   local node = Cfg.parse(string.sub(library :: string, range[1], range[2]))[1]
   if not node then
      error("pattern metadata section is empty: " .. name, 0)
   end
   local function text(key: string): string
      return required(node, key, "pattern")
   end
   local function integer(key: string): number
      local value = text(key)
      return string.find(value, "^%s*[+-]?%d+%s*$") and tonumber(value)
         or error("invalid pattern integer `" .. value .. "`", 0)
   end
   local objects: { C3GeneratorPatternObjectRow } = {}
   local listed = Cfg.child(node, "Objects")
   for at, item in ipairs(listed and Cfg.list(listed) or {}) do
      objects[at] = {
         race = required(item, "RaceName", "pattern"),
         base_name = required(item, "BaseName", "pattern"),
         position = vector(child(item, "Position", "pattern")),
         direction = vector(child(item, "Direction", "pattern")),
         up = vector(child(item, "Up", "pattern")),
         scaling = vector(child(item, "Scaling", "pattern")),
      }
   end
   local water_fields: { C3GeneratorPatternWaterRow } = {}
   local waters = Cfg.child(node, "Waters")
   for _, item in ipairs(waters and Cfg.list(waters) or {}) do
      local width = number(required(item, "Width", "pattern water"))
      local height = number(required(item, "Height", "pattern water"))
      if width > 0 and height > 0 then
         local position = child(item, "Position", "pattern water")
         water_fields[#water_fields + 1] = {
            width = width,
            height = height,
            x = number(required(position, "X", "pattern water")),
            y = number(required(position, "Y", "pattern water")),
            z = number(required(position, "Z", "pattern water")),
         }
      end
   end
   local pattern: C3GeneratorPatternRow = {
      name = text "Name",
      width = integer "Width",
      height = integer "Height",
      tiles_stand = flag(text "TilesStand"),
      game_objects_stand = flag(text "GameObjectsStand"),
      height_field_stand = flag(text "HeightFieldStand"),
      height_field_replace = flag(text "HeightFieldReplace"),
      height_field_replace_for_water = flag(text "HeightFieldReplaceForWater"),
      height_field_use_random_scale = flag(text "HeightFieldUseRndScale"),
      height_field_min_scale = number(text "HeightFieldMinScale"),
      height_field_max_scale = number(text "HeightFieldMaxScale"),
      height_field_scale = number(text "HeightFieldScale"),
      terrain_scale = number(text "TerrainScale"),
      objects_scale = number(text "ObjectsScale"),
      height_field_smooth = flag(text "HeightFieldSmooth"),
      height_field_smooth_radius = integer "HeightFieldSmoothRadius",
      height_field_smooth_factor = number(text "HeightFieldSmoothFactor"),
      height_field_smooth_offset = integer "HeightFieldSmoothOffset",
      mask_stand = flag(text "PatternMaskStand"),
      inverse_mask_stand = flag(text "PatternMaskReverceStand"),
      collision_stand = flag(text "CollisionStand"),
      offset_x = number(text "OffsetX"),
      offset_z = number(text "OffsetZ"),
      objects_offset = flag(text "ObjectsOffset"),
      objects_height_offset = flag(text "ObjectsHeightOffset"),
      ignore_matrix = flag(text "IgnoreMatrix"),
      object_auto_offset = flag(text "ObjAutoOffset"),
      height_field_min = number(text "HeightFieldMin"),
      height_field_offset = number(text "HeightFieldOffset"),
      objects = objects,
      water_fields = water_fields,
   }
   return pack(record, pattern)
end

return C3
