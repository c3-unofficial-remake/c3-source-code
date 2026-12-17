--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- What the scene around the map is drawn and heard from: sounds, clouds,
-- decals, lens flares and water.
local R = require "@original/rows"
local Materials = require "@vanilla/assets/materials"
type Node = R.Node
local Words = require "@original/words"
local Enums = require "@lib/enums"
local M = {}

-- A material that is only its texture and how to sample it.
local function texture_material(n: Node): C3TextureMaterialRow
   return {
      name = R.str(n, "Material.Name", ""),
      texture = R.opt_asset(n, "Material.Texture.image"),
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
   }
end

local function texture_materials(reader: R.Reader, path: string): { C3TextureMaterialRow }
   local rows = {}
   for index, section in ipairs(reader.all(path)) do
      rows[index] = texture_material(section.root)
   end
   return rows
end

-- Sounds ---------------------------------------------------------------------
-- The bus a sound mixes on: its volume group's, else its library's. Of the
-- effects, the voices a selection and a move order play (selections, the
-- drummer's, the piper's and the officers' calls) mix apart.
local GROUP_BUSES = {
   svgmusic = Enums.AudioBus.Music,
   svgambient = Enums.AudioBus.Ambient,
   svginterface = Enums.AudioBus.Interface,
}
local LIBRARY_BUSES = {
   ambient = Enums.AudioBus.Ambient,
   interface = Enums.AudioBus.Interface,
   units = Enums.AudioBus.Sfx,
}
local VOICES = { drummer = true, bagpiper = true, officer1 = true, officer2 = true }
local function bus(group: string, library: string, name: string): C3AudioBus
   local by_group = GROUP_BUSES[string.lower(group)]
   if by_group then
      return by_group
   end
   if string.lower(group) == "svgsfx" then
      local word = string.lower(name)
      return if string.sub(word, 1, 6) == "select" or VOICES[word]
         then Enums.AudioBus.Voice
         else Enums.AudioBus.Sfx
   end
   return LIBRARY_BUSES[string.lower(library)]
      or error("Unknown Cossacks sound library '" .. library .. "'.", 0)
end

local SOUND_ROLES = {
   ["menu music"] = "bat1",
   ["battle music"] = "bat1",
   ["ambient atmosphere"] = "amb_atmosphere",
   ["ambient wind"] = "amb_wind",
   ["ambient town"] = "amb_towneur",
   ["ambient windmill"] = "amb_windmill",
   ["ambient sea"] = "amb_sea",
   ["alarm"] = "alarm",
   ["cancel"] = "cancel",
   ["construct"] = "construct",
   ["button click"] = "btnclick",
   ["chat message"] = "btnhover",
   -- A ping is a quiet bell: short against the alarm, a tone where the
   -- other short interface sounds are clicks and voices.
   ["ping"] = "selectship",
}

local function sound(n: Node, library: string): C3SoundRow
   local name, group = R.str(n, "Name", ""), R.str(n, "VolumeGroup", "")
   return {
      library = library,
      name = name,
      bus = bus(group, library, name),
      path = R.opt_asset(n, "Path"),
      def_priority = R.int(n, "DefPriority", 100),
      def_volume = R.num(n, "DefVolume", 1),
      def_frequency = R.int(n, "DefFrequency", -1),
      def_random_offset = R.int(n, "DefRandomOffset", 0),
   }
end

function M.sounds_catalog(reader: R.Reader, data: C3AssetData)
   local libraries = reader.all "data/sounds/sounds.slc"
   if #libraries == 0 then
      error("The Cossacks sound library has no entries.", 0)
   end
   local sounds = {}
   for _, entry in ipairs(libraries) do
      local library, file = R.str(entry.root, "NameLibrary"), R.str(entry.root, "FileNameLibrary")
      if not string.find(library, "%S") or not string.find(file, "%S") then
         error("The Cossacks sound library contains an invalid entry.", 0)
      end
      for _, section in ipairs(reader.all(file)) do
         local row = sound(section.root, library)
         if row.name and string.find(row.name, "%S") then
            sounds[#sounds + 1] = row
         end
      end
   end
   data.sounds = sounds
   -- The sounds the interface plays by what they are for.
   -- The original has no chat sound; its soft, unused button hover is ours.
   local roles = {}
   for name, sound in pairs(SOUND_ROLES) do
      roles[#roles + 1] = { name = name, sound = sound }
   end
   table.sort(roles, function(first, second)
      return (first.name :: string) < (second.name :: string)
   end)
   data.sound_roles = roles
end

-- Clouds ---------------------------------------------------------------------
local function cloud_preset(n: Node): C3CloudPresetRow
   return {
      material_name = R.str(n, "libmaterialname"),
      minimum_height = R.num(n, "minheight"),
      maximum_height = R.num(n, "maxheight"),
      minimum_width = R.num(n, "minwidth"),
      maximum_width = R.num(n, "maxwidth"),
      minimum_weather = R.int(n, "minweather"),
      maximum_weather = R.int(n, "maxweather"),
      minimum_up_height = R.num(n, "minupheight"),
      maximum_up_height = R.num(n, "maxupheight"),
      season = R.int(n, "Season"),
      priority = R.int(n, "Priority"),
      billboard_factor = R.num(n, "billboardfactor"),
      speed_factor = R.num(n, "speedfactor"),
   }
end

-- A cloud configuration with the materials and presets it names.
function M.clouds(reader: R.Reader, path: string): C3CloudConfigurationRow
   local n = reader.first(path)
   local presets = {}
   for index, section in ipairs(reader.all(R.str(n, "cloudscollection.loadfromfile"))) do
      presets[index] = cloud_preset(section.root)
   end
   return {
      visible = R.flag(n, "Visible", true),
      active = R.flag(n, "Active", true),
      horizon = R.num(n, "horizont", 5000),
      height = R.num(n, "Height", 0),
      speed_factor = R.num(n, "SpeedFactor", 10),
      cloud_counts = R.list(n, "cloudscount", R.as_integer),
      delta_create_times = R.list(n, "deltacreatetime", R.as_number),
      materials = texture_materials(reader, R.str(n, "materiallibraryinterface.loadfromfile")),
      presets = presets,
   }
end

-- Decals ---------------------------------------------------------------------
local function decal(n: Node): C3DecalRow
   return {
      name = R.str(n, "name", ""),
      width = R.num(n, "Decal.width", 1),
      height = R.num(n, "Decal.height", 1),
      material_name = R.str(n, "Decal.material.libmaterialname", ""),
      summer_material_name = R.str(n, "Decal.SummerLibMaterialName", ""),
      autumn_material_name = R.str(n, "Decal.AutumnLibMaterialName", ""),
      winter_material_name = R.str(n, "Decal.WinterLibMaterialName", ""),
      spring_material_name = R.str(n, "Decal.SpringLibMaterialName", ""),
   }
end

-- Lens flares ----------------------------------------------------------------
local function flare_image(n: Node): C3LensFlareImageRow
   return {
      image = R.need_asset(n, "Image"),
      brightness = R.num(n, "imagebrightness", 1),
      gamma = R.num(n, "ImageGamma", 1),
      disabled = R.flag(n, "Disabled", false),
   }
end

local function lens_flare(n: Node): C3LensFlareRow
   local glow = R.rec(n, "imgglow", flare_image)
   -- A flare without a ring image draws the one beside its glow, as its glow.
   local ring = R.opt_rec(n, "imgring", flare_image)
   if not ring or not ring.image then
      local beside = glow.image and string.match(string.lower(glow.image), "^(.*)%.glow%.tga$")
      if not beside then
         error(
            "Cossacks lens flare ring image is missing and cannot be derived from "
               .. tostring(glow.image),
            0
         )
      end
      ring = {
         image = R.asset(string.sub(glow.image :: string, 1, #beside) .. ".ring.tga"),
         brightness = glow.brightness,
         gamma = glow.gamma,
         disabled = glow.disabled,
      }
   end
   return {
      glow = glow,
      glow_secondary = R.rec(n, "imgglowsec", flare_image),
      rays = R.rec(n, "imgrays", flare_image),
      ring = ring,
      generated_secondary = R.rec(n, "imgsecondaries", flare_image),
      secondary0 = R.rec(n, "imgsec0", flare_image),
      secondary1 = R.rec(n, "imgsec1", flare_image),
      secondary2 = R.rec(n, "imgsec2", flare_image),
      secondary3 = R.rec(n, "imgsec3", flare_image),
      secondary4 = R.rec(n, "imgsec4", flare_image),
      secondary5 = R.rec(n, "imgsec5", flare_image),
   }
end

-- Water ----------------------------------------------------------------------
local function water(n: Node): C3WaterRow
   return {
      name = R.str(n, "Name", "default"),
      max_depth = R.num(n, "MaxDepth", 1),
      min_depth = R.num(n, "MinDepth", 0),
      max_alpha = R.num(n, "MaxAlpha", 1),
      hdr_multiplier = R.num(n, "HDRMultiplier", 1),
      tex_scale_s = R.num(n, "TexScaleS", 0.1),
      tex_scale_t = R.num(n, "TexScaleT", 0.01),
      speed = R.num(n, "Speed", 1),
      offset = R.num(n, "Offset", 0),
      height_map_enable = R.flag(n, "HeightMapEnable", true),
      diffuse_map_lib_material_name = R.str(n, "DiffuseMapLibMaterialName"),
      normal_map_lib_material_name = R.str(n, "NormalMapLibMaterialName"),
   }
end

function M.scenery_catalog(reader: R.Reader, data: C3AssetData)
   data.clouds = M.clouds(reader, "data/env/clouds/clouds.cfg")

   local decals = {}
   for index, section in ipairs(reader.all "data/terrain/decals/decals.lib") do
      decals[index] = decal(section.root)
   end
   data.decals = decals
   data.decal_materials = Materials.materials(reader, "data/terrain/decals/decals.mat", "", {})

   -- A map names its lens flare by the configuration's key: every
   -- configuration the game ships is one row.
   local flares = {}
   for file in string.gmatch(coroutine.yield("list", "data/env/flares"), "[^\n]+") do
      if string.find(string.lower(file), "%.cfg$") then
         local key = "data/env/flares/" .. file
         local flare = R.try(function(): C3LensFlareRow
            return lens_flare(reader.first(key))
         end)
         flare.key = key
         flares[#flares + 1] = flare
      end
   end
   data.lens_flares = flares

   local library = reader.first "data/water/water.lib"
   local file = R.str(library, "MaterialLibraryFileName")
   data.water = {
      waters = R.opt_list(library, "waters", water),
      default_water_index = R.int(library, "DefaultWaterIndex", 0),
      materials = string.find(file, "%S") and texture_materials(reader, file) or nil,
   }
end

return M
