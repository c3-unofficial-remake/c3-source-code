--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The maps of Mod 16 Players (Workshop 3258435811), which this addon
-- adapts: one Shape, the mod's maps, under which a Map of the mod's 54
-- hand-drawn maps shows, each named in this addon's texts and taking the start
-- points its masks seat. Classic and New Terrain both offer it, and with
-- it take sixteen start points; the original's shapes still take eight.
-- The mod's own reordering of the terrain types, its placeholder masks
-- and its names for them are not read.
local gen = require "@engine/gen"
local steps = require "@classic/steps"
local Setting = require("@lib/enums").SettingKind

local FOLDER = "@workshop-3258435811/data/gen/terrainmasks.dlc5/"
local MAPS = 54
local SHAPE, MAP = "sixteen-players/maps", "sixteen-players/map"
local GENERATORS = { "classic", "new-terrain" }

gen.field {
   id = MAP,
   label = "@sixteen-players.map",
   kind = Setting.Choice,
   default = "random",
   random = true,
}
local most = 0
for index = 0, MAPS - 1 do
   -- A map's masks, a count of players each, some in variants the seed draws among.
   local files, masks = {}, {}
   for _, file in ipairs(gen.files(FOLDER .. string.format("%02d_Map", index))) do
      if string.find(string.lower(file), "%.tga$") then
         files[#files + 1] = file
         masks[#masks + 1] = { name = string.match(file, "([^/]+)$") :: string, file = file }
      end
   end
   local seats = steps.most_seats({ path = FOLDER, masks = masks } :: any)
   if seats > 0 then
      most = math.max(most, seats)
      gen.value(MAP, {
         id = `sixteen-players/{index}`,
         label = `@sixteen-players.map.{index}`,
         value = index,
         generators = GENERATORS,
         limits = { { field = "start-points", maximum = seats } },
         data = { landmass = { masks = files } },
      })
   end
end

-- A copy of the mod without its maps brings none.
if most == 0 then
   return
end

-- The steps take the picked map's masks (steps.luau settings).
gen.value("shape", {
   id = SHAPE,
   label = "@sixteen-players.shape",
   value = 9,
   generators = GENERATORS,
   data = { landmass = { from = MAP }, ["mask-starts"] = { from = MAP } },
})

-- The Map shows after the Shape while the mod's shape is picked; the
-- limits then hold its maps' start points. Each generator that offers the
-- shape takes as many start points as the maps seat; New Terrain runs its
-- entry first where it is on.
local transformer: gen.FormTransformer = {
   id = "sixteen-players/map",
   before = { "limits" },
   fields = { MAP },
   run = function(form, settings)
      if settings.shape == SHAPE then
         form.insert(MAP, { after = "shape" })
      end
   end,
}
for _, id in ipairs(GENERATORS) do
   local generator = gen.get(id)
   if generator then
      local transforms = generator.transforms or {}
      table.insert(transforms, transformer)
      generator.transforms = transforms
      for _, limit in ipairs(generator.limits or {}) do
         if limit.field == "start-points" then
            limit.maximum = math.max(limit.maximum or 0, most)
         end
      end
   end
end
