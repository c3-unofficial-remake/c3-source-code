--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- HAND-KEPT, NOT GENERATED: the regenerator writes the other engine modules
-- from their C# declarations, but each gen function reads its own arguments
-- (C3GeneratorApi), so its signature lives here. Change both together.
-- The types of @engine/gen: the server runtime serves its
-- table, never this file. An addon's server entry registers a generator
-- with it, and the generator requires it:
--   local gen = require("@engine/gen")
-- The generator API as a generator's module sees it: its functions and
-- the tables that cross. A grid is a buffer the script
-- makes with buffer.create and reads and writes with the buffer library;
-- a `gen` function runs over it whole, in place. Grids are row by row
-- from the north:
--   heights     one f32 a vertex, (width + 1) by (height + 1)
--   tiles       four u8 a cell: its top-left, bottom-left, top-right and
--               bottom-right corner's tile
--   navigation  one u8 tag a half cell, 2 width by 2 height; 0 is open
--   mask        one u8 a cell
-- A point or position is a vector in the original's coordinates: the
-- map's centre is 0, 0, 0, x grows east, z south and y is the height.

-- What a generator is run with: its settings as the map settings carry
-- them (settings.generator is the generator), each field's number (a
-- choice's value, an integer, a toggle's 0 or 1), the seed's halves, every field named and none Random, which the game draws
-- before the run,
-- the start points wanted, and the match's
-- start layout by start point: seated, how many players start on each
-- point (empty unless teammates share one: then they all start round it),
-- and the circles each seat's start option keeps free, each by its offset
-- from its seat, a point's seats in order; teams, the team of each
-- point's players, 0 for none, empty without a match; assigned when the
-- lobby placed the players.
export type GeneratorSetup = {
   seed_high: number,
   seed_low: number,
   players: number,
   settings: { [string]: string },
   values: { [string]: number },
   seated: { number },
   teams: { number },
   reservations: { { { at: vector, radius: number } } },
   assigned: boolean,
}

-- What generate returns. water marks the blocks of water_block cells
-- that hold water at water_level; starts are the start points; seats,
-- where the players of each start point start when teammates share them
-- (a starting unit's player is its seat counted over every point's
-- seats); season is the map's: 0 summer, 1 autumn, 2 winter, 3 spring,
-- 4 desert; seasons, where they vary across the map, a byte season a
-- cell, rows from the north; name
-- says what was generated, a mask's for the base game.
export type GeneratedMap = {
   width: number,
   height: number,
   heights: buffer,
   tiles: buffer,
   navigation: buffer,
   water: buffer?,
   water_block: number?,
   water_level: number?,
   starts: { vector },
   seats: { { vector } }?,
   season: number,
   seasons: buffer?,
   name: string?,
}

-- A field of the shared catalog (gen.field): kind is SettingKind's;
-- default a value's id, else a number.
export type FieldDefinition = {
   id: string,
   label: string?,
   kind: C3SettingKind,
   default: any,
   random: boolean?,
   minimum: number?,
   maximum: number?,
   step: number?,
}

-- A value of a choice field (gen.value): value is its number, for limits
-- and the steps that read one; data what each step reading its field gets,
-- by step id; after, the value it is listed after, else the last;
-- generators, the generators that offer it, else every one showing its field.
export type ValueDefinition = {
   id: string,
   label: string?,
   label_value: string?,
   value: number?,
   data: { [string]: any }?,
   no_random: boolean?,
   hidden: boolean?,
   limits: { C3SettingLimitRow }?,
   after: string?,
   generators: { string }?,
}

-- The map in progress, the same table through a generator's steps: the
-- setup, each field's pick (a value's table, else a number), data(field),
-- that pick's data for the step that runs, and offered(field), the values
-- the generator offers of it in order. The layout's steps leave the start points in starts, and the
-- last step the map in map; a step keeps its own under its id.
export type GeneratorRun = {
   setup: GeneratorSetup,
   picked: { [string]: any },
   step: string,
   data: (field: string) -> any,
   offered: (field: string) -> { ValueDefinition },
   starts: { vector }?,
   map: GeneratedMap?,
   [string]: any,
}

-- A step (gen.step): the fields it reads, and per field whether a value
-- must give it data and how that data is checked, answering what is wrong.
export type StepDefinition = {
   id: string,
   reads: { string }?,
   data: { [string]: { required: boolean?, check: ((any) -> string?)? } }?,
   run: (run: GeneratorRun) -> (),
}

-- A generator (gen.register): the fields it shows in order, each an id or
-- an id with a default of its own, its steps and its layout's steps by id,
-- and the limits that hold whatever is picked.
export type GeneratorDefinition = {
   id: string,
   label: string?,
   fields: { string | { id: string, default: any } },
   steps: { string },
   layout: { string },
   limits: { C3SettingLimitRow }?,
   -- The addons whose terrain masks seat more start points than the
   -- generator takes without them, each by its id and the name it goes
   -- by where it is not installed: a setup past the start points the
   -- generator takes recommends them.
   more_starts: { C3GeneratorAddonRow }?,
   -- The transformers of its settings form, which an addon adds to a
   -- generator it contributes to (FormTransformer).
   transforms: { FormTransformer }?,
}

-- A generator's settings form as its transformers see it: its fields in order, each with the values
-- it offers and its default, the limits that hold, the setting the player
-- just changed and the most start points a map may have; field, remove and
-- insert find, take out and put in a field, insert one of the generator's
-- or one a transformer names in fields, after or before another.
export type FormField = {
   id: string,
   kind: number,
   random: boolean,
   default: string,
   values: { ValueDefinition },
}
export type Form = {
   fields: { FormField },
   limits: { C3SettingLimitRow },
   changed: string?,
   most: number,
   field: (id: string) -> FormField?,
   remove: (id: string) -> (),
   insert: (id: string, where: { after: string?, before: string? }) -> (),
}

-- A transformer of a settings form: it changes the form and the settings
-- (each field's pick by its id, "start-points" a number, 0 for Auto) in
-- place, on every change, after and before the transformers it names; the
-- base game's "limits" applies the values' and the generator's limits.
export type FormTransformer = {
   id: string,
   before: { string }?,
   after: { string }?,
   fields: { string }?,
   run: (form: Form, settings: { [string]: any }) -> (),
}

export type GeneratorMask = { name: string, file: string }
export type GeneratorTerrain = { path: string, masks: { GeneratorMask } }
-- The original's water and coast: ground below water_height is water; a
-- vertex under water below shore_height takes a coast tile by the way its
-- ground falls, tiles holding one a 45-degree sector from east (-22.5 to
-- 22.5 degrees) round, the eighth taking every facing past the seventh.
export type GeneratorCoast = { water_height: number, shore_height: number, tiles: { string } }
-- The original's generator configuration: terrain types with their mask
-- images, pattern groups, the two tile bitmaps and the coast.
export type GeneratorConfig = {
   terrain_types: { GeneratorTerrain },
   groups: { { name: string, choices: { { pattern: string, frequency: number } } } },
   low_tiles: string,
   high_tiles: string,
   coast: GeneratorCoast,
}
-- offset: from the point a pattern stands at to its centre.
export type GeneratorPattern = {
   name: string,
   width: number,
   height: number,
   offset: vector,
   tiles: boolean,
   heights: boolean,
   objects: number,
}

local gen: {
   -- The registries of fields, values, steps and generators: an addon's
   -- server entry registers each under an id no other has, and gets one
   -- an earlier entry registered to change it in place, while the entries
   -- run; remove_value takes a value out. The game reads the registries
   -- once they ran.
   field: (field: FieldDefinition) -> (),
   value: (field: string, value: ValueDefinition) -> (),
   step: (step: StepDefinition) -> (),
   register: (generator: GeneratorDefinition) -> (),
   get_field: (id: string) -> FieldDefinition?,
   get_value: (field: string, id: string) -> ValueDefinition?,
   remove_value: (field: string, id: string) -> (),
   get_step: (id: string) -> StepDefinition?,
   get: (id: string) -> GeneratorDefinition?,

   -- Ends the run with words for the player: a text key, the game's or
   -- one of the addon's texts layer, and the values of its %name% places,
   -- each a string or a number. The settings screen shows the text in
   -- place of the map.
   fail: (key: string, arguments: { [string]: any }?) -> never,

   -- The original's random sequence, a host object since its state is 64
   -- bits: a new one, its key, its 64-bit key, its next number.
   rng: () -> number,
   seed: (rng: number, key: number) -> (),
   seed64: (rng: number, high: number, low: number) -> (),
   random: (rng: number) -> number,

   -- The original's generator data: its configuration, the tile names
   -- (a tile's number is its place less one), a pattern of its library.
   config: () -> GeneratorConfig,
   -- The configuration's terrain types with their masks, callable before
   -- any run: an entry reads them to say what a shape takes.
   terrain_types: () -> { GeneratorTerrain },
   tiles: () -> { string },
   pattern: (name: string, turn: number?, mirror: boolean?) -> GeneratorPattern?,
   -- A TGA or BMP of the game or the generator's packages as RGBA bytes;
   -- "@<addon id>/<path>" names a file of an addon's package, a Workshop
   -- mod's among them, and "@game/<path>" the game's own, whatever a mod
   -- lays over it.
   image: (file: string) -> (buffer, number, number),
   -- A folder's files, named as image takes them, in name order; none
   -- where the folder is not there. Callable before any run.
   files: (folder: string) -> { string },
   -- The start markers of one of the original's mask images, as pixels
   -- from its top left (x a column, z a row), at most maximum of them
   -- (eight where not given), and takes them out of the image.
   markers: (image: buffer, width: number, height: number, maximum: number?) -> { vector },

   -- Grids. A region is columns by rows from an offset into a grid of a
   -- stride; bytes is an element's size.
   copy: (
      target: buffer,
      target_stride: number,
      target_offset: number,
      source: buffer,
      source_stride: number,
      source_offset: number,
      columns: number,
      rows: number,
      bytes: number
   ) -> (),
   -- Nearest sample, walking the larger of the two as the original does.
   resample: (
      target: buffer,
      width: number,
      height: number,
      source: buffer,
      source_width: number,
      source_height: number,
      bytes: number
   ) -> (),
   -- f32 target from a byte channel through a table of 256 f32; a smaller
   -- source is read at its edge. mode: 0 sets, 1 adds, 2 multiplies.
   lookup: (
      target: buffer,
      width: number,
      height: number,
      source: buffer,
      source_width: number,
      source_height: number,
      stride: number,
      channel: number,
      table: buffer,
      mode: number
   ) -> (),
   map_bytes: (
      target: buffer,
      source: buffer,
      count: number,
      table: buffer,
      stride: number?,
      channel: number?
   ) -> (),
   -- Relaxes every inner f32 sample within [low, high], and set in the
   -- mask, toward its diagonal neighbours' mean by factor.
   smooth: (
      grid: buffer,
      width: number,
      height: number,
      factor: number,
      low: number,
      high: number,
      passes: number,
      mask: buffer?,
      mask_width: number?
   ) -> (),
   -- Adds value noise to an f32 grid.
   noise: (
      grid: buffer,
      width: number,
      height: number,
      seed: number,
      scale: number,
      octaves: number,
      amplitude: number
   ) -> (),

   -- Masks.
   grow: (target: buffer, source: buffer, width: number, height: number, radius: number) -> (),
   -- Blocks of a grid: set where any sample of the block, and reach past it, is.
   reduce: (
      target: buffer,
      source: buffer,
      width: number,
      height: number,
      block: number,
      reach: number,
      stride: number?,
      channel: number?
   ) -> (),
   -- Sets value where the f32 source is within [low, high).
   threshold: (
      target: buffer,
      width: number,
      height: number,
      source: buffer,
      source_stride: number,
      low: number,
      high: number,
      value: number
   ) -> (),
   ellipse: (
      mask: buffer,
      width: number,
      height: number,
      at: vector,
      radius_x: number,
      radius_z: number,
      value: number?
   ) -> (),
   circle: (
      mask: buffer,
      width: number,
      height: number,
      at: vector,
      radius: number,
      value: number?
   ) -> (),
   -- Fills what is connected to the cell of a column and row; returns how many cells.
   flood: (
      mask: buffer,
      width: number,
      height: number,
      x: number,
      y: number,
      value: number,
      diagonal: boolean?
   ) -> number,
   -- Gives every zero cell the value of its nearest set cell, nearest by
   -- steps, through only the cells set in costs where given, a step into a
   -- cell costing its value; returns how many stay zero.
   spread: (grid: buffer, width: number, height: number, costs: buffer?) -> number,
   -- Sets the zero bytes of target to mark where grid's byte is value, or
   -- is not with equal false.
   occupy: (
      target: buffer,
      grid: buffer,
      count: number,
      value: number,
      equal: boolean,
      mark: number
   ) -> (),

   -- Where to look: u32 indices and their count.
   find_bytes: (source: buffer, count: number, value: number) -> (buffer, number),
   find_slopes: (
      heights: buffer,
      width: number,
      height: number,
      minimum: number
   ) -> (buffer, number),
   -- The first cell of each blob of set cells.
   components: (mask: buffer, width: number, height: number) -> (buffer, number),
   -- The seasons the terrain shows apart, rising: summer, winter and
   -- desert, and autumn and spring where a terrain package brings their
   -- palettes. Callable before any run.
   seasons: () -> { number },
   -- Sets each cell to the value of the slice its direction from the
   -- map's centre falls in: slice k from starts[k] (radians from east
   -- towards south, rising, the last wrapping round), count of them;
   -- bend, where given, turns each cell's direction by its float.
   sectors: (
      grid: buffer,
      width: number,
      height: number,
      starts: buffer,
      count: number,
      values: buffer,
      bend: buffer?
   ) -> (),
   -- Each 8-connected blob of mask's set cells smaller than most cells
   -- takes one value: the value at the seeds (count u32 cell indices)
   -- inside it, else the value most of its cells have in grid. A blob
   -- whose seeds hold different values keeps them all. Returns how many
   -- blobs it set.
   unify: (
      grid: buffer,
      mask: buffer,
      width: number,
      height: number,
      most: number,
      seeds: buffer?,
      count: number?
   ) -> number,

   -- Navigation.
   lock_terrain: (
      navigation: buffer,
      heights: buffer,
      water: buffer,
      width: number,
      height: number,
      water_tag: number,
      depth: number,
      slope_tag: number,
      slope: number,
      diagonal: number
   ) -> (),
   fill_holes: (tags: buffer, width: number, height: number, tag: number, reverse: boolean) -> (),
   shore_band: (navigation: buffer, width: number, height: number) -> (),

   -- Patterns of the original's library on a mask of taken cells. Every
   -- pattern call poses the pattern by its last two arguments: mirror
   -- flips it west to east, then turn turns it clockwise seen from above,
   -- in degrees by a multiple of 90. Its tiles, ground, locks, taken
   -- cells and objects go round together.
   free_squares: (
      occupied: buffer,
      width: number,
      height: number,
      size: number,
      tries: number,
      passes: number,
      rng: number
   ) -> number,
   fits: (
      occupied: buffer,
      width: number,
      height: number,
      pattern: string,
      at: vector,
      turn: number?,
      mirror: boolean?
   ) -> boolean,
   -- fits, then takes the pattern's cells.
   stand: (
      occupied: buffer,
      width: number,
      height: number,
      pattern: string,
      at: vector,
      turn: number?,
      mirror: boolean?
   ) -> boolean,
   -- stand at random points until one takes: where it stands, or nothing.
   scatter: (
      occupied: buffer,
      width: number,
      height: number,
      pattern: string,
      tries: number,
      rng: number,
      turn: number?,
      mirror: boolean?
   ) -> vector?,
   stamp_tiles: (
      tiles: buffer,
      width: number,
      height: number,
      pattern: string,
      at: vector,
      turn: number?,
      mirror: boolean?
   ) -> (),
   -- A pattern's ground, locks and objects; ground_only leaves out the
   -- objects, for a scratch copy of the ground.
   stamp: (
      heights: buffer,
      navigation: buffer,
      width: number,
      height: number,
      pattern: string,
      at: vector,
      turn: number?,
      mirror: boolean?,
      ground_only: boolean?
   ) -> (),

   -- Objects. An object stands on the ground, whatever its position's
   -- height: settle gives it the ground's once the heights are final.
   -- grounded false keeps the position's own height.
   object: (
      race: string,
      name: string,
      at: vector,
      facing: vector,
      scale: vector,
      grounded: boolean?
   ) -> (),
   unit: (player: number, name: string, at: vector) -> (),
   settle: (heights: buffer, width: number, height: number) -> (),
   -- A point with the ground's height under it.
   ground: (heights: buffer, width: number, height: number, at: vector) -> vector,
   -- Removes the objects whose name holds a text, with a grid only those
   -- on its cells of a value; returns how many.
   drop_objects: (
      text: string,
      grid: buffer?,
      width: number?,
      height: number?,
      value: number?
   ) -> number,

   -- Tiles: a u8 corner grid, (width + 1) by (height + 1), of a tile grid and back.
   tile_points: (points: buffer, tiles: buffer, width: number, height: number) -> (),
   tile_cells: (tiles: buffer, points: buffer, width: number, height: number) -> (),
   -- The original's tile smoothing over a corner grid.
   smooth_tiles: (points: buffer, width: number, height: number, rng: number) -> (),
   -- The original's tiles as a map of the season shows them: a desert
   -- map's are its desert presets. With a season a cell, only the
   -- season's cells.
   season_tiles: (
      tiles: buffer,
      heights: buffer,
      width: number,
      height: number,
      season: number,
      seasons: buffer?
   ) -> (),
   -- Where a corner is empty, the tile of low or high, by whether the
   -- ground lies under a threshold.
   choose: (
      points: buffer,
      stride: number,
      offset: number,
      heights: buffer,
      height_stride: number,
      columns: number,
      rows: number,
      threshold: number,
      low: buffer,
      high: buffer,
      source_width: number,
      source_height: number
   ) -> (),
} =
   nil :: any

return gen
