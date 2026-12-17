--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- What the interface is drawn from: the HUD's textures and materials, the
-- minimap's sprites and the menu's cadence.
local R = require "@original/rows"
local S = require "@original/sections"
type Node = R.Node

-- A section file's sections in every layer that has it, the lowest first,
-- so the topmost layer's of a name is the one kept: a Workshop mod that
-- adds HUD materials keeps them under an asset mod's whole hud.mat.
local function layered(path: string): { S.Named }
   local own = S.normalize(path)
   local files = {}
   for file in string.gmatch(coroutine.yield("layers", path) or "", "[^\n]+") do
      table.insert(files, 1, file)
   end
   local sections: { S.Named } = {}
   for _, file in ipairs(files) do
      local reader = S.reader(function(name: string): S.SectionFile
         local resolved: string = if name == own
            then file
            else coroutine.yield("resolve", name) or error(
               "Cossacks asset was not found: " .. name,
               0
            )
         return S.parse(name, coroutine.yield("text", resolved))
      end)
      for _, section in ipairs(reader.all(path)) do
         sections[#sections + 1] = section
      end
   end
   return sections
end

local function coordinates(n: Node): C3UiTextureCoordinatesRow
   return {
      image_width = R.num(n, "ImageW", 0),
      image_height = R.num(n, "ImageH", 0),
      x = R.num(n, "CoordX", 0),
      y = R.num(n, "CoordY", 0),
      width = R.num(n, "CoordW", 0),
      height = R.num(n, "CoordH", 0),
   }
end

local function sprite(n: Node): C3MinimapSpriteRow
   return {
      name = R.str(n, "Name"),
      width = R.num(n, "Width"),
      height = R.num(n, "Height"),
      left = R.num(n, "LeftTop.X"),
      top = R.num(n, "LeftTop.Y"),
      right = R.num(n, "RightBottom.X"),
      bottom = R.num(n, "RightBottom.Y"),
   }
end

local MINES = { gol = true, iro = true, coa = true }

return function(reader: R.Reader, data: C3AssetData)
   local textures, materials = {}, {}
   for index, section in ipairs(layered "data/hud/hud.tex") do
      textures[index] = {
         lib_texture_name = R.str(section.root, "LibTextureName", ""),
         image = R.opt_asset(section.root, "Image"),
      }
   end
   for index, section in ipairs(layered "data/hud/hud.mat") do
      materials[index] = {
         name = R.str(section.root, "Material.Name", ""),
         texture_name = R.str(section.root, "Material.LibTextureName", ""),
         coordinates = R.opt_rec(section.root, "Material.TextureCoord", coordinates),
      }
   end
   data.hud = { textures = textures, materials = materials }

   local minimap = reader.first "data/gui/minimap.cfg"
   data.minimap = {
      image_width = R.int(minimap, "ImageWidth"),
      image_height = R.int(minimap, "ImageHeight"),
      width = R.num(minimap, "Width"),
      height = R.num(minimap, "Height"),
      texture = R.need_asset(minimap, "PrimitiveCollection.Material.Texture.image"),
      sprites = R.list(minimap, "PrimitiveCollection.Items", sprite, true),
   }
   data.menu_progress_interval = R.num(reader.first "data/gui/menu.cfg", "ProgressInterval")

   -- The building hotkeys: a building action names a building by %nat% or
   -- %com% and its own part; the settings list the mines as one row, whose
   -- binding they share.
   local hotkeys: { C3BuildingHotkeyRow } = {}
   for _, entry in
      ipairs(R.items(reader.first "data/game/var/hotkeys.cfg", "$", function(n: Node)
         return n
      end))
   do
      local building = string.match(R.str(entry, "Action", ""), "^build|%%%a+%%(.+)$")
      if building then
         hotkeys[#hotkeys + 1] = {
            building = building,
            key = R.str(entry, "Key", ""),
            group = if MINES[building] then "min" else nil,
         }
      end
   end
   data.building_hotkeys = hotkeys
end
