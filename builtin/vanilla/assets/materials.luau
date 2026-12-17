--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The materials objects draw with: every material of every library the
-- registry names, and the brush materials selection marks use.
local R = require "@original/rows"
type Node = R.Node
local Words = require "@original/words"
local M = {}

function M.color(n: Node): C3MaterialColorRow
   return {
      red = R.num(n, "Red"),
      green = R.num(n, "Green"),
      blue = R.num(n, "Blue"),
      alpha = R.num(n, "Alpha"),
   }
end

function M.material(n: Node, library: string): C3ObjectMaterialRow
   return {
      library = library,
      name = R.str(n, "Material.Name", ""),
      texture = R.opt_asset(n, "Material.Texture.image"),
      blending_mode = R.enum(n, "Material.BlendingMode", Words.blend, "bmOpaque"),
      face_culling = R.enum(n, "Material.FaceCulling", Words.culling, "fcBufferDefault"),
      texture_format = R.enum(
         n,
         "Material.Texture.textureformat",
         Words.texture_format,
         "tfDefault"
      ),
      no_lighting = R.flag(n, "Material.MaterialOptions.moNoLighting", false),
      texture_scale_x = R.num(n, "Material.TextureScale.X", 1),
      texture_scale_y = R.num(n, "Material.TextureScale.Y", 1),
      texture_offset_x = R.num(n, "Material.TextureOffset.X", 0),
      texture_offset_y = R.num(n, "Material.TextureOffset.Y", 0),
      ambient = R.rec(n, "Material.FrontProperties.Ambient", M.color),
      diffuse = R.rec(n, "Material.FrontProperties.Diffuse", M.color),
      emission = R.rec(n, "Material.FrontProperties.Emission", M.color),
      specular = R.rec(n, "Material.FrontProperties.Specular", M.color),
      shininess = R.num(n, "Material.FrontProperties.Shininess", 16),
      min_filter = R.enum(
         n,
         "Material.Texture.minfilter",
         Words.min_filter,
         "miLinearMipmapLinear"
      ),
      mag_filter = R.enum(n, "Material.Texture.magfilter", Words.mag_filter, "maLinear"),
      texture_wrap = R.enum(n, "Material.Texture.texturewrap", Words.wrap, "twBoth"),
      filtering_quality = R.enum(
         n,
         "Material.Texture.filteringquality",
         Words.quality,
         "tfIsotropic"
      ),
      ignore_dds_detail_level = R.flag(n, "Material.Texture.IgnoreDDSDetailLevel", false),
   }
end

-- Every named material of a file's sections, under its library's name.
function M.materials(
   reader: R.Reader,
   path: string,
   library: string,
   into: { C3ObjectMaterialRow }
): { C3ObjectMaterialRow }
   for _, section in ipairs(reader.all(path)) do
      local row = M.material(section.root, library)
      if row.name ~= "" then
         into[#into + 1] = row
      end
   end
   return into
end

function M.materials_catalog(reader: R.Reader, data: C3AssetData)
   local rows = {}
   for _, entry in ipairs(reader.all "data/materials/materials.lib") do
      local library = R.str(entry.root, "MaterialLibraryInterfaceName")
      local file = R.str(entry.root, "MaterialLibraryInterfaceFileName")
      if string.find(file, "%S") then
         M.materials(reader, file, library, rows)
      end
   end
   data.materials = rows
   data.brush_materials = M.materials(reader, "data/brushes/brushes.mat", "", {})
end

return M
