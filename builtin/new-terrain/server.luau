--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The New Terrain Mod's maps (Workshop 1255766623), which this addon
-- requires: New Terrain, a generator of Classic's steps with the mod's own
-- values of the game's fields: its forest types, with the pattern tables
-- and start-area wood and stone Classic's steps stand for them, its
-- map sizes, and the autumn and spring its terrain palettes paint. The
-- mod's labels and pattern groups come from its own files.
local gen = require "@engine/gen"

local PERFECT_PLAIN = 6
local TEMPERATE, TAIGA, BLACK_FOREST, COUNTRYSIDE = 0, 1, 2, 3

-- How often each of the mod's pattern groups stands a cell, by relief,
-- over the map's free-ground densities. Perfect Plain, which the mod has
-- not, takes Plains' without plains of its own.
local function frequencies(
   relief: number,
   s: number,
   m: number,
   l: number,
   h: number
): { [string]: number }
   local f: { [string]: number } = {}
   local plain = relief == PERFECT_PLAIN and 0 or 0.0001 / 2
   f.pln_small, f.pln_mid, f.pln_large, f.pln_huge =
      plain * 6 * s, plain * 2 * m, plain * l, plain * h
   f.stn1, f.stn2, f.dcr = 0.00002 * s, 0.00003 * s, 0.0005 * s
   f.nt_mixed_small, f.nt_mixed_med, f.nt_mixed_large = 0.0005 * s, 0.0005 * m, 0.00075 * m
   f.nt_oak_bush_small, f.nt_oak_bush_med, f.nt_oak_bush_large = 0.0005 * s, 0.0005 * m, 0.00072 * m
   f.nt_dcr_med = 0.0009 * s
   f.frs_big, f.frs_mid, f.frs_small = 0.0009 * s, 0.0009 * m, 0.00054 * l
   f.nt_dark_for_large, f.nt_farm_small = 0.00105 * m, 0.0005 * l
   f.nt_dcr_rubble, f.nt_dcr_var, f.nt_birds = 0.0004 * s, 0.0004 * s, 0.000015 * m
   if relief == 0 or relief == PERFECT_PLAIN then
      f.swamp_big, f.swamp_medium, f.swamp_small = 0.00005 * l, 0.00005 * 2 * m, 0.00005 * 6 * s
      -- Fewer trees on plains: room for mills and buildings.
      f.frs_big, f.frs_mid, f.frs_small = 0.0005 * s, 0.0005 * m, 0.00022 * l
      f.nt_plain_large, f.nt_plain_med, f.nt_plain_small = 0.0009 * s, 0.0008 * l, 0.0006 * l
      f.nt_dark_for_large, f.nt_farm_small = 0.00105 * l, 0.0007 * l
      f.nt_dcr_rubble, f.nt_dcr_var, f.nt_birds = 0.0005 * s, 0.0005 * s, 0.00015 * m
   elseif relief == 1 then
      f.hil = 0.00125 * l
      f.swamp_big, f.swamp_medium, f.swamp_small = 0.00005 * l, 0.00005 * 2 * m, 0.00005 * 6 * s
      f.frs_big, f.frs_mid, f.frs_small = 0.0006 * s, 0.0006 * m, 0.00032 * l
      f.nt_hill_light_med, f.nt_hill_dark_small = 0.00125 * m, 0.00125 * m
      f.nt_farm_small = 0.0006 * l
   elseif relief == 2 then
      f.plt, f.mnt, f.hil = 0.000075 * l, 0.000075 * l, 0.00003 * l
      f.nt_plat_high_large, f.nt_plat_high_med, f.nt_hill_light_med =
         0.0009 * l, 0.00095 * m, 0.000105 * m
      f.nt_plat_dark_small, f.nt_plat_dark_med = 0.00105 * s, 0.00105 * m
   elseif relief == 3 then
      f.plt, f.mnt, f.hil = 0.000055 * l, 0.00012 * l, 0.00005 * l
      f.swamp_big, f.swamp_medium, f.swamp_small = 0.00003 * l, 0.00003 * 2 * m, 0.00003 * 6 * s
      f.nt_rav_med, f.nt_plat_high_med, f.nt_hill_dark_small, f.nt_plat_dark_small =
         0.0009 * l, 0.0006 * m, 0.0009 * m, 0.0009 * s
   else
      f.plt, f.hil = 0.0009 * l, 0.000035 * l
      f.pln_small, f.pln_huge = plain * 3 * s, 0.00003 * h
      f.nt_plat_high_large, f.nt_plat_high_med, f.nt_hill_light_med =
         0.0009 * m, 0.0009 * m, 0.00009 * m
      f.nt_plat_dark_small, f.nt_plat_dark_med, f.nt_oak_bush_med =
         0.0009 * s, 0.0008 * m, 0.0006 * m
      f.nt_dcr_var = 0.0003 * s
   end
   return setmetatable(f, {
      __index = function()
         return 0
      end,
   }) :: any
end

-- The ground's patterns by forest type: Taiga keeps the base game's.
local function relief_groups(forests: number, f: { [string]: number }): { { any } }
   if forests == TAIGA then
      return {
         { "mountains", f.mnt },
         { "plateau_big", f.plt / 3 },
         { "plain_huge", f.pln_huge },
         { "ravine_big", f.plt / 1.5 },
         { "plateau", f.plt / 3 },
         { "plateau_small", f.plt / 3 },
         { "hills_dark", f.hil / 2 },
         { "hills_light", f.hil / 2 },
      }
   elseif forests == BLACK_FOREST then
      return {
         { "nt_rav_med", f.nt_rav_med / 3 },
         { "nt_plat_dark_med", f.nt_plat_dark_med / 3 },
         { "nt_plat_dark_small", f.nt_plat_dark_small / 3 },
         { "nt_plat_high_med", f.nt_plat_high_med / 3 },
         { "nt_dark_for_hill_med", f.nt_hill_light_med / 3 },
         { "nt_dark_for_large", f.nt_dark_for_large },
         { "nt_dark_for_med_ani", f.nt_oak_bush_med / 1.5 },
         { "nt_hill_dark_small", f.nt_hill_dark_small / 3 },
      }
   elseif forests == COUNTRYSIDE then
      return {
         { "nt_plain_large", f.nt_plain_large },
         { "nt_rav_med", f.nt_rav_med / 2 },
         { "nt_plat_high_large", f.nt_plat_high_large / 2 },
         { "nt_plat_dark_med", f.nt_plat_dark_med / 2 },
         { "nt_plat_dark_small", f.nt_plat_dark_small / 2 },
         { "nt_plat_high_med", f.nt_plat_high_med / 2 },
         { "nt_hill_light_med", f.nt_hill_light_med },
         { "nt_hill_dark_small", f.nt_hill_dark_small / 2 },
      }
   end
   return {
      { "nt_plain_large", f.nt_plain_large },
      { "nt_rav_med", f.nt_rav_med },
      { "nt_plat_high_large", f.nt_plat_high_large / 1.5 },
      { "nt_plat_dark_med", f.nt_plat_dark_med / 1.5 },
      { "nt_plat_dark_small", f.nt_plat_dark_small / 1.5 },
      { "nt_plat_high_med", f.nt_plat_high_med / 1.5 },
      { "nt_hill_light_med", f.nt_hill_light_med },
      { "nt_hill_dark_small", f.nt_hill_dark_small },
   }
end

-- What covers the ground, by forest type.
local function forest_groups(forests: number, f: { [string]: number }): { { any } }
   if forests == TAIGA then
      return {
         { "forests_pinefir_big", f.frs_big / 8 },
         { "forests_spruce_big", f.frs_big / 8 },
         { "forests_pine_big", f.frs_big / 8 },
         { "forests_pine_big_2", f.frs_big / 8 },
         { "stones", f.stn1 },
         { "plain_big", f.pln_large },
         { "plain_medium", f.pln_mid },
         { "plain_small", f.pln_small },
         { "forests_spruce_medium", f.frs_mid / 6 },
         { "forests_pinefir_medium", f.frs_mid / 6 },
         { "forests_pine_medium", f.frs_mid / 6 },
         { "stones", f.stn2 },
         { "plain_big", f.pln_large },
         { "plain_medium", f.pln_mid },
         { "forests_pinefir_small", f.frs_small / 4 },
         { "forests_pine_small", f.frs_small / 4 },
         { "swamp_big", f.swamp_big },
         { "swamp_medium", f.swamp_medium },
         { "swamp_small", f.swamp_small },
         { "nt_birds", f.nt_birds * 2 },
      }
   elseif forests == BLACK_FOREST then
      return {
         { "nt_dark_for_large", f.nt_dark_for_large },
         { "nt_stones_med", f.stn1 / 2 },
         { "nt_dark_for_large", f.nt_dark_for_large },
         { "nt_dark_for_med_ani", f.nt_oak_bush_med / 1.5 },
         { "nt_mixed_small", f.nt_mixed_small / 3 },
         { "nt_mixed_med", f.nt_mixed_med / 3 },
         { "nt_mixed_large", f.nt_mixed_med / 1.5 },
         { "nt_dark_for_large", f.nt_dark_for_large },
         { "nt_oak_bush_small", f.nt_oak_bush_small },
         { "nt_birds", f.nt_birds * 2 },
      }
   elseif forests == COUNTRYSIDE then
      return {
         { "nt_farm_small", f.nt_farm_small },
         { "nt_dcr_var", f.nt_dcr_var },
         { "nt_plain_large", f.pln_large },
         { "nt_plain_med", f.pln_mid },
         { "nt_plain_small", f.pln_small },
         { "nt_stones_med", f.stn1 },
         { "nt_stones_small", f.stn2 },
         { "nt_farm_small", f.nt_farm_small },
         { "nt_dcr_rubble", f.nt_dcr_rubble },
         { "nt_mixed_small", f.nt_mixed_small / 6 },
         { "nt_mixed_med", f.nt_mixed_med / 2 },
         { "nt_dcr_med", f.nt_dcr_med / 2 },
         { "nt_birds", f.nt_birds * 1.5 },
      }
   end
   return {
      { "nt_plain_large", f.pln_large },
      { "nt_plain_med", f.pln_mid },
      { "nt_plain_small", f.pln_small },
      { "nt_stones_med", f.stn1 },
      { "nt_stones_small", f.stn2 },
      { "nt_plain_large", f.pln_large },
      { "nt_plain_med", f.pln_mid },
      { "nt_mixed_small", f.nt_mixed_small / 6 },
      { "nt_mixed_med", f.nt_mixed_med / 6 },
      { "nt_mixed_large", f.nt_mixed_med },
      { "nt_oak_bush_small", f.nt_oak_bush_small / 6 },
      { "nt_oak_bush_med", f.nt_oak_bush_med / 6 },
      { "nt_oak_bush_large", f.nt_oak_bush_med / 2 },
      { "nt_dcr_med", f.nt_dcr_med / 2 },
      { "nt_dcr_rubble", f.nt_dcr_rubble },
      { "nt_birds", f.nt_birds * 2 },
   }
end

local TAIGA_FORESTS = {
   "forests_pinefir_medium",
   "forests_spruce_medium",
   "forests_pine_medium",
   "forests_pinefir_big",
   "forests_spruce_big",
   "forests_pine_big",
   "forests_pine_big_2",
}

-- The reliefs the base game numbers, and the free-square sizes a rate counts on.
local RELIEFS = { 0, 1, 2, 3, 4, PERFECT_PLAIN }
local SIZES = { "small", "mid", "large", "huge" }

-- A forest type's groups as rate tables by relief. Each of the mod's
-- frequencies is a rate on one free-square size, so the formulas at one
-- unit of a size, the others none, give each group's rate on it.
local function rates(
   forests: number,
   groups: (number, { [string]: number }) -> { { any } }
): { [number]: { { any } } }
   local tables = {}
   for _, relief in ipairs(RELIEFS) do
      local rows = {}
      for index, size in ipairs(SIZES) do
         local unit = { 0, 0, 0, 0 }
         unit[index] = 1
         for at, group in
            ipairs(groups(forests, frequencies(relief, unit[1], unit[2], unit[3], unit[4])))
         do
            local row = rows[at] or { group[1], "small", 0 }
            if group[2] ~= 0 then
               row[2], row[3] = size, group[2]
            end
            rows[at] = row
         end
      end
      tables[relief] = rows
   end
   return tables
end

-- A start point's wood and stone: a wooded stone patch by the town, then
-- stone and wood further out, the nearest ring after the far one.
local function start_areas(
   stoneforest: string,
   stone: string,
   forest: { pick: { string }?, group: string? }
): { any }
   local function wood(distance: number, spread: number, count: number)
      return {
         group = forest.group,
         pick = forest.pick,
         distance = distance,
         spread = spread,
         count = count,
      }
   end
   return {
      { group = stoneforest, distance = 5, spread = 3 },
      { reserve = { 12, 15 } },
      { group = stone, distance = 33, spread = 3 },
      wood(33, 3, 2),
      { group = stone, distance = 19, spread = 2, count = 2 },
      wood(19, 2, 1),
      { group = stone, distance = 38, spread = 2 },
      { reserve = { 22, 18 } },
   }
end
-- Desert ground keeps the base game's patterns; its start areas are the mod's rings.
local DESERT_START = start_areas(
   "desert_forests_big",
   "desert_stones",
   { pick = { "desert_forests_medium", "desert_forests_big" } }
)

-- New Terrain: Classic's steps with the mod's values, which only it offers.
local GENERATOR = "new-terrain"
local ONLY = { GENERATOR }

local function forest_type(id: string, label: string, forests: number, start: { any })
   gen.value("forests", {
      id = id,
      label = label,
      generators = ONLY,
      data = {
         ["relief-patterns"] = { temperate = rates(forests, relief_groups) },
         ["forest-patterns"] = { temperate = rates(forests, forest_groups) },
         ["start-areas"] = { temperate = start, desert = DESERT_START },
      },
   })
end
forest_type(
   "new-terrain/mixed",
   "@randommap.foreststype.0",
   TEMPERATE,
   start_areas("nt_mixed_stones_med", "nt_stones_med", { group = "nt_mixed_large" })
)
forest_type(
   "new-terrain/taiga",
   "@randommap.foreststype.1",
   TAIGA,
   start_areas("stoneforests", "stones", { pick = TAIGA_FORESTS })
)
forest_type(
   "new-terrain/black-forest",
   "@randommap.foreststype.2",
   BLACK_FOREST,
   start_areas("nt_mixed_stones_med", "nt_stones_med", { group = "nt_oak_bush_large" })
)
forest_type(
   "new-terrain/countryside",
   "@randommap.foreststype.3",
   COUNTRYSIDE,
   start_areas("nt_mixed_stones_med", "nt_stones_med", { group = "nt_mixed_large" })
)

-- Below Large, eight start points at most, as Classic's sizes there.
gen.value("size", {
   id = "new-terrain/medium",
   label = "@map.size.big",
   value = 400,
   after = "normal",
   generators = ONLY,
   limits = { { field = "start-points", maximum = 8 } },
})
gen.value("size", {
   id = "new-terrain/very-large",
   label = "@map.size.verylarge",
   value = 560,
   after = "large",
   generators = ONLY,
})

-- The mod's terrain palettes paint autumn and spring, which Mixed mixes
-- too; Random keeps to the original's two.
gen.value("season", {
   id = "autumn",
   label = "@ui.map.season_autumn",
   value = 1,
   no_random = true,
   after = "summer",
   generators = ONLY,
})
gen.value("season", {
   id = "spring",
   label = "@ui.map.season_spring",
   value = 3,
   no_random = true,
   after = "winter",
   generators = ONLY,
})

local classic = gen.get "classic" :: gen.GeneratorDefinition
gen.register {
   id = GENERATOR,
   label = "@new-terrain.generator",
   fields = {
      "season",
      "shape",
      "relief",
      { id = "forests", default = "new-terrain/mixed" },
      "mines",
      "size",
   },
   steps = classic.steps,
   layout = classic.layout,
   limits = classic.limits,
}
