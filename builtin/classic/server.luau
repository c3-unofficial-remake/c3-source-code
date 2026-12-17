--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Classic's server entry: the field catalog every
-- generator draws from, with the original's values, Classic's steps
-- (steps.luau), and Classic, the generator that runs them as the
-- original's Custom Game lists its settings; the defaults are the Custom
-- Game's. Random is the game's: a field that allows it lists it first, and
-- the steps are run with the value drawn.
local gen = require "@engine/gen"
local steps = require "@classic/steps"
local Setting = require("@lib/enums").SettingKind

local function values(field: string, list: { gen.ValueDefinition })
   for _, value in ipairs(list) do
      gen.value(field, value)
   end
end

-- A value's number is the original's: a size's cells a side, a relief's,
-- a density's, a season's. A shape's terrain type is the data the base
-- game's landmass needs. The generator's shapes 6 and 7 are swapped
-- against gui.txt's randommap.terraintype.6 Lakes and .7 Coast, which win
-- over new.txt's reverse order in every locale.
-- Mixed slices the map among every other season the generator offers.
-- Random draws summer or winter, as the original does.
gen.field {
   id = "season",
   label = "@customgame.text.season",
   kind = Setting.Choice,
   default = "summer",
   random = true,
}
values("season", {
   { id = "summer", label = "@ui.map.season_summer", value = 0 },
   { id = "winter", label = "@ui.map.season_winter", value = 2 },
   { id = "desert", label = "@ui.map.season_desert", value = 4, no_random = true },
   {
      id = "mixed",
      label = "@ui.map.season_mixed",
      value = 5,
      no_random = true,
      data = { ["season-regions"] = { mix = true } },
   },
})

gen.field {
   id = "shape",
   label = "@customgame.text.terraintype",
   kind = Setting.Choice,
   random = true,
}
local shapes = {
   "land",
   "mediterranean",
   "peninsulas",
   "islands",
   "continents",
   "continent",
   "coast",
   "lakes",
   "rivers",
}
local shape_labels = { 0, 1, 2, 3, 4, 5, 7, 6, 8 }

-- The original's masks seat eight at most; an adapter of a Workshop mod
-- whose maps seat more raises the limit. The shapes'
-- masks and labels are the game's own whatever a mod lays over them.
local ORIGINAL_STARTS = 8
for terrain, id in ipairs(shapes) do
   gen.value("shape", {
      id = id,
      label = `@game:randommap.terraintype.{shape_labels[terrain]}`,
      value = terrain - 1,
      data = { landmass = { terrain = terrain - 1 }, ["mask-starts"] = { terrain = terrain - 1 } },
      limits = { { field = "start-points", maximum = ORIGINAL_STARTS } },
   })
end

-- The original's Random relief is one of the five, never Perfect plain.
gen.field {
   id = "relief",
   label = "@customgame.text.relieftype",
   kind = Setting.Choice,
   default = "highlands",
   random = true,
}
values("relief", {
   { id = "plain", label = "@randommap.relieftype.0", value = 0 },
   { id = "low-mountains", label = "@randommap.relieftype.1", value = 1 },
   { id = "high-mountains", label = "@randommap.relieftype.2", value = 2 },
   { id = "highlands", label = "@randommap.relieftype.3", value = 3 },
   { id = "plateaus", label = "@randommap.relieftype.4", value = 4 },
   {
      id = "perfect-plain",
      label = "@randommap.relieftype.perfectplain",
      value = 6,
      no_random = true,
   },
})

-- What covers the ground, for a generator that offers forest types:
-- Classic's steps stand a type's pattern tables, and the original's
-- patterns where a generator shows no forest type. Classic shows none.
gen.field { id = "forests", label = "@ui.map.forests", kind = Setting.Choice, random = true }

gen.field {
   id = "mines",
   label = "@customgame.text.minerals",
   kind = Setting.Choice,
   default = "medium",
   random = true,
}
values("mines", {
   { id = "poor", label = "@randommap.minerals.0", value = 0 },
   { id = "medium", label = "@randommap.minerals.1", value = 1 },
   { id = "rich", label = "@randommap.minerals.2", value = 2 },
})

gen.field { id = "size", label = "@map.size", kind = Setting.Choice, default = "normal" }
-- Past the original's eight start points a map is Large at least: sixteen
-- points of a Workshop mod's masks stand about two thirds as far apart as
-- eight do, and Large keeps them as far apart as eight on Normal. A
-- generator's own sizes below Large take the same limit.
local crowded = { { field = "start-points", maximum = ORIGINAL_STARTS } }
-- Smallest first; the original lists Tiny last.
values("size", {
   { id = "tiny", label = "@map.size.tiny", value = 256, limits = crowded },
   { id = "normal", label = "@map.size.normal", value = 320, limits = crowded },
   { id = "large", label = "@map.size.large", value = 480 },
   { id = "huge", label = "@map.size.huge", value = 640 },
})

for _, step in ipairs(steps.steps) do
   gen.step(step)
end

gen.register {
   id = "classic",
   label = "@ui.map.generator_classic",
   fields = { "season", "shape", "relief", "mines", "size" },
   steps = steps.order,
   layout = steps.layout,
   limits = { { field = "start-points", maximum = ORIGINAL_STARTS } },
   -- The Workshop mod whose maps seat sixteen, which its adapter brings.
   -- Others that play on sixteen start points, as the AoP balance mod does,
   -- name its masks rather than bring their own, and need it too.
   more_starts = { { id = "workshop-3258435811", name = "Mod 16 Players" } },
}
