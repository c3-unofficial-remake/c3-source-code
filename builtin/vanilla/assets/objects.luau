--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The object catalog: every object the registry lists with the parts of its
-- prop file, the actors and their files, the animation cycle libraries,
-- the custom shaders, where buildings smoke and the walls' builder points.
local S = require "@original/sections"
local R = require "@original/rows"
local Words = require "@original/words"
local Enums = require "@lib/enums"
local States = require "@original/statemachine"
type Node = R.Node

-- A prop file's parts --------------------------------------------------------
local function scale(n: Node): C3ScalePropertyRow
   return {
      x = R.num(n, "DefaultScale.X", 1),
      y = R.num(n, "DefaultScale.Y", 1),
      z = R.num(n, "DefaultScale.Z", 1),
      random_scale = R.flag(n, "RandomScale", false),
      minimum_scale_factor = R.num(n, "MinScaleFactor", 1),
      maximum_scale_factor = R.num(n, "MaxScaleFactor", 1),
   }
end

local function direction_up(n: Node): C3DirectionUpPropertyRow
   return { default_roll_angle = R.num(n, "DefaultRollAngle", 0) }
end

local function offset(n: Node): C3OffsetPropertyRow
   return {
      x = R.num(n, "Offset.X", 0),
      y = R.num(n, "Offset.Y", 0),
      z = R.num(n, "Offset.Z", 0),
      collide_water = R.str(n, "OffsetCollideOption", "") == "ocoTerrainWater",
   }
end

local function actor_property(n: Node): C3ActorPropertyRow
   return {
      enabled = R.flag(n, "Enabled", true),
      lod_actor_name = R.str(n, "LODActorName", ""),
      default_mesh_name = R.str(n, "DefaultMeshName", ""),
      useable_meshes = R.opt_list(n, "UseableMeshes", R.as_flag),
   }
end

local NO_FLIGHT: C3FlightRow = {
   flies = false,
   height = 0,
   height_range = 0,
   spread = 0,
   points = 0,
   extra_points = 0,
   move_step = 0,
   animation = "",
   forward_x = 0,
   forward_y = 0,
   forward_z = 0,
}

-- What a scenery object's own state machine starts it doing when that is
-- flying round a loop of its track points, as a mod's birds do. Its
-- Initial state runs as the engine runs it (statemachine.luau), with
-- Random at 0 and at 1, so the flight's ranges are what the script makes
-- of either end. A state kept in another file (the base game's scenery)
-- does not fly, and neither does one the engine cannot run: it calls a
-- built-in no flight depends on; warn says why, once a script.
local function flight(
   reader: R.Reader?,
   base: string,
   script: string?,
   warn: ((string, string) -> ())?
): C3FlightRow
   if not reader or not script then
      return NO_FLIGHT
   end
   local code: string? = nil
   for _, entry in ipairs(reader.all(script)) do
      if R.opt_str(entry.root, "Name") == "Initial" then
         -- A line is ";<code>", as in the original's state files.
         local lines = R.opt_list(entry.root, "Code", R.text) or {}
         for index, line in ipairs(lines) do
            lines[index] = (string.gsub(line, "^;", ""))
         end
         code = table.concat(lines, "\n")
      end
   end
   if not code or not string.find(code, "%S") then
      return NO_FLIGHT
   end
   local ran, low, high = pcall(function()
      return States.run(script, base, code :: string, 0),
         States.run(script, base, code :: string, 1)
   end)
   if not ran then
      if warn then
         warn(script, "its start does not run, so it does not fly: " .. tostring(low))
      end
      return NO_FLIGHT
   end
   if not low.track or not high.track then
      return NO_FLIGHT
   end
   local track, wide = low.track, high.track
   if track.mode ~= "mmDoTrackListLoop" or #track.points == 0 or track.move_step <= 0 then
      return NO_FLIGHT
   end
   -- How far its points reach from where it stands.
   local spread = 0
   for _, ends in ipairs { track, wide } do
      for _, point in ipairs(ends.points) do
         spread = math.max(
            spread,
            math.abs(point[1] - ends.target[1]),
            math.abs(point[3] - ends.target[3])
         )
      end
   end
   return {
      flies = true,
      height = track.offset_y,
      height_range = wide.offset_y - track.offset_y,
      spread = spread,
      points = #track.points,
      extra_points = #wide.points - #track.points,
      move_step = track.move_step,
      animation = track.animation or "",
      forward_x = track.direction[1],
      forward_y = track.direction[2],
      forward_z = track.direction[3],
   }
end

local function state_machine(
   n: Node,
   reader: R.Reader?,
   base: string,
   warn: ((string, string) -> ())?
): C3StateMachinePropertyRow
   return {
      state_machine_interval = R.int(n, "StateMachineInterval"),
      enabled = R.flag(n, "Enabled"),
      active = R.flag(n, "Active"),
      flight = flight(reader, base, R.opt_asset(n, "StateMachine.LoadFromFile"), warn),
   }
end

local function mesh_material(n: Node): C3MeshMaterialRow
   return {
      use_season_material = R.flag(n, "UseSeasonMaterial", false),
      default_material_name = R.str(n, "DefaultMaterialName", ""),
      useable_materials = R.opt_list(n, "UseableMaterials", R.text),
      useable_summer_materials = R.opt_list(n, "UseableSummerMaterials", R.text),
      useable_winter_materials = R.opt_list(n, "UseableWinterMaterials", R.text),
      useable_autumn_materials = R.opt_list(n, "UseableAutumnMaterials", R.text),
      useable_spring_materials = R.opt_list(n, "UseableSpringMaterials", R.text),
   }
end

local function material_property(n: Node): C3MaterialPropertyRow
   return { mesh = R.opt_list(n, "Mesh", mesh_material) }
end

local function move(n: Node): C3MovePropertyRow
   return {
      move_step = R.num(n, "MoveStep", 0),
      move_step_interval = R.int(n, "MoveStepInterval", 0),
      epsilon_distance = R.num(n, "EpsilonDistance", 0),
   }
end

local function rotate(n: Node): C3RotatePropertyRow
   return {
      turn_step = R.num(n, "TurnStep", 0),
      turn_step_interval = R.int(n, "TurnStepInterval", 0),
      epsilon_angle = R.num(n, "EpsilonAngle", 0),
   }
end

local function frame_animation(n: Node): C3FrameAnimationPropertyRow
   return { frame_animation_cycles_lib_name = R.str(n, "FrameAnimationCyclesLibName", "") }
end

local function child(n: Node): C3ChildPropertyRow
   return {
      enabled = R.flag(n, "Enabled", false),
      useable = R.flag(n, "Useable", false),
      base_name = R.str(n, "BaseName", ""),
      race_name = R.str(n, "RaceName", ""),
      default_mesh_name = R.str(n, "DefaultMeshName", ""),
      mesh = R.opt_list(n, "Mesh", R.text),
      default_material_name = R.str(n, "DefaultMaterialName", ""),
      materials = R.opt_list(n, "Materials", R.text),
   }
end

local function mesh_children(n: Node): C3MeshChildrenRow
   return { enabled = R.flag(n, "Enabled", false), children = R.opt_list(n, "Children", child) }
end

local function auto_children(n: Node): C3AutoChildrenPropertyRow
   return { enabled = R.flag(n, "Enabled", false), mesh = R.opt_list(n, "Mesh", mesh_children) }
end

local function collision_mask(n: Node): C3CollisionMaskPropertyRow
   return {
      enabled = R.flag(n, "Enabled", false),
      writes_collision = R.flag(n, "Options.coWrite", false),
      priority = R.int(n, "Priority", 0),
      scale_factor = R.num(n, "ScaleFactor", 1),
      uses_object_scale = R.flag(n, "TransformMaskOptions.tmoScale", false),
      uses_object_rotation = R.flag(n, "TransformMaskOptions.tmoRotate", false),
      mask = R.opt_list(n, "Mask", R.text),
   }
end

local function collision_mesh(n: Node): C3CollisionMeshPropertyRow
   return {
      enabled = R.flag(n, "Enabled", false),
      ci_enabled = R.flag(n, "CIEnabled", false),
      detection = R.flag(n, "Detection", false),
      ci_movable = R.flag(n, "CIMovable", false),
      ci_mass = R.num(n, "CIMass", 0),
      ci_intersect_radius = R.num(n, "CIIntersectRadius", 0),
      ci_delta_step = R.num(n, "CIDeltaStep", 0),
      custom_bounding_sphere = R.opt_num(n, "CustomBoundingSphere"),
      bounding_data = R.str(n, "BoundingData", "cbdGeometry"),
      bounding_space = R.str(n, "BoundingSpace", "cbsProj"),
      minimum_x = R.num(n, "CustomBoundingAABBMin.X", 0),
      minimum_y = R.num(n, "CustomBoundingAABBMin.Y", 0),
      minimum_z = R.num(n, "CustomBoundingAABBMin.Z", 0),
      maximum_x = R.num(n, "CustomBoundingAABBMax.X", 0),
      maximum_y = R.num(n, "CustomBoundingAABBMax.Y", 0),
      maximum_z = R.num(n, "CustomBoundingAABBMax.Z", 0),
      use_custom_in_space_partition = R.flag(n, "UseCustAABBinSP", false),
      use_custom_transformed = R.flag(n, "UseCustTransformed", false),
      ci_epsilon_shift = R.num(n, "CIEpsilonShift", 0.001),
      ci_max_dist_koef = R.num(n, "CIMaxDistKoef", 2),
      ci_rotation_speed = R.num(n, "CIRotationSpeed", 5),
      ci_stuck_angle = R.num(n, "CIStuckAngle", 5),
      ci_epsilon_angle = R.num(n, "CIEpsilonAngle", 4),
      ci_epsilon_move = R.num(n, "CIEpsilonMove", 0.02),
      ci_dist_ext_point_epsilon = R.num(n, "CIDistExtPointEpsilon", 0.005),
      ci_avoid_point_max_angle = R.num(n, "CIAvoidPointMaxAngle", 60),
      ci_max_collide_counter = R.int(n, "CIMaxCollideCounter", 7),
   }
end

local function strings(n: Node): C3ObjectStringPropertyRow
   return { categorie_name = R.opt_str(n, "CategorieName") }
end

-- An object from its prop file's sections, by name: every part of it.
-- A prop without a collision mesh, as the original's editor may write one:
-- every field of the section at its default.
local NO_SECTION: Node = { k = "o", f = {}, n = 0 }

local function object(
   sections: Node,
   reader: R.Reader?,
   warn: ((string, string) -> ())?
): C3ObjectRow
   local function part<T>(section: string, map: (Node) -> T, optional: boolean?): T
      return R.try(function()
         return map(
            R.field(sections, section)
               or (optional and NO_SECTION)
               or error("Section `" .. section .. "` was not found", 0)
         )
      end)
   end
   return {
      scale = part("scaleproperty", scale),
      direction_up = part("directionupproperty", direction_up),
      offset = part("offsetproperty", offset, true),
      actor = part("actorproperty", actor_property),
      state_machine = part("statemachineproperty", function(n: Node)
         return state_machine(
            n,
            reader,
            R.str(R.field(sections, "mainproperty") or NO_SECTION, "BaseName", ""),
            warn
         )
      end),
      material = part("materialproperty", material_property),
      move = part("moveproperty", move),
      rotate = part("rotateproperty", rotate),
      frame_animation = part("frameanimationproperty", frame_animation),
      auto_children = part("autochildrenproperty", auto_children),
      collision_mask = part("collisionmaskproperty", collision_mask),
      collision_mesh = part("collisionmeshproperty", collision_mesh, true),
      strings = part("stringproperty", strings),
   }
end

-- Actors and animation cycles ------------------------------------------------
-- A LOD's model is a static mesh (.osm, or a mod's .md2) or a skinned one (.oss).
local FORMATS = {
   osm = Enums.ObjectModelFormat.Static,
   md2 = Enums.ObjectModelFormat.Static,
   oss = Enums.ObjectModelFormat.Skinned,
}

local function actor_lod(n: Node): C3ActorLodRow
   local model = R.opt_asset(n, "MeshObjects.LoadFromFile")
   return {
      model = model,
      format = model and FORMATS[string.lower(string.match(model, "[^.]*$") :: string)]
         or Enums.ObjectModelFormat.None,
   }
end

local function actor_item(n: Node): C3ActorItemRow
   return { name = R.str(n, "Name", ""), lods = R.list(n, "LODList.Items", actor_lod) }
end

local function shader_lod(n: Node): C3ActorShaderLodRow
   return {
      shader_id = R.int(n, "ShaderID", -1),
      shader_id_no_bones = R.int(n, "ShaderIDNoBones", -1),
   }
end

local function clip(n: Node): C3AnimationClipRow
   return {
      name = R.str(n, "Name"),
      first = R.int(n, "First"),
      last = R.int(n, "Last"),
      kind = R.str(n, "Kind", ""),
   }
end

-- An actor file's own part of its row. Its clips are an animation table's,
-- or the section's own where a package says them there (Animations.Clips).
local function actor(n: Node): C3ActorRow
   local clips = R.opt_list(n, "Animations.Clips", clip)
   return {
      items = R.list(n, "ActorList.Items", actor_item),
      animations = if clips then nil else R.opt_asset(n, "Animations.LoadFromFile"),
      clips = clips,
      interval = R.int(n, "Interval", 33),
      transform_frames = R.opt_asset(n, "TransformationFrameList.LoadFromFile"),
      shader_lods = R.opt_list(n, "ShaderLODList.List", shader_lod),
   }
end

local function action(n: Node): C3AnimationCycleActionRow
   return {
      action = R.enum(n, "Action", Words.action, "None"),
      track_point_move_step = R.num(n, "TrackPointMoveStep", 0),
      track_point_turn_step = R.num(n, "TrackPointTurnStep", 0),
      animation_name = R.str(n, "AnimationName", ""),
      execute_state_name = R.str(n, "ExecuteStateName", ""),
      number_cycle = R.int(n, "NumberCycle", 0),
      track_point_idle_name = R.str(n, "TrackPointIdleName", ""),
   }
end

local function cycle(n: Node): C3AnimationCycleRow
   return {
      name = R.str(n, "Name", ""),
      from = R.str(n, "From", ""),
      random_frame = R.flag(n, "Options.acoRandomFrame", false),
      random_cycle = R.flag(n, "Options.acoRandomCycle", false),
      smooth = R.flag(n, "Options.acoSmoothAnimation", false),
      skip_actions = R.flag(n, "Options.acoSkipActions", false),
      global = R.opt_rec(n, "global", action),
      items = R.opt_list(n, "items", action, true),
   }
end

-- A cycle file's cycles.
local function cycles(n: Node): { C3AnimationCycleRow }
   return R.items(n, "$", cycle)
end

-- Water plants float: a scenery object one of whose meshes takes the
-- original's water-plant atlas (plantswateratlas, or its
-- plantswateratlastransparency: its lilies and reeds). The original marks
-- floating with nothing else.
local function floats(material: C3MaterialPropertyRow): boolean
   local function plant(name: string?): boolean
      return name ~= nil
         and string.sub(string.lower(name), 1, #"plantswateratlas") == "plantswateratlas"
   end
   local function any(names: { string }?): boolean
      for _, name in ipairs(names or {}) do
         if plant(name) then
            return true
         end
      end
      return false
   end
   if material.error then
      return false
   end
   for _, mesh in ipairs(material.mesh or {}) do
      if
         plant(mesh.default_material_name)
         or any(mesh.useable_materials)
         or any(mesh.useable_summer_materials)
      then
         return true
      end
   end
   return false
end

-- Shaders and custom metadata -------------------------------------------------
-- What a custom shader draws like, by its fragment program's file.
local PROFILES = {
   ["pvl.smx1.id0.frag"] = Enums.ObjectShaderProfile.VertexLit,
   ["pvl.smx3.id0.frag"] = Enums.ObjectShaderProfile.VertexLit,
   ["ppl.smx3.id1.frag"] = Enums.ObjectShaderProfile.PixelLit,
   ["ppl.smx9.id1.frag"] = Enums.ObjectShaderProfile.PixelLit,
   ["rim.smx3.id2.frag"] = Enums.ObjectShaderProfile.Rim,
   ["rim.smx9.id2.frag"] = Enums.ObjectShaderProfile.Rim,
   ["env.smx3.id3.frag"] = Enums.ObjectShaderProfile.Environment,
   ["env.smx9.id3.frag"] = Enums.ObjectShaderProfile.Environment,
   ["tbn.smx3.id4.frag"] = Enums.ObjectShaderProfile.NormalMapped,
   ["tbn.smx9.id4.frag"] = Enums.ObjectShaderProfile.NormalMapped,
   ["tbn.env.smx3.id5.frag"] = Enums.ObjectShaderProfile.NormalMappedEnvironment,
   ["tbn.env.smx9.id5.frag"] = Enums.ObjectShaderProfile.NormalMappedEnvironment,
   ["tree.pvl.id6.frag"] = Enums.ObjectShaderProfile.Tree,
   ["tree.ppl.id6.frag"] = Enums.ObjectShaderProfile.Tree,
   ["build.pvl.smx3.id7.frag"] = Enums.ObjectShaderProfile.Building,
   ["build.ppl.smx9.id7.frag"] = Enums.ObjectShaderProfile.Building,
   ["unit.smx3.id8.frag"] = Enums.ObjectShaderProfile.Unit,
   ["unit.smx9.id8.frag"] = Enums.ObjectShaderProfile.Unit,
   ["b.frag"] = Enums.ObjectShaderProfile.BoneMask,
   ["fx.id29.frag"] = Enums.ObjectShaderProfile.Fx,
   ["fx.id30.frag"] = Enums.ObjectShaderProfile.Fx,
   ["fx.id31.frag"] = Enums.ObjectShaderProfile.Fx,
}

local function shader(n: Node): C3ShaderRow
   local fragment = string.lower(string.match(R.str(n, "fragment"), "[^/\\]*$") :: string)
   return {
      vertex = R.need_asset(n, "vertex"),
      fragment = R.need_asset(n, "fragment"),
      profile = PROFILES[fragment] or Enums.ObjectShaderProfile.VertexLit,
      shadowed = R.flag(n, "shadowed", true),
      uniforms = R.opt_list(n, "uniforms", function(uniform: Node)
         return R.str(uniform, "name", "")
      end) or {},
   }
end

local function builder_point(n: Node): C3ObjectCustomBuilderPointRow
   return { x = R.num(n, "x"), y = R.num(n, "y") }
end

-- Where a damaged building smokes.
local function smoke(n: Node): C3ObjectSmokeRow
   return {
      sid = R.str(n, "sid"),
      points = R.opt_list(n, "SmokePoints", function(point: Node): C3ObjectSmokePointRow
         return {
            px = R.num(point, "Px"),
            py = R.num(point, "Py"),
            pz = R.num(point, "Pz"),
            nx = R.num(point, "Nx"),
            ny = R.num(point, "Ny"),
            nz = R.num(point, "Nz"),
         }
      end),
   }
end

-- The wall raster's sprite each wall piece variation draws: a piece's
-- object is its wall's name and the variation (eurswa_02); sprite 13 draws
-- none, 14 to 17 are the gates'.
local WALL_SPRITES = {
   [2] = 0,
   [3] = 1,
   [1] = 2,
   [4] = 3,
   [13] = 4,
   [11] = 5,
   [7] = 6,
   [9] = 7,
   [10] = 8,
   [12] = 9,
   [8] = 10,
   [6] = 11,
   [5] = 12,
   [14] = 14,
   [15] = 15,
   [16] = 16,
   [17] = 17,
}
-- A gate's door cells in the map collision by its variation, open and
-- closed: '1' blocks, '0' clears and '2' leaves the cell.
local GATE_DOORS: { [number]: { open: { string }, closed: { string } } } = {
   [14] = { open = { "200002", "200002" }, closed = { "211112", "211112" } },
   [15] = {
      open = { "22", "00", "00", "00", "00", "22" },
      closed = { "22", "11", "11", "11", "11", "22" },
   },
   [16] = {
      open = {
         "00000000",
         "00000000",
         "00000000",
         "00000000",
         "00000000",
         "00000000",
         "00000000",
         "00000000",
      },
      closed = {
         "00000100",
         "00000110",
         "00001111",
         "00011110",
         "01111000",
         "11110000",
         "01110000",
         "00100000",
      },
   },
   [17] = {
      open = { "000000", "000000", "000000", "000000", "000000", "000000" },
      closed = { "000000", "011000", "011100", "001110", "000111", "000010" },
   },
}

local function wall(n: Node): C3WallCustomRow
   local variation = R.int(n, "WallVariation")
   local door = GATE_DOORS[variation]
   return {
      variation = variation,
      sprite = WALL_SPRITES[variation]
         or error("wall variation " .. variation .. " draws no sprite", 0),
      builder_points = R.list(n, "BuilderPoints", builder_point),
      door_open = if door then door.open else nil,
      door_closed = if door then door.closed else nil,
   }
end

-- The models the original's scripts switch an object and its first child
-- to, by its actor's name (its base name where it names none), and the
-- objects they make of it.
local CONSTRUCTION_STAGES, DEATH_STAGES = 4, 2
local function models(sections: Node, name: string): C3ObjectModelsRow
   local main = R.field(sections, "mainproperty") or NO_SECTION
   local base = R.str(main, "BaseName", "")
   if base == "" then
      base = name
   end
   local actor = R.str(R.field(sections, "actorproperty") or NO_SECTION, "LODActorName", "")
   if actor == "" then
      actor = name
   end
   local function stage(model: string): C3StageModelRow
      return { model = model .. ".mesh", attachment = model .. "a.mesh" }
   end
   local stages, deaths = {}, {}
   for index = 1, CONSTRUCTION_STAGES do
      stages[index] = stage(actor .. index)
   end
   for index = 1, DEATH_STAGES do
      deaths[index] = stage(actor .. "_death" .. index)
   end
   -- The object its first child is, as its prop lists it.
   local first: string? = nil
   local children = R.field(sections, "autochildrenproperty")
   for _, mesh in ipairs(children and R.opt_list(children, "Mesh", mesh_children) or {}) do
      for _, each in ipairs(mesh.children or {}) do
         if not first and each.base_name ~= "" then
            first = each.base_name
         end
      end
   end
   return {
      stages = stages,
      deaths = deaths,
      attachment_object = first,
      completed = {
         replaces = "scaffold",
         attachment = actor .. "a.mesh",
         material = "detail",
         winter_material = "detailw",
         children = { actor .. "anim", actor .. "anim2" },
      },
      -- A dead gun takes the properties of its wreck.
      wreck = base .. "_death",
   }
end

local function stem(path: string): string
   return (string.match(path, "([^/]*)%.[^./]*$") or string.match(path, "[^/]*$")) :: string
end

local function nonempty(value: string?, fallback: string): string
   return (value ~= nil and value ~= "") and value or fallback
end

local function build(reader: R.Reader, data: C3AssetData)
   local warned: { [string]: boolean } = {}
   local function warn(file: string, message: string)
      if warned[file] then
         return
      end
      warned[file] = true
      local warnings = data.warnings :: { C3AssetErrorRow }
      warnings[#warnings + 1] = { catalog = "objects", message = file .. ": " .. message }
   end
   local names, objects, known = {}, {}, {}
   for _, registry in ipairs(reader.all "data/objects/objects.lib") do
      local kind = R.opt_str(registry.root, "Name")
      local collection = R.opt_str(registry.root, "ObjectCollection.LoadFromFile")
      local enabled = R.field(registry.root, "Enabled")
      if
         enabled
         and R.as_flag(enabled, "Enabled")
         and kind
         and kind ~= ""
         and collection
         and string.find(collection, "%S")
      then
         do
            for _, file in
               ipairs(R.list(reader.first(collection), "ObjectItems", function(item: Node)
                  return R.str(item, "PropertiesFileName")
               end))
            do
               if string.find(file, "%S") then
                  local key = S.normalize(file)
                  local main = reader.named(key, "mainproperty")
                  local name = stem(key)
                  names[#names + 1] = {
                     kind = kind,
                     key = key,
                     file_name = name,
                     name = nonempty(
                        R.opt_str(main, "BaseName"),
                        nonempty(R.opt_str(main, "CustomName"), name)
                     ),
                  }
                  if not known[string.lower(key)] then
                     known[string.lower(key)] = true
                     -- Only scenery flies: no other kind's start is run.
                     local sections = reader.whole(key)
                     local row = object(sections, if kind == "env" then reader else nil, warn)
                     row.key = key
                     if kind == "units" or kind == "buildings" then
                        row.models = models(sections, name)
                     end
                     row.floats = kind == "env" and floats(row.material :: C3MaterialPropertyRow)
                     objects[#objects + 1] = row
                  end
               end
            end
         end
      end
   end
   data.object_names, data.objects = names, objects

   local actors = {}
   for _, entry in ipairs(reader.all "data/actors/actors.lib") do
      local name = R.str(entry.root, "LODActorName", "")
      local file = R.str(entry.root, "LODActorFileName")
      local library = R.str(entry.root, "MaterialLibraryInterfaceName")
      if name ~= "" and string.find(file, "%S") then
         local key = S.normalize(file)
         local row = R.try(function(): C3ActorRow
            return actor(reader.first(key))
         end)
         row.lod_actor_name, row.actor, row.material_library_interface_name = name, key, library
         actors[#actors + 1] = row
      end
   end
   data.actors = actors

   local libraries = {}
   for _, entry in ipairs(reader.all "data/animations/acl/acl.lib") do
      local name = R.str(entry.root, "Name", "")
      local file = R.str(entry.root, "FileName")
      if name ~= "" and string.find(file, "%S") then
         local library = R.try(function(): C3AnimationCycleLibraryRow
            return { cycles = cycles(reader.first(file)) }
         end)
         library.name = name
         libraries[#libraries + 1] = library
      end
   end
   data.cycle_libraries = libraries
   -- The original multicannon attack0 is truncated at 307; its complete
   -- firing animation ends at 323 (Workshop 3714025187).
   data.animation_fixes = {
      {
         table = R.asset "data/animations/aaf/multicannon.aaf",
         name = "attack0",
         start_frame = 301,
         end_frame = 307,
         fixed_end_frame = 323,
      },
   }

   -- Shader model 3.0's custom shaders, else 2.0's.
   local registry = reader.first "data/shaders/shaders.lib"
   local shaders = R.opt_list(registry, "ShadersSM30.Custom", shader)
   if not shaders or #shaders == 0 then
      shaders = R.opt_list(registry, "ShadersSM20.Custom", shader)
   end
   data.shaders = shaders or error("Cossacks custom shader registry was not found", 0)

   data.smoke = R.items(reader.first "data/game/var/objcustom.cfg", "$", smoke)
   data.walls = R.items(reader.first "data/game/var/wallcustom.cfg", "$", wall)
end

-- build fills the catalog with what the others map, a section each
-- (vanilla/base.luau).
return { build = build, object = object, models = models, actor = actor, cycles = cycles }
