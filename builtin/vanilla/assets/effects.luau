--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The effect catalog: the effect tree, every sprite and trail source with
-- the defaults it references, and the effect materials.
local R = require "@original/rows"
local Materials = require "@vanilla/assets/materials"
local Words = require "@original/words"
type Node = R.Node

-- Authored effect-tree vectors often set a single component.
local function vector(n: Node): C3EffectVectorRow
   return { x = R.opt_num(n, "X") or 0, y = R.opt_num(n, "Y") or 0, z = R.opt_num(n, "Z") or 0 }
end

local function vector3(n: Node)
   return { x = R.num(n, "x"), y = R.num(n, "y"), z = R.num(n, "z") }
end

local function vector4(n: Node)
   return { x = R.num(n, "x"), y = R.num(n, "y"), z = R.num(n, "z"), w = R.num(n, "w") }
end

local function child(n: Node): C3EffectChildRow
   return {
      source_name = R.str(n, "SourceName"),
      rand_mirror_u = R.int(n, "RandMirrorU", 0),
      rand_mirror_v = R.int(n, "RandMirrorV", 0),
      rand_position = R.int(n, "RandPosition", 0),
      rand_position_start = R.opt_rec(n, "RandPositionStart", vector),
      rand_position_stop = R.opt_rec(n, "RandPositionStop", vector),
      rand_scale = R.int(n, "RandScale", 0),
      rand_scale_start = R.opt_rec(n, "RandScaleStart", vector),
      rand_scale_stop = R.opt_rec(n, "RandScaleStop", vector),
      rand_animation = R.int(n, "RandAnimation", 0),
      rand_frame_rate = R.int(n, "RandFrameRate", 0),
      rand_frame_rate_start = R.num(n, "RandFrameRateStart", 0),
      rand_frame_rate_stop = R.num(n, "RandFrameRateStop", 0),
      rand_pixel_ratio = R.int(n, "RandPixelRatio", 0),
      rand_pixel_ratio_start = R.num(n, "RandPixelRatioStart", 0),
      rand_pixel_ratio_stop = R.num(n, "RandPixelRatioStop", 0),
   }
end

local function group(n: Node): C3EffectGroupRow
   return {
      effect_name = R.str(n, "EffectName"),
      lib_effects = R.list(n, "LibEffects", child),
      effect_offset = R.opt_rec(n, "EffectOffset", vector),
      owner_pitch = R.opt_num(n, "OwnerPitch") or 0,
   }
end

local function animation(n: Node): C3EffectAnimationRow
   return {
      start_frame = R.int(n, "StartFrame"),
      end_frame = R.int(n, "EndFrame"),
      frame_width = R.int(n, "FrameWidth"),
      frame_height = R.int(n, "FrameHeight"),
      image_width = R.int(n, "ImageWidth"),
      image_height = R.int(n, "ImageHeight"),
      lib_material_name = R.str(n, "LibMaterialName"),
      uniforms = R.opt_list(n, "Uniforms", function(uniform: Node): C3EffectUniformRow
         return {
            u_index = R.int(uniform, "UIndex"),
            u_value = R.list(uniform, "UValue", function(value: Node): C3EffectUniformValueRow
               return { x = R.num(value, "X") }
            end),
         }
      end),
   }
end

-- A sprite source; what its file leaves out comes from the defaults it
-- references.
local function sprite(n: Node): C3EffectSpriteRow
   return {
      animations = R.list(n, "Animations", animation),
      animation_mode = R.str(n, "AnimationMode"),
      on_end_frame_state = R.opt_str(n, "OnEndFrameState"),
      on_end_frame_hide = R.flag(n, "OnEndFrameHide", false),
      on_end_frame_free = R.flag(n, "OnEndFrameFree", false),
      on_end_frame_disable = R.flag(n, "OnEndFrameDisable", false),
      pixel_ratio = R.num(n, "PixelRatio"),
      frame_rate = R.num(n, "FrameRate"),
      mirror_u = R.flag(n, "MirrorU"),
      mirror_v = R.flag(n, "MirrorV"),
      axis_aligned = R.flag(n, "AxisAligned"),
      axis_aligned_to_cam_ang = R.list(
         n,
         "AxisAlignedToCamAng",
         function(angle: Node): C3EffectAngleRow
            return {
               x = R.num(angle, "X"),
               y = R.num(angle, "Y"),
               z = R.num(angle, "Z"),
               w = R.num(angle, "W"),
            }
         end
      ),
      birth_time = R.num(n, "BirthTime"),
      use_life_color = R.flag(n, "UseLifeColor", false),
      no_z_test = R.flag(n, "NoZTest", false),
      alpha_disabled = R.flag(n, "AlphaDisabled", false),
      scale = R.opt_rec(n, "Scale", vector),
      alpha_time = R.opt_num(n, "AlphaTime") or 0,
      alpha_power = R.opt_num(n, "AlphaPower") or 0,
      alpha_start_factor = R.opt_num(n, "AlphaStartFactor") or 0,
      alpha_end_factor = R.opt_num(n, "AlphaEndFactor") or 0,
      position = R.rec(n, "Position", vector3),
      rotation = R.num(n, "Rotation"),
      start_color = R.rec(n, "StartColor", vector4),
      life_color = R.rec(n, "LifeColor", vector4),
      end_color = R.rec(n, "EndColor", vector4),
      start_time = R.num(n, "StartTime"),
      life_time = R.num(n, "LifeTime"),
      end_time = R.num(n, "EndTime"),
      time_loop = R.flag(n, "TimeLoop"),
      time_loop_backward = R.flag(n, "TimeLoopBackward"),
      lerp_scale = R.flag(n, "LerpScale"),
      start_scale = R.num(n, "StartScale"),
      end_scale = R.num(n, "EndScale"),
      lerp_rotation = R.flag(n, "LerpRotation"),
      start_rotation = R.num(n, "StartRotation"),
      end_rotation = R.num(n, "EndRotation"),
      polygon_offset_factor = R.opt_num(n, "PolygonOffsetFactor") or 0,
      polygon_offset_units = R.opt_num(n, "PolygonOffsetUnits") or 0,
   }
end

local function trail(n: Node): C3TrailDefinition
   return {
      vert_limit = R.int(n, "VertLimit"),
      time_limit = R.num(n, "TimeLimit"),
      min_distance = R.num(n, "MinDistance"),
      alpha = R.num(n, "Alpha"),
      alpha_fade = R.flag(n, "AlphaFade"),
      uv_scale = R.num(n, "UVScale"),
      mark_style = R.str(n, "MarkStyle"),
      mark_width = R.num(n, "MarkWidth"),
      z_write = R.flag(n, "ZWrite"),
      z_test = R.flag(n, "ZTest"),
      lib_material_name = R.str(n, "LibMaterialName"),
      use_diff = R.flag(n, "UseDiff"),
      diffuse = R.rec(n, "Diffuse", vector4),
   }
end

local function material(n: Node): C3EffectMaterialRow
   return {
      name = R.str(n, "Material.Name"),
      texture = R.need_asset(n, "Material.Texture.Image"),
      blending_mode = R.enum(n, "Material.BlendingMode", Words.blend, "bmTransparency"),
      ambient = R.opt_rec(n, "Material.FrontProperties.Ambient", Materials.color),
      diffuse = R.opt_rec(n, "Material.FrontProperties.Diffuse", Materials.color),
      emission = R.opt_rec(n, "Material.FrontProperties.Emission", Materials.color),
      specular = R.opt_rec(n, "Material.FrontProperties.Specular", Materials.color),
      shininess = R.opt_num(n, "Material.FrontProperties.Shininess") or 0,
      extra_textures = R.opt_list(
         n,
         "Material.ShaderTexEx.List",
         function(texture: Node): C3EffectTextureRow
            return { lib_name = R.str(texture, "LibName"), tex_index = R.int(texture, "TexIndex") }
         end
      ),
   }
end

return function(reader: R.Reader, data: C3AssetData)
   data.effects = R.list(reader.first "data/pfx/fx.tree", "EffectLibrary", group)

   -- A trail is a strip its projectile draws; any other source is a sprite.
   local sources = {}
   for _, section in ipairs(reader.all "data/pfx/source.pfx") do
      local name = R.opt_str(section.root, "LibSourceName")
      if name and name ~= "" then
         local manager = R.opt_str(section.root, "LibManagerName")
         local source = R.try(function(): C3EffectSourceRow
            if manager == "trailbullet" then
               return { trail = R.rec(section.root, "Trail", trail) }
            end
            return {
               lib_manager_name = R.str(section.root, "LibManagerName"),
               animated_sprite = R.rec(section.root, "AnimatedSprite", sprite),
            }
         end)
         source.lib_source_name, source.lib_manager_name, source.is_trail =
            name, manager, manager == "trailbullet"
         sources[#sources + 1] = source
      end
   end
   data.effect_sources = sources

   local materials = {}
   for index, section in ipairs(reader.all "data/pfx/material.mat") do
      materials[index] = material(section.root)
   end
   data.effect_materials = materials
end
