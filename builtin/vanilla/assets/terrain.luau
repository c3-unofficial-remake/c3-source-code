--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The terrain's palettes: the season presets, the tile blocks, the tile
-- materials and the alpha textures they blend with.
local R = require "@original/rows"
local Materials = require "@vanilla/assets/materials"
type Node = R.Node

local function tile_block(n: Node): C3TerrainTileBlockRow
   return {
      tile_block_name = R.str(n, "TileBlockName", ""),
      rows = R.int(n, "Rows", 8),
      columns = R.int(n, "Cols", 8),
      alpha_tile_size = R.int(n, "AlphaTileSize", 64),
      alpha_rows = R.int(n, "AlphaRows", 4),
      alpha_columns = R.int(n, "AlphaCols", 8),
      tile_x_offset = R.num(n, "TileXOffset", 0.1),
      tile_y_offset = R.num(n, "TileYOffset", 0.2),
      angle_x = R.num(n, "AngleX", 0),
      angle_z = R.num(n, "AngleZ", 0),
   }
end

return function(reader: R.Reader, data: C3AssetData)
   local presets = {}
   for index, section in ipairs(reader.all "data/terrain/tiles/terrain.presets") do
      presets[index] = {
         set_name = R.str(section.root, "SetName", ""),
         default_index = R.int(section.root, "DefaultIndex", 0),
         blocks = R.list(section.root, "Blocks", function(block: Node)
            return R.str(block, "TileBlock", "")
         end),
      }
   end

   local blocks = {}
   for index, section in ipairs(reader.all "data/terrain/tiles/tiles.lib") do
      blocks[index] = tile_block(section.root)
   end

   -- A tile material blends with the alpha texture of its second texture's
   -- name: the reference alpha material of that name, else the tile
   -- textures' own bitmap.
   local alphas: { C3TerrainAlphaRow }, known: { [string]: boolean } = {}, {}
   for _, section in ipairs(reader.all "data/terrain/ref/reftilealpha.mat") do
      local material = Materials.material(section.root, "")
      local name = material.name or ""
      if name ~= "" and material.texture then
         alphas[#alphas + 1] = { name = name, texture = material.texture }
         known[string.lower(name)] = true
      end
   end
   local materials: { C3TerrainMaterialRow } = {}
   for _, section in ipairs(reader.all "data/terrain/tiles/tiles.mat") do
      local material = Materials.material(section.root, "")
      if material.name ~= "" then
         local alpha = R.str(section.root, "Material.Texture2Name", "alpha")
         if alpha == "" then
            alpha = "alpha"
         end
         -- A tile blending with alphavert is a cliff; the editor paints neither
         -- those nor the deposit holes (alphanull) nor the original's test tiles.
         local steep = string.lower(alpha) == "alphavert"
         materials[#materials + 1] = {
            name = material.name,
            texture = material.texture,
            alpha_texture_name = alpha,
            steep = steep,
            paintable = not steep
               and string.lower(alpha) ~= "alphanull"
               and string.sub(string.lower(material.name or ""), 1, 4) ~= "test",
         }
         if not known[string.lower(alpha)] then
            known[string.lower(alpha)] = true
            alphas[#alphas + 1] = {
               name = alpha,
               texture = R.asset("data/terrain/tiles/textures/" .. alpha .. ".bmp"),
            }
         end
      end
   end
   data.terrain = { presets = presets, blocks = blocks, materials = materials, alphas = alphas }
end
