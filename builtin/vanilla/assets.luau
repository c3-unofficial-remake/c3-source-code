--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The base game's assets, as the asset stage's first layer: every catalog
-- built from the original's data files, and the assets the engine asks
-- for by what they are for. The host answers "list" with the names in a
-- folder of the game, "file" with the file a path names and "folder" with
-- a folder of the game; the section files come through the reader.
local S = require "@original/sections"
local Assets = require "@lib/assets"
local Materials = require "@vanilla/assets/materials"
local Scenery = require "@vanilla/assets/scenery"
local Texts = require "@vanilla/assets/texts"
local data: C3AssetData = ...

-- What builds each catalog into the stage's data, in this order.
local CATALOGS: { { name: string, build: (S.Reader, C3AssetData) -> () } } = {
   { name = "objects", build = require("@vanilla/assets/objects").build },
   { name = "materials", build = Materials.materials_catalog },
   { name = "effects", build = require "@vanilla/assets/effects" },
   { name = "sounds", build = Scenery.sounds_catalog },
   { name = "scenery", build = Scenery.scenery_catalog },
   { name = "environment", build = require "@vanilla/assets/environment" },
   { name = "terrain", build = require "@vanilla/assets/terrain" },
   { name = "interface", build = require "@vanilla/assets/interface" },
   { name = "texts", build = Texts.texts },
   { name = "missions", build = Texts.missions },
}

-- The assets the engine asks for by what they are for.
local NAMED = {
   ["moon disk"] = "data/env/flares/textures/moon.bmp",
   ["moon glow"] = "data/env/flares/textures/moon.glow.tga",
   ["cursor default"] = "data/cursors/textures/bmp/default.bmp",
   ["cursor attack"] = "data/cursors/textures/bmp/attack.bmp",
   ["cursor capture"] = "data/cursors/textures/bmp/capture.bmp",
   ["cursor captureattack"] = "data/cursors/textures/bmp/captureattack.bmp",
   ["cursor wait"] = "data/cursors/textures/bmp/wait.bmp",
   ["cursor patrol"] = "data/cursors/textures/bmp/patrol.bmp",
   ["cursor artillery"] = "data/cursors/textures/bmp/artillery.bmp",
   ["cursor guardactive"] = "data/cursors/textures/bmp/guardactive.bmp",
   ["cursor guardnotactive"] = "data/cursors/textures/bmp/guardnotactive.bmp",
   ["cursor gainfood"] = "data/cursors/textures/bmp/gainfood.bmp",
   ["cursor gainwood"] = "data/cursors/textures/bmp/gainwood.bmp",
   ["cursor gainstone"] = "data/cursors/textures/bmp/gainstone.bmp",
   ["cursor construct"] = "data/cursors/textures/bmp/construct.bmp",
   ["cursor gotomine"] = "data/cursors/textures/bmp/gotomine.bmp",
   -- The terrain's fragment shader, for its shadow sampling kernel.
   ["terrain shader"] = "data/shaders/obj/hf.pvl.smx9.frag",
   ["balloon model"] = "data/actors/misc/balloon.osm",
   ["balloon rope model"] = "data/actors/misc/balloona.osm",
   ["formation square"] = "data/brushes/textures/stretch/stretch.brush.square.dds",
   ["formation arrow"] = "data/brushes/textures/stretch/stretch.arrow.dds",
   ["formation move arrow"] = "data/brushes/textures/stretch/stretch.brush.move.arrow.dds",
}

-- The rows of the catalogs the engine asks for by what they are for: the
-- original's objects by their base names, its effects and clips by theirs.
local NAMED_ROWS = {
   ["rally point"] = "rallypoint",
   ["move arrow"] = "movearrow",
   ["buoy"] = "bui",
   ["peace border"] = "ptborder",
   ["peace border water"] = "ptborderwater",
   -- A damaged building's smoke.
   ["building smoke"] = "buildingsmoke",
   -- The balloon's actor and its ropes child.
   ["balloon actor"] = "balloon",
   ["balloon ropes"] = "balloona",
   -- The balloon's clips: inflating, its ropes fading, flying.
   ["balloon inflate clip"] = "transform",
   ["balloon ropes clip"] = "rope",
   ["balloon fly clip"] = "fly",
   -- The cloud materials the fog of war draws (ours: the original has no
   -- fog clouds).
   ["fog cloud soft"] = "soft1",
   ["fog cloud volume"] = "volume1",
}

local reader = require "@vanilla/assets/reader"

data.maps_folder = coroutine.yield("folder", "data/maps")
local named, errors = data.named :: { C3NamedAssetRow }, data.errors :: { C3AssetErrorRow }
for name, asset in pairs(NAMED) do
   named[#named + 1] = { name = name, asset = Assets.asset(asset) }
end
for name, value in pairs(NAMED_ROWS) do
   named[#named + 1] = { name = name, value = value }
end
table.sort(named, function(first, second)
   return (first.name :: string) < (second.name :: string)
end)
-- A catalog whose files do not map fails whoever needs it, not the others.
for _, catalog in ipairs(CATALOGS) do
   local built, message: any = pcall(catalog.build, reader, data)
   if not built then
      errors[#errors + 1] = { catalog = catalog.name, message = tostring(message) }
   end
end
