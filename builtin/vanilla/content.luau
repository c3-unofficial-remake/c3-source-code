--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- What an addon adds its content with: an object, actor
-- or material that is one of the original's with the addon's own fields
-- over it, and icons cut from an atlas. Called with a layer's asset data
-- and its addon's id, it returns the functions that add to that data; the
-- art they name is the addon's own, by its asset address.
local Base = require "@vanilla/base"
local extend = Base.extend

return function(data: C3AssetData, addon: string)
   local M = {}
   local object_names, objects =
      data.object_names :: { C3ObjectNameRow }, data.objects :: { C3ObjectRow }
   local actors = data.actors :: { C3ActorRow }
   local materials = data.materials :: { C3ObjectMaterialRow }
   local hud = data.hud :: C3HudRow
   local textures, icons = hud.textures :: { C3UiTextureRow }, hud.materials :: { C3UiMaterialRow }

   -- An object: an original's prop file under this name, with what it has
   -- of its own.
   function M.object(name: string, original: string, own: { [string]: any })
      local named = extend(original) {
         ActorProperty = { LODActorName = name, DefaultMeshName = name .. ".mesh" },
      }
      local row = Base.object(extend(named)(own))
      row.key = addon .. "/" .. name
      objects[#objects + 1] = row
      object_names[#object_names + 1] =
         { kind = "units", file_name = name, name = name, key = row.key }
   end

   -- An actor's clips: each its name and its first and last frame.
   function M.clips(list: { { any } }): { any }
      local rows = {}
      for index, clip in ipairs(list) do
         rows[index] = { Name = clip[1], First = clip[2], Last = clip[3], Kind = "morph" }
      end
      return rows
   end

   -- An actor: an original's actor file with this one's meshes, each the
   -- model of its name under the addon's models, static (osm) or skinned
   -- (oss), and its clips.
   function M.actor(
      name: string,
      original: string,
      format: string,
      meshes: { string },
      animations: { any },
      own: { [string]: any }?
   )
      local items = {}
      for index, mesh in ipairs(meshes) do
         items[index] = {
            Name = mesh .. ".mesh",
            LODList = {
               Items = {
                  {
                     MeshObjects = {
                        LoadFromFile = "@" .. addon .. "/models/" .. mesh .. "." .. format,
                     },
                  },
               },
            },
         }
      end
      local art =
         extend(original) { ActorList = { Items = items }, Animations = { Clips = animations } }
      local row = Base.actor(extend(art)(own or {}))
      row.lod_actor_name, row.material_library_interface_name = name, "units"
      actors[#actors + 1] = row
   end

   -- Every mesh of an object in one material.
   function M.meshes(material: string, count: number): { any }
      local list = {}
      for index = 1, count do
         list[index] = { DefaultMaterialName = material, UseableMaterials = { material } }
      end
      return list
   end

   -- What a hull carries: the original's part of that name with one skinned
   -- mesh, in a material and with clips of the addon's. cycles names the
   -- cycle library that moves it, where it is not the original's.
   function M.part(
      name: string,
      original: string,
      material: string,
      animations: { any },
      cycles: string?,
      own: { [string]: any }?
   )
      M.object(name, "data/objects/units/attach/" .. original .. ".prop", {
         MaterialProperty = { Mesh = M.meshes(material, 1) },
         FrameAnimationProperty = if cycles then { FrameAnimationCyclesLibName = cycles } else nil,
      })
      M.actor(
         name,
         "data/actors/units/attach/" .. original .. ".actor",
         "oss",
         { name },
         animations,
         own
      )
   end

   -- A ship's flag, numbered as the original's it flies as; it waves through
   -- its frames to the last.
   function M.flag(ship: string, original: string, material: string, last: number)
      M.part(
         ship .. (string.match(original, "_flag%d+$") :: string),
         original,
         material,
         M.clips { { "idle", 1, last } }
      )
   end

   -- A ship's sails: the original's of that name, a static mesh with cycles
   -- of its own name and these clips.
   function M.sail(ship: string, original: string, animations: { any })
      local name = ship .. "_sail"
      M.object(name, "data/objects/units/attach/" .. original .. ".prop", {
         MaterialProperty = { Mesh = M.meshes(ship .. "_sails", 1) },
         FrameAnimationProperty = { FrameAnimationCyclesLibName = name },
      })
      M.actor(
         name,
         "data/actors/units/attach/" .. original .. ".actor",
         "osm",
         { name },
         animations
      )
   end

   -- A unit material: a material section under this name, drawing the
   -- texture of its name under the addon's textures.
   function M.material(name: string, base: Base.Section)
      materials[#materials + 1] = Base.material(
         extend(base) {
            Material = {
               Name = name,
               Texture = { image = "@" .. addon .. "/textures/" .. name .. ".dds" },
            },
         },
         "units"
      )
   end

   -- An icon atlas: an image, by its asset address, of that size holding
   -- square icons in one row.
   -- It returns the function that names an icon by its place in the row.
   function M.icon(
      texture: string,
      image: string,
      width: number,
      height: number,
      size: number
   ): (string, number) -> ()
      textures[#textures + 1] = { lib_texture_name = texture, image = image }
      return function(name: string, cell: number)
         icons[#icons + 1] = {
            name = name,
            texture_name = texture,
            coordinates = {
               image_width = width,
               image_height = height,
               x = cell * size,
               width = size,
               height = size,
            },
         }
      end
   end

   return M
end
