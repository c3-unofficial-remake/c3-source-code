--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- What a scene is lit and coloured from: the default environment with the
-- files it names, the colour tables, the default light and camera, the
-- post effects and the render profile.
local S = require "@original/sections"
local R = require "@original/rows"
local Materials = require "@vanilla/assets/materials"
local Scenery = require "@vanilla/assets/scenery"
local Words = require "@original/words"
type Node = R.Node

local function vector3(n: Node): C3Vector3Row
   return { x = R.num(n, "X", 1), y = R.num(n, "Y", 1), z = R.num(n, "Z", 1) }
end

local function vector4(n: Node): C3Vector4Row
   return { x = R.num(n, "X", 0), y = R.num(n, "Y", 0), z = R.num(n, "Z", 0), w = R.num(n, "W", 1) }
end

-- "r,g,b,a" in bytes.
local function byte_color(value: Node, path: string): C3ByteColorRow
   local raw = R.text(value, path)
   local channels = {}
   for channel in string.gmatch(raw .. ",", "([^,]*),") do
      local byte = string.find(channel, "^%s*%+?%d+%s*$") and tonumber(channel)
      if not byte or byte > 255 then
         error("Invalid Cossacks byte color `" .. raw .. "`", 0)
      end
      channels[#channels + 1] = byte
   end
   if #channels ~= 4 then
      error("Invalid Cossacks byte color `" .. raw .. "`", 0)
   end
   return { red = channels[1], green = channels[2], blue = channels[3], alpha = channels[4] }
end

local function static_appearance(n: Node): C3StaticEnvironmentAppearanceRow
   return {
      sky_dome_horizon = R.rec(n, "SkyDomeHorizon", byte_color),
      sky_dome_top = R.rec(n, "SkyDomeTop", byte_color),
      ambient = R.rec(n, "Ambient", byte_color),
      cloud_color = R.rec(n, "CloudColor", byte_color),
      light_ambient = R.rec(n, "LSAmbient", byte_color),
      light_diffuse = R.rec(n, "LSDiffuse", byte_color),
      light_specular = R.rec(n, "LSSpecular", byte_color),
      moon_ambient = R.rec(n, "MoonAmbient", byte_color),
      moon_diffuse = R.rec(n, "MoonDiffuse", byte_color),
      moon_specular = R.rec(n, "MoonSpecular", byte_color),
      shadow_blending_diffuse = R.rec(n, "ShadowBlendingDiffuse", byte_color),
      space_height_scale = R.num(n, "SpaceHeightScale"),
   }
end

local function post_effect(n: Node): C3PostEffectRow
   return {
      enabled = R.flag(n, "Enabled", true),
      blur_offset = R.num(n, "BlurOffset", 0.00392156862745098),
      blur_num_passes = R.int(n, "BlurNumPasses", 5),
      hdr_num_passes = R.int(n, "HDRNumPasses", 5),
      tone_hdr_intensity = R.num(n, "TMHDRIntencity", 1.5),
      tone_bright_max = R.num(n, "TMBrightMax", 1),
      tone_color = R.rec(n, "TMMulColor", vector4),
      blur_opacity = R.num(n, "TMBlurOpacity", 0.0390625),
      hdr_filter_color = R.rec(n, "HDRFilterColor", vector4),
      hdr_filter_start = R.num(n, "HDRFilterStart", 0),
      hdr_filter_end = R.num(n, "HDRFilterEnd", 1),
      hdr_smooth_start = R.num(n, "HDRSmoothStart", 0),
      hdr_smooth_end = R.num(n, "HDRSmoothEnd", 1),
      contrast_enabled = R.flag(n, "ContrastEnabled", true),
      brightness = R.num(n, "ContrastBright", 1),
      saturation = R.num(n, "ContrastSaturate", 1),
      contrast = R.num(n, "ContrastContrast", 0.95),
      average_luminance_red = R.num(n, "ContrastAvgLumR", 0.5),
      average_luminance_green = R.num(n, "ContrastAvgLumG", 0.5),
      average_luminance_blue = R.num(n, "ContrastAvgLumB", 0.5),
      after_blur = R.num(n, "ContrastAfterBlur", 0),
      vignette_inner = R.num(n, "ContrastVignetteInner", 0.9),
      vignette_outer = R.num(n, "ContrastVignetteOuter", 1.9),
      vignette_adjust = R.num(n, "ContrastVignetteAdjust", 1),
      depth_of_field_enabled = R.flag(n, "DOFEnable", false),
      depth_of_field_focus = R.num(n, "FocalLength", 128),
      depth_of_field_near_range = R.num(n, "FocalDNear", 256),
      depth_of_field_far_range = R.num(n, "FocalDFar", 256),
      ssao_depth_multiplier = R.num(n, "SSAODepthMul", 0.25),
      ssao_depth_tolerance = R.num(n, "SSAODepthTolerance", 0),
      ssao_cap = R.num(n, "SSAOCap", 0.75),
      ssao_multiplier = R.num(n, "SSAOMultiplier", 5000),
      ssao_range = R.num(n, "SSAORange", 20),
      ssao_tone_hdr_multiplier = R.num(n, "SSAOToneHDRIntMul", 1),
      ssao_color = R.rec(n, "SSAOColor", vector4),
   }
end

local function light(n: Node): C3DefaultLightRow
   return {
      ambient = R.rec(n, "Ambient", Materials.color),
      diffuse = R.rec(n, "Diffuse", Materials.color),
      specular = R.rec(n, "Specular", Materials.color),
      constant_attenuation = R.num(n, "ConstAttenuation", 1),
      linear_attenuation = R.num(n, "LinearAttenuation", 0),
      quadratic_attenuation = R.num(n, "QuadraticAttenuation", 0),
      light_style = R.enum(n, "LightStyle", Words.light_style),
      shining = R.flag(n, "Shining", true),
      spot_cutoff = R.num(n, "SpotCutOff", 180),
      spot_exponent = R.num(n, "SpotExponent", 0),
      position = R.rec(n, "Position", vector4),
      spot_direction = R.rec(n, "SpotDirection", vector4),
      name = R.str(n, "Name", ""),
   }
end

local function date_time(n: Node): C3DefaultDateTimeRow
   return {
      year = R.int(n, "Year"),
      month = R.int(n, "Month"),
      day = R.int(n, "Day"),
      hour = R.int(n, "Hour"),
      minute = R.int(n, "Minute"),
      second = R.int(n, "Second"),
      speed_factor = R.num(n, "SpeedFactor"),
      normal_speed_factor = R.num(n, "NormalSpeedFactor"),
   }
end

local function skydome_band(n: Node): C3DefaultSkydomeBandRow
   return {
      start_angle = R.num(n, "StartAngle"),
      stop_angle = R.num(n, "StopAngle"),
      start_color = R.rec(n, "StartColor", Materials.color),
      slices = R.int(n, "Slices"),
      stacks = R.int(n, "Stacks"),
   }
end

local function stars(n: Node): C3DefaultStarsRow
   return {
      visible = R.flag(n, "Visible", true),
      active = R.flag(n, "Active", true),
      twinkle = R.flag(n, "Twinkle", true),
      radius = R.num(n, "Radius", 1),
      maximum_count = R.int(n, "MaxStarsCount"),
      start_hour = R.int(n, "StartHour"),
      end_hour = R.int(n, "EndHour"),
   }
end

local function skydome(reader: R.Reader, n: Node): C3DefaultSkydomeRow
   return {
      visible = R.flag(n, "Visible", true),
      active = R.flag(n, "Active", true),
      upper_band = R.rec(n, "upskydomeband", skydome_band),
      lower_band = R.rec(n, "downskydomeband", skydome_band),
      stars = stars(reader.first(R.str(n, "stars.loadfromfile"))),
      material_name = R.str(n, "libmaterialname", ""),
   }
end

local function lens_flare(n: Node): C3DefaultLensFlareRow
   local row = {
      auto_depth_test = R.flag(n, "autoztest"),
      flare_is_not_occluded = R.flag(n, "FlareIsNotOccluded"),
      procedural_visible = R.flag(n, "visible"),
      textured_size = R.int(n, "TexturedSize"),
      textured_seed = R.int(n, "TexturedSeed"),
      textured_secondary_count = R.int(n, "texturednumsecs"),
      textured_auto_depth_test = R.flag(n, "texturedautoztest"),
      textured_visible = R.flag(n, "TexturedVisible"),
      textured = R.flag(n, "lensflaretextured"),
      glow_scale_x = R.num(n, "GlowScaleX"),
      glow_scale_y = R.num(n, "GlowScaleY"),
      glow_secondary_scale_x = R.num(n, "GlowSecScaleX"),
      glow_secondary_scale_y = R.num(n, "GlowSecScaleY"),
      rays_scale_x = R.num(n, "RaysScaleX"),
      rays_scale_y = R.num(n, "RaysScaleY"),
      ring_scale_x = R.num(n, "RingScaleX"),
      ring_scale_y = R.num(n, "RingScaleY"),
      ring_multiplier_x = R.num(n, "RingMulX"),
      ring_multiplier_y = R.num(n, "RingMulY"),
      secondaries_scale_x = R.num(n, "SecondariesScaleX"),
      secondaries_scale_y = R.num(n, "SecondariesScaleY"),
   }
   for index = 0, 5 do
      local from, to = "Sec" .. index, "secondary" .. index
      row[to .. "_scale_x"], row[to .. "_scale_y"] =
         R.num(n, from .. "ScaleX"), R.num(n, from .. "ScaleY")
      row[to .. "_multiplier_x"], row[to .. "_multiplier_y"] =
         R.num(n, from .. "MulX"), R.num(n, from .. "MulY")
   end
   return row :: any
end

-- The default environment with every file it names read into it.
local function environment(reader: R.Reader, n: Node): C3DefaultEnvironmentRow
   local function file(path: string): string
      return R.str(n, path)
   end
   local flare = file "LensFlare.LoadFromFile"
   local air = reader.first(file "Air.LoadFromFile")
   return {
      visible = R.flag(n, "Visible", true),
      active = R.flag(n, "Active", true),
      sunrise_hour = R.int(n, "LensFlareSunriseHour"),
      dawn_hour = R.int(n, "LensFlareDawnHour"),
      orbit_radius = R.num(n, "LensFlareOrbitRadius"),
      z_offset = R.num(n, "LensFlareZOffset"),
      orbit_angle = R.num(n, "LensFlareAngle"),
      moon_sunrise_hour = R.int(n, "MoonSunriseHour"),
      moon_dawn_hour = R.int(n, "MoonDawnHour"),
      moon_orbit_radius = R.num(n, "MoonOrbitRadius"),
      moon_z_offset = R.num(n, "MoonZOffset"),
      moon_orbit_angle = R.num(n, "MoonAngle"),
      date_time = date_time(reader.first(file "DateTimeManager.LoadFromFile")),
      skydome = skydome(reader, reader.first(file "SkyDome.LoadFromFile")),
      air = {
         active = R.flag(air, "Active", true),
         weather = R.int(air, "Weather"),
         wind_vector = R.rec(air, "WindVector", vector4),
      },
      clouds = Scenery.clouds(reader, file "CloudsBlock.LoadFromFile"),
      lens_flare = lens_flare(reader.first(flare)),
      lights = light(reader.first(file "LightSourceManager.LoadFromFile")),
      lens_flare_configuration = S.normalize(flare),
   }
end

return function(reader: R.Reader, data: C3AssetData)
   data.environment = environment(reader, reader.first "data/env/env.cfg")
   data.default_light = light(reader.first "data/env/lights/light.cfg")
   data.skydome_scale = R.rec(reader.first "data/env/skydome/skydome.cfg", "ScaleFactor", vector3)

   local colors = reader.first "data/env/colors/colors.lib"
   data.colors = {
      color_tables = R.list(colors, "colortable", R.as_file),
      static_tables = R.list(colors, "statictables", static_appearance),
   }

   local effects = reader.first "data/posteffects/posteffects.lib"
   data.post_effects = {
      current_hdr_index = R.int(effects, "CurrentHDRIndex", 0),
      items = R.list(effects, "Items", post_effect),
   }
   local profile = reader.first "data/resources/config.res"
   data.render_profile = {
      fxaa_enabled = R.flag(profile, "engine.static.FXAAEnable"),
      ssao_enabled = R.flag(profile, "engine.static.SSAOEnable"),
   }
   -- The terrain's ambient and diffuse come from the reference tile material.
   data.terrain_reference =
      Materials.material(reader.named("data/terrain/ref/reftile.mat", "normal"), "")

   local camera = reader.first "data/cameras/camera.cfg"
   data.camera = {
      sphere_length = R.num(camera, "RestrictInfo.SphereLength"),
      max_height_max_angle = R.num(camera, "FreeRotationInfo.MaxHeightMaxAngle"),
      max_focal_length = R.num(camera, "MaxFocalLength"),
   }
end
