--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Reads the gameplay data out of the original's script state, once its
-- initializers have run (transpile.luau), into the data: plain tables
-- in the layout the original's data takes. Nothing here repeats a value
-- of the original: every number comes from its globals or from a routine
-- of its own that the reader calls.
-- The original's script state: its globals, types and built-ins, as the
-- transpiled scripts left them.
local C3 = require "@lib/shared"
local RT = require "@original/runtime"
local Words = require "@original/words"
-- The parser's trees and the emitter's compiler are plain tables of many
-- shapes (parse.luau, emit.luau).
local parse: any, emit: any = require "@original/parse", require "@original/emit"

-- A float as the original writes one to a file: single precision, 15
-- significant digits.
local function float(value: number): number
   return tonumber(RT.fmtfloat(RT.f32(value))) :: number
end

-- nil for an empty list, which the data leaves out.
local function some<T>(list: { T }): { T }?
   if list[1] ~= nil then
      return list
   end
   return nil
end

-- The key colours the game's own scripts give, factors resolved, whatever
-- mods lay over them: a mod never changes a player's colour. The routine
-- that resolves them runs alone, transpiled from the game's script, for
-- each index until it gives what it gives past its own, white.
local function keyColors(): { { red: number, green: number, blue: number } }
   local name = "GetKeyColorByPlayerIndex"
   local path = "@game/data/scripts/lib/classes.script"
   local script: string = C3.read(path) or error("the original's " .. path .. " is missing", 0)
   local missing = "the original's " .. path .. " has no " .. name
   local line, _, indent = string.find(script, "\n([ \t]*)procedure%s+" .. name .. "%s*%(")
   if not line or not indent then
      error(missing, 0)
   end
   local _, stop = string.find(script, "\n" .. indent .. "end;", line + 1, true)
   if not stop then
      error(missing, 0)
   end
   local source = string.sub(script, line + 1, stop)
   local unit: any =
      { name = path, src = source, lines = select(2, string.gsub(source, "\n", "")) + 1 }
   local items, errors = parse.parse(source, path, {})
   if errors[1] then
      error(errors[1].msg, 0)
   end
   unit.items = items
   local comp = emit.new(RT.SIGS)
   comp:declareUnit(unit)
   comp:declareUnit2(unit)
   local G: { [string]: any } = {}
   C3.load(path, comp:emitUnit(unit))(G, RT.B, {}, {}, RT)
   local resolve = G[name] or error("the original's " .. name .. " does not transpile", 0)
   local beyond = table.pack(resolve(-1, 0, 0, 0))
   local colors = {}
   for index = 0, math.huge do
      local red, green, blue = resolve(index, 0, 0, 0)
      if red == beyond[1] and green == beyond[2] and blue == beyond[3] then
         break
      end
      colors[index + 1] = { red = float(red), green = float(green), blue = float(blue) }
   end
   return colors
end

return function(): { [string]: any }
   local G, T, B = RT.G, RT.T, RT.B
   local root: { [string]: any } = {}
   local countryCount, memberCount, resources =
      G.gc_MaxCountryCount, G.gc_country_maxmembers, G.gc_ResCount

   -- The member a constant's value stands for: the scripts hold the value,
   -- the words name its constant behind the domain's prefix.
   local members: { [any]: { [number]: any } } = {}
   -- unnamed: what a value the words lack stands for, where a mod's scripts
   -- may add values the engine has no behaviour for.
   local function constant<T>(words: { [string]: T }, prefix: string, value: number, unnamed: T?): T
      local byValue = members[words]
      if not byValue then
         local built: { [number]: any } = {}
         for word, named in pairs(words) do
            local number = G[prefix .. word]
            if number == nil then
               error("the original's scripts have no " .. prefix .. word, 0)
            end
            built[number] = named
         end
         members[words] = built
         byValue = built
      end
      local member = byValue[value]
      if member == nil and unnamed ~= nil then
         return unnamed
      end
      return member
         or error(
            "the original's scripts use "
               .. prefix
               .. " value "
               .. tostring(value)
               .. ", which has no name",
            0
         )
   end

   -- A usage a mod's scripts add, as the 16-player mod's temple, only its
   -- own scripts test: the engine gives it no behaviour.
   local function usage(value: number): any
      return constant(Words.usage, "gc_obj_usage_", value, Words.usage.none)
   end

   local function ids(list: any): { { value: number } }?
      local result: { { value: number } } = {}
      for index = 0, T.TIntegerList.m.GetCount(list) - 1 do
         result[index + 1] = { value = T.TIntegerList.m.Get(list, index) }
      end
      return some(result)
   end
   -- A resource vector as { resource, value } rows.
   local function vector(values: any): { { resource: C3ResourceKind, value: number } }
      -- The scripts' vectors start with a slot for no resource.
      if values[0] ~= 0 then
         error("the original's scripts price something in no resource", 0)
      end
      local rows = {}
      for resource = 1, resources - 1 do
         rows[resource] = {
            resource = constant(Words.resource, "gc_resource_type_", resource),
            value = values[resource],
         }
      end
      return rows
   end
   -- Every country the original defines, in slot order.
   local function countries(): () -> (number?, any)
      local slot = -1
      return function(): (number?, any)
         repeat
            slot = slot + 1
         until slot >= countryCount or G.gCountry[slot].sid ~= ""
         if slot < countryCount then
            return slot, G.gCountry[slot]
         end
         return nil, nil
      end
   end

   -- The sound library as the original's initializer fills it. Only the
   -- indices of the named sound domain; variants keep the original's order
   -- and the duplicates it uses to weight its random pick.
   -- The navigation map tags what stands in a cell with the scripts' values.
   root.collision_tags = {
      building = G.gc_collisiontag_building,
      wall = G.gc_collisiontag_wall,
      terrain = G.gc_collisiontag_terrain,
      water = G.gc_collisiontag_water,
      bridge = G.gc_collisiontag_bridge,
      land_border = G.gc_collisiontag_landborder,
      water_border = G.gc_collisiontag_waterborder,
      shore_band_width = G.gc_WaterBorderSize,
   }

   -- The selection panel's icons of a weapon kind: its damage and its
   -- protection, each a prefix and the kind's number.
   root.weapon_kind_icons = {}
   for value = 0, G.gc_obj_weapon_kind_count - 1 do
      table.insert(root.weapon_kind_icons, {
         kind = constant(Words.weapon_kind, "gc_obj_weapon_kind_", value),
         damage = G.gc_hud_icons_weapon .. value,
         protection = G.gc_hud_icons_defence .. value,
      })
   end
   root.control_icons = G.gc_hud_icons_control
   root.resource_icons = G.gc_hud_icons_res

   root.sounds = {}
   for index = 0, G.gc_snd_ind_alarm do
      local sound = G.gSoundLibrary[index]
      if sound.count > 0 then
         local variants = {}
         for variant = 0, sound.count - 1 do
            variants[variant + 1] = { name = sound.list[variant] }
         end
         table.insert(root.sounds, {
            index = index,
            word = constant(Words.sound, "gc_snd_ind_", index),
            loudness = float(sound.loudness),
            variants = variants,
         })
      end
   end

   -- The original's economy initializer, which its game data reset calls.
   -- Startup alone leaves constructor defaults.
   G._res_InitEconomy()
   root.market = {}
   for resource = G.gc_resource_type_food, G.gc_resource_type_coal do
      local economy = G.gEconomy[resource]
      table.insert(root.market, {
         resource = constant(Words.resource, "gc_resource_type_", resource),
         buy_minimum = float(economy.buycostmin),
         buy_default = float(economy.buycostdef),
         buy_maximum = float(economy.buycostmax),
         sell_minimum = float(economy.sellcostmin),
         sell_default = float(economy.sellcostdef),
         sell_maximum = float(economy.sellcostmax),
      })
   end
   -- The version of the data the scripts are of: some of the game's files
   -- hold entries for one range of versions.
   root.data_version = G.gDataVersion
   root.market_trade_weight = float(G.gc_economy_exp)

   -- A global the data needs: a missing one would pack as zero.
   local function need(name: string): any
      local value = G[name]
      if value == nil then
         error("the original's scripts have no " .. name, 0)
      end
      return value
   end
   -- The original's match-wide values: gathering, food upkeep, a field's
   -- crop, capture, the expensive options, construction and squads, one
   -- citation each in that order.
   root.gathering = {}
   for _, word in ipairs { "food", "wood", "stone" } do
      table.insert(root.gathering, {
         resource = constant(
            Words.resource,
            "gc_resource_type_",
            need("gc_resource_type_" .. word)
         ),
         hits = need("gc_resource_hitsneeded_" .. word),
         portion = need("gc_obj_resource_portion_" .. word),
         attackers = need("gc_gameplay_resource_maxattackers_" .. word),
         radius = float(need("gc_obj_extract_" .. word .. "_radiusmax")),
      })
   end
   root.globals = {
      attackers = need "gc_gameplay_resource_maxattackers_none",
      food_per_unit = need "gc_obj_foodperunit",
      field_hp = need "gc_FieldMaxHP",
      capture_radius = float(need "gc_gameplay_captureradius"),
      protection_radius = float(need "gc_gameplay_protectionradius"),
      block_shot_radius = float(need "gc_gameplay_captureblockshotradius"),
      expensive_cannons = need "gc_gameplay_expensivecannonskoef",
      expensive_mercenaries = need "gc_gameplay_expensivemercskoef",
      progress_per_hit = float(need "gc_buildtime_progressperhit"),
      repair_hp = need "gc_gameplay_repairhp",
      squad_hold_seconds = float(need "gc_squad_holdmode_time"),
      squad_dismiss_share = need "gc_player_SquadDismissPercent",
      -- The scenery a mill sows.
      field = need "gc_basename_field",
      -- The build time a builder's hit adds before the original's frame
      -- difference: what the selection panel divides its time by.
      construct_hit_build_time = float(need "gc_buildtime_modifier" * need "gc_frames_to_time"),
   }
   -- The object the balloon research launches, as kind/name.
   root.balloon_object = need "gc_racename_misc" .. "/" .. need "gc_basename_balloon"
   -- The original's combat values: the melee reach, a melee guard's search,
   -- the next victim near a gone target, the stand before running away, the
   -- attack radius dispersion, the material bits, an authored frame's
   -- seconds and the officer's search, one citation each in that order.
   root.combat = {
      melee_attack_radius = float(need "gc_unit_meleeattackradius"),
      melee_guard_search_radius = float(need "gc_gameplay_meleeguardmaxsearchdist"),
      victim_at_target_radius = float(need "gc_unit_searchvictimattargetdist"),
      run_away_delay = float(need "gc_unit_runawaydelay"),
      attack_radius_dispersion = float(need "gc_obj_maxattackradiusdisp"),
      body_material = need "gc_obj_material_body",
      building_material = need "gc_obj_material_building",
      wood_material = need "gc_obj_material_wood",
      iron_material = need "gc_obj_material_iron",
      frames_to_time = float(need "gc_frames_to_time"),
      officer_search_radius = float(need "gc_gameplay_officersearchradius"),
   }
   -- How long a unit, ship or building stands in each death stage, and a
   -- slow-dying building's hit points, their random range and its burn.
   root.death = {
      unit_settle = float(need "gc_unit_deathtime_0"),
      unit_fade = float(need "gc_unit_deathtime_1"),
      unit_sink = float(need "gc_unit_deathtime_2"),
      artillery_sink = float(need "gc_unit_deathtime_2art"),
      unit_final_fade = float(need "gc_unit_deathtime_3"),
      ship_settle = float(need "gc_unit_deathtime_0ship"),
      ship_fade = float(need "gc_unit_deathtime_1ship"),
      ship_sink = float(need "gc_unit_deathtime_2ship"),
      ship_final_fade = float(need "gc_unit_deathtime_3ship"),
      building_first = float(need "gc_building_deathtime_0"),
      building_second = float(need "gc_building_deathtime_1"),
      slow_death_hit_points = need "gc_BuildingSlowDeathHP",
      slow_death_random_range = need "gc_BuildingSlowDeathRandom",
      slow_death_hit_points_per_second = need "gc_BuildingSlowDeathSpeed",
   }
   -- The fleet's and the players' times: a ferry's ladder opening, a ship's
   -- look for the shore, a ship under construction's roll and the player
   -- existence check, one citation each in that order.
   -- What a building keeps clear of other obstacles and a deposit's radius,
   -- as the placement test takes them.
   root.placement = {
      building_clearance = float(need "gc_path_mincoldist"),
      deposit_radius = float(need "gc_path_minemincoldist"),
   }
   -- A land unit's collision radius, which a ship's inertia radius is a
   -- factor of.
   root.unit_collision_radius = float(need "gc_collision_radius_default")
   -- The country the mercenary player is of.
   root.mercenary_country = G.gCountry[need "gc_country_ind_mis"].sid
   -- The AI role a market has.
   root.market_ai_role = need "gc_ai_unit_market"
   root.fleet = {
      open_trap_seconds = float(need "gc_unit_opentraptime"),
      find_best_position_seconds = float(need "gc_unit_TimeFindBestPosition"),
      ship_construction_roll = float(need "gc_obj_shipcontructrollangle"),
      check_exists_seconds = float(need "gc_global_TimeCheckExists"),
   }
   -- The original's peace time by the Custom Game's index; an index it
   -- reserves and gives no time for is no option.
   root.peace_minutes = {}
   for index = 1, 255 do
      local seconds = G._misc_GetPeaceTime(index)
      if seconds > 0 then
         table.insert(root.peace_minutes, seconds / 60)
      end
   end
   table.sort(root.peace_minutes)
   -- The resources in the order the scripts' vectors hold them.
   root.resources = {}
   for resource = 1, resources - 1 do
      root.resources[resource] = constant(Words.resource, "gc_resource_type_", resource)
   end

   root.interface = {
      player_colors = keyColors(),
      alarm_interval_seconds = float(G.gc_gui_underattackalarminterval),
   }

   -- One object per distinct definition after the original's object
   -- initializer, its base and property records merged: a member whose values
   -- differ from the first of its SID is a variant with an id of its own.
   -- Weapons are shared the same way.
   root.countries, root.objects, root.weapons, root.country_memberships = {}, {}, {}, {}
   local weaponBy: { [string]: any }, objectBy: { [string]: any }, firstOf: { [string]: any } =
      {}, {}, {}
   local function signature(value: any, out: { string }): { string }
      if type(value) ~= "table" then
         out[#out + 1] = tostring(value)
      elseif value[1] ~= nil then
         for _, item in ipairs(value) do
            signature(item, out)
         end
         out[#out + 1] = ";"
      else
         local keys: { string } = {}
         for key in pairs(value) do
            if key ~= "id" then
               keys[#keys + 1] = key
            end
         end
         table.sort(keys)
         for _, key in ipairs(keys) do
            out[#out + 1] = key
            signature(value[key], out)
         end
         out[#out + 1] = "}"
      end
      return out
   end
   local function shared(
      by: { [string]: any },
      list: { any },
      record: any,
      scope: string
   ): (any, boolean)
      local key = scope .. table.concat(signature(record, {}), "\0")
      local found = by[key]
      if not found then
         found = record
         by[key] = record
         list[#list + 1] = record
      end
      return found, found == record
   end

   -- A player holding every DLC: the game ships them all.
   local dlcs = 0
   for _, dlc in ipairs { "earlybird", "deluxe", "dlc1", "dlc2", "dlc3", "dlc4", "exp1" } do
      dlcs = bit32.bor(dlcs, G["gc_lastknowndlc_" .. dlc])
   end
   for slot, country in countries() do
      local _, _, playable = G._country_IsCountryAvailable(0, slot, dlcs, false, false, false)
      table.insert(root.countries, { slot = slot, sid = country.sid, playable = playable })
      for member = 0, memberCount - 1 do
         local sid = country.members[member]
         if sid ~= "" and sid ~= "null" then
            local base, prop = RT.new(T.TObjBase), RT.new(T.TObjProp)
            G._unit_InitBase(base, prop, slot, member)
            local object = {
               id = sid,
               sid = sid,
               maxhp = base.maxhp,
               shield = base.shield,
               buildtime = float(base.buildtime),
               produce_enabled = base.bproduceenabled,
               score = prop.score,
               radius = float(prop.radius),
               explradius = float(prop.explradius),
               explmedia = constant(Words.explosion_medium, "gc_obj_explmedia_", prop.explmedia),
               costpercent = float(prop.costpercent),
               searchradius = float(prop.searchradius),
               -- Fog of war sight; the original turns it into floor(20+4*vision)
               -- world units.
               vision = prop.vision,
               mmask = prop.mmask,
               kmask = prop.kmask,
               media = constant(Words.medium, "gc_obj_media_", prop.media),
               usage = usage(prop.usage),
               artind = prop.artind,
               farm = prop.farm,
               peasantabsorber = prop.peasantabsorber,
               exitmaxdelay = float(prop.exitmaxdelay),
               aiforce = prop.aiforce,
               walkintervalfactor = float(prop.walkintervalfactor),
               building = prop.bbuilding,
               wall = prop.bwall,
               gate = prop.bgate,
               slowdeath = prop.bslowdeath,
               capture = prop.bcapture,
               can_capture = prop.bcancapture,
               protector = prop.bprotector,
               no_hungry = prop.bnohungry,
               mercenary = prop.bmercenary,
               drummer = prop.bdrummer,
               officer = prop.bofficer,
               turnoff = prop.bturnoff,
               fastunit = prop.bfastunit,
               artillery = prop.bartillery,
               artprepare = prop.bartprepare,
               can_set_rally = prop.bcansetrally,
               market = prop.bmarket,
               -- The building search reads the default weapon's line check when the primary mount has a projectile.
               check_building_target_line_of_fire = prop.weapon[0].weaponid ~= 0
                  and G.gWeapons[0].bcheckfriendonline,
               -- Ferry capacity before individual single_inside upgrades.
               transport = prop.transport,
               -- Fishboat food per second while sailing and per-trip load.
               fishing_speed = base.fishingspeed,
               fishing_max = base.fishingmax,
               -- Aiming turn and the side a ship turns to its target.
               rotatespeed = float(prop.rotatespeed),
               shot_left_flank = prop.bshotleftflank,
               shot_right_flank = prop.bshotrightflank,
               shot_back = prop.bshotback,
               price = vector(base.price),
               consume = vector(prop.consume),
               produce = vector(prop.produce),
               protection = {},
               artillery_deposits = {},
               weapons = {},
               -- The HUD icon the original's routine picks for it.
               icon = G._misc_GetUnitIconNameByID(slot, member, ""),
            }
            -- The resources carriers deliver to it.
            object.resource_base = {}
            for resource = 1, resources - 1 do
               if prop.resourcebase[resource] then
                  table.insert(
                     object.resource_base,
                     constant(Words.resource, "gc_resource_type_", resource)
                  )
               end
            end
            for kind = 0, G.gc_obj_weapon_kind_count - 1 do
               object.protection[kind + 1] = {
                  kind = constant(Words.weapon_kind, "gc_obj_weapon_kind_", kind),
                  value = base.protection[kind],
               }
            end
            for index = 0, G.gc_MaxArtilleryType - 1 do
               object.artillery_deposits[index + 1] = { index = index, value = prop.artdepo[index] }
            end
            for index = 0, G.gc_obj_MaxWeapon - 1 do
               local own, static = base.weapon[index], prop.weapon[index]
               local weapon = shared(weaponBy, root.weapons, {
                  id = "vanilla." .. sid .. "." .. country.sid .. "." .. index,
                  damage = own.damage,
                  radius_min = float(static.radiusmin),
                  radius_max = float(own.radiusmax),
                  add_radius = float(static.addradius),
                  detect_radius_min = float(static.detectradiusmin),
                  detect_radius_max = float(static.detectradiusmax),
                  pause = float(own.pause),
                  dispersion = float(own.dispertion),
                  projectile = static.weaponsid,
                  kind = constant(Words.weapon_kind, "gc_obj_weapon_kind_", static.kind),
                  attack_mask = static.attmask,
                  fx_shot = static.fxshot,
                  cost = vector(static.cost),
               }, "")
               object.weapons[index + 1] =
                  { index = index, enabled = static.enabled, weapon = weapon.id }
            end
            local found, added = shared(objectBy, root.objects, object, sid .. "\0")
            if added then
               if firstOf[sid] then
                  object.id = "vanilla." .. country.sid .. "." .. sid
               else
                  firstOf[sid] = object
               end
            end
            local enabled = false
            for index = 0, memberCount - 1 do
               if country.enabled[index] == sid then
                  enabled = true
                  break
               end
            end
            table.insert(root.country_memberships, {
               country = country.sid,
               object = found.id,
               sid = sid,
               enabled = enabled,
               priority = member,
               airole = prop.airole,
            })
         end
      end
   end

   -- Editor priority and category-local slots, apart from roster order:
   -- the original's editor displays category, descending priority, then slot.
   root.country_editor_placements = {}
   for _, country in countries() do
      for category = 0, G.gc_country_editorplace_category_count - 1 do
         for slot = 0, memberCount - 1 do
            local place = country.editorplace[category][slot]
            if place.sid ~= "" then
               table.insert(root.country_editor_placements, {
                  country = country.sid,
                  object = place.sid,
                  priority = place.priority,
                  slot = slot,
                  category = constant(Words.palette, "gc_country_editorplace_category_", category),
               })
            end
         end
      end
   end

   -- gWeapons after the original's weapon initializer. Graph edges hold
   -- projectile ids in the original's list order.
   root.projectiles = {}
   for index = 0, G.gc_weapon_maxmembers - 1 do
      local weapon = G.gWeapons[index]
      if weapon.sid ~= "" then
         local explosions = {}
         for medium = 0, G.gc_obj_explmedia_count - 1 do
            local explosion = weapon.customexplosions[medium]
            explosions[medium + 1] = {
               medium = constant(Words.explosion_medium, "gc_obj_explmedia_", medium),
               min = explosion.mincount,
               max = explosion.maxcount,
               ids = ids(explosion.list),
            }
         end
         table.insert(root.projectiles, {
            id = weapon.id,
            sid = weapon.sid,
            model = weapon.projbasename,
            fx = weapon.fx,
            trail_fx = weapon.trailfx,
            explosion_decal = weapon.expdecname,
            use_owner_fx = weapon.buseownerfxshot,
            rotate = weapon.brotate,
            sound = constant(Words.sound, "gc_snd_ind_", weapon.sndind),
            volume_clipped_frequency = float(weapon.volumeclippedfreq),
            damage = weapon.damage,
            radius = float(weapon.radius),
            gravity = float(weapon.gravity),
            angle = float(weapon.angle),
            speed = float(weapon.speed),
            propagation = constant(Words.propagation, "gc_weapon_propagation_", weapon.propagation),
            time = float(weapon.time),
            use_owner_damage = weapon.buseownerdamage,
            use_owner_custom_points = weapon.buseownercustomobjpoints,
            collision_detection = weapon.bcollisiondetection,
            check_friend_on_line = weapon.bcheckfriendonline,
            children = {
               min = weapon.childs.mincount,
               max = weapon.childs.maxcount,
               ids = ids(weapon.childs.list),
            },
            custom_explosions = explosions,
            sync_ids = ids(weapon.syncweaponslist),
         })
      end
   end

   -- Constants local to the original's routines, which no global holds.
   -- Weapon mechanics and the weighted death lists come from its state.
   root.explosions = {
      maximum_simulated_points = G.gc_MaxProjSimulatePoints,
      fragment_minimum_seconds = float(0.275),
      fragment_maximum_seconds = float(0.64),
      fragment_maximum_distance = float(1.3),
      fragment_mean = float(0.36),
      fragment_standard_deviation = float(0.425),
      fragment_gaussian_clamp = 2,
      target_limit_radius = float(0.35),
      death_cell_chance = float(0.33),
      cell_size = 1 / 2,
      quarter_offset = 1 / 8,
      quarter_stride = 1 / 4,
      death_base_height = float(0.3),
      death_height_offset = float(0.675),
      death_height_scale = 0.5,
      death_depth_height_scale = float(0.4),
      ship_emission_count = 25,
      ship_offset = 0.5,
      ship_spread = float(G.gc_tiles_to_pixels * 180),
      ship_height = float(RT.f32(G.gc_tiles_to_pixels * 60) / 3),
      building_nodes = ids(G.gDestructListBuilding),
      ship_nodes = ids(G.gDestructListShip),
      death_flash = "expflash",
   }

   -- The formation table after the original's formation initializer, then
   -- every country's officer recruitment profiles.
   local shapes, recruitment = {}, {}
   for index = 0, G.gc_formation_maxcount - 1 do
      local formation = G.gFormation[index]
      if formation.sid ~= "" then
         local cells = {}
         for row = 0, formation.height - 1 do
            for column = 0, formation.width - 1 do
               if formation.mask[row][column] then
                  cells[#cells + 1] = { row = row, column = column, officer = false }
               end
               if formation.maskofficers[row][column] then
                  cells[#cells + 1] = { row = row, column = column, officer = true }
               end
            end
         end
         shapes[#shapes + 1] = {
            id = formation.id,
            sid = formation.sid,
            symmetry = formation.symmetry,
            bonus_damage = formation.bonusdamage,
            bonus_shield = formation.bonusshield,
            bonus_damage_hold = formation.bonusdamagehold,
            bonus_shield_hold = formation.bonusshieldhold,
            width = formation.width,
            height = formation.height,
            unit_count = formation.countunits,
            officer_count = formation.countofficers,
            cells = some(cells),
         }
      end
   end
   for _, country in countries() do
      for index = 0, G.gc_country_maxofficers - 1 do
         local officer = country.officers[index]
         if officer.officersid ~= "" then
            local units, kinds = {}, {}
            for unit = 0, G.gc_country_maxformationunitcount - 1 do
               if officer.units[unit] ~= "" then
                  units[#units + 1] = { sid = officer.units[unit] }
               end
            end
            for kind = 0, G.gc_country_maxformationcount - 1 do
               if officer.formations[kind].stype ~= "" then
                  local masks = {}
                  for mask = 0, G.gc_country_maxofficersformationmask - 1 do
                     local sid = officer.formations[kind].masks[mask]
                     if sid ~= "" then
                        masks[#masks + 1] = { sid = sid }
                     end
                  end
                  kinds[#kinds + 1] = { masks = some(masks) }
               end
            end
            recruitment[#recruitment + 1] = {
               country = country.sid,
               officer = officer.officersid,
               drummer = officer.drummersid,
               units = some(units),
               formations = some(kinds),
            }
         end
      end
   end
   root.formations = { shapes = some(shapes), recruitment = some(recruitment) }

   -- Every country's research tables after the original's country
   -- initializer, then its access control, fixed production menus and unit
   -- locks.
   local upgrades, links, hosts, private = {}, {}, {}, {}
   local prerequisites, producers, locks = {}, {}, {}
   for _, country in countries() do
      local sid = country.sid
      for slot = 0, G.gc_country_maxupgradecount - 1 do
         local upgrade = country.upgrade[slot]
         if upgrade.id ~= "" then
            local ints, strings = {}, {}
            -- An integer parameter as the weapon kind it is for the effects
            -- that take one; false where it is none's number.
            for index = 0, G.gc_upgrade_maxarrparam1count - 1 do
               local value = upgrade.iarrparam1[index]
               local named, kind = pcall(constant, Words.weapon_kind, "gc_obj_weapon_kind_", value)
               ints[index + 1] = { index = index, value = value, weapon_kind = named and kind }
            end
            for index = 0, G.gc_upgrade_maxarrparam2count - 1 do
               if upgrade.sarrparam2[index] ~= "" then
                  strings[#strings + 1] = { index = index, value = upgrade.sarrparam2[index] }
               end
            end
            upgrades[#upgrades + 1] = {
               country = sid,
               slot = slot,
               id = upgrade.id,
               enabled = upgrade.enabled,
               level = upgrade.level,
               branch = upgrade.branch,
               effect_type = constant(Words.upgrade, "gc_upg_type_", upgrade.itype),
               value = float(upgrade.value),
               time_seconds = float(upgrade.time),
               x = upgrade.x,
               y = upgrade.y,
               tooltip_type = upgrade.tooltiptype,
               individual = upgrade.bindividual,
               price = vector(upgrade.price),
               int_params = ints,
               string_params = some(strings),
               -- The HUD icon the original's routine picks for it.
               icon = select(2, G._misc_GetUpgradeIconNameBySID(upgrade.id, "")),
            }
         end
      end
      -- Independent activation rows; an empty target is an inactive row.
      for slot = 0, G.gc_country_maxupgradecount - 1 do
         local link = country.upgradelinks[slot]
         if link[0] ~= "" then
            links[#links + 1] = { country = sid, slot = slot, source = link[0], target = link[1] }
         end
      end
      for index = 0, G.gc_country_maxupgradeplace - 1 do
         local place = country.upgradeplace[index]
         if place.id ~= "" then
            local entries = {}
            for position = 0, G.gc_country_upgradeplace_maxcount - 1 do
               if place.upgrade[position] ~= "" then
                  entries[#entries + 1] = { index = position, id = place.upgrade[position] }
               end
            end
            hosts[#hosts + 1] = { country = sid, host = place.id, research = some(entries) }
         end
      end
      -- The original's private-upgrade registrations, apart from individual scope.
      for index = 0, G.gc_country_maxprivatcount - 1 do
         if country.upgradeprivate[index] ~= "" then
            private[#private + 1] = { country = sid, id = country.upgradeprivate[index] }
         end
      end

      for index = 0, G.gc_country_maxaccesscontrol - 1 do
         local access = country.accesscontrol[index]
         if access.id ~= "" then
            local requires = {}
            for requirement = 0, G.gc_country_maxaccesscontrolreqs - 1 do
               if access.req[requirement] ~= "" then
                  requires[#requires + 1] = { id = access.req[requirement] }
               end
            end
            prerequisites[#prerequisites + 1] =
               { country = sid, target = access.id, requires = some(requires) }
         end
      end
      for index = 0, G.gc_country_maxfixedproduce - 1 do
         local fixed = country.fixedproduce[index]
         if fixed.id ~= "" then
            local builds = {}
            for position = 0, G.gc_country_fixedproduce_maxcount - 1 do
               local build = fixed.build[position]
               if build.id ~= "" then
                  builds[#builds + 1] = { sid = build.id, x = build.x, y = build.y }
               end
            end
            producers[#producers + 1] =
               { country = sid, producer = fixed.id, builds = some(builds) }
         end
      end
      for index = 0, G.gc_country_maxunitlock - 1 do
         local lock = country.unitlock[index]
         if lock.id ~= "" then
            locks[#locks + 1] =
               { country = sid, sid = lock.id, lock_id = lock.lockid, count = lock.count }
         end
      end
   end
   root.research = {
      upgrades = some(upgrades),
      links = some(links),
      hosts = some(hosts),
      private = some(private),
   }
   root.prerequisites = some(prerequisites)
   root.production = { producers = some(producers), unit_locks = some(locks) }

   -- A ship as the original sets it up, rather than its per-ship tables
   -- repeated: creating the unit runs its initial state, which configures
   -- collision inertia; the unit library supplies children, flag transforms
   -- and dummy height.
   root.ships = {}
   local seen = {}
   for slot, country in countries() do
      for member = 0, memberCount - 1 do
         local sid = country.members[member]
         local prop = G.gObjProp[slot][member]
         if
            prop.media == G.gc_obj_media_water
            and not prop.bbuilding
            and sid ~= ""
            and sid ~= "null"
            and not seen[sid]
         then
            seen[sid] = true
            G.gint_unit_parentcid = slot
            local ship = B.CreatePlayerGameObjectHandleByHandle(
               B.GetPlayerHandleByIndex(G.gc_playerind_misc),
               G.gc_racename_units,
               sid,
               0,
               0,
               0
            )
            local first = B.GetGameObjectCountChildByHandle(ship)
            G._unit_CreateShipChilds(ship)
            G._unit_SetShipDummyOffset(ship)
            local children = {}
            for index = first, B.GetGameObjectCountChildByHandle(ship) - 1 do
               local child = B.GetGameObjectGOHandleChildByHandle(ship, index)
               local y, z =
                  B.GetGameObjectPositionYByHandle(child), B.GetGameObjectPositionZByHandle(child)
               children[#children + 1] = {
                  name = B.GetGameObjectBaseNameByHandle(child),
                  flag_offset = (y ~= 0 or z ~= 0) and { y = float(y / 2), z = float(z / 2) }
                     or nil,
               }
            end
            root.ships[string.lower(sid)] = {
               dummy_height = float(B.GetGameObjectPositionYByHandle(ship)),
               inertia = {
                  radius = float(
                     B.GetGameObjectCIIntersectRadiusByHandle(ship) / G.gc_collision_radius_default
                  ),
                  mass = float(B.GetGameObjectCIMassByHandle(ship)),
               },
               children = children,
            }
         end
      end
   end

   -- A gun's wheels as creating it sets them up: the children its initial
   -- state gives a roll behaviour, each where the state puts it in the
   -- gun's model, with the behaviour's radius.
   root.wheels = {}
   for slot, country in countries() do
      for member = 0, memberCount - 1 do
         local sid = country.members[member]
         local prop = G.gObjProp[slot][member]
         if
            prop.bartillery
            and sid ~= ""
            and sid ~= "null"
            and not root.wheels[string.lower(sid)]
         then
            G.gint_unit_parentcid = slot
            local gun = B.CreatePlayerGameObjectHandleByHandle(
               B.GetPlayerHandleByIndex(G.gc_playerind_misc),
               G.gc_racename_units,
               sid,
               0,
               0,
               0
            )
            local wheels = {}
            for _, child in ipairs(RT.namedChildren(gun)) do
               for _, behaviour in ipairs(child.behaviours) do
                  if behaviour.kind == "TXRollBehaviour" then
                     wheels[#wheels + 1] = {
                        name = child.name,
                        x = float(child.x),
                        y = float(child.y),
                        z = float(child.z),
                        radius = float(behaviour.floats.radius or 0),
                     }
                  end
               end
            end
            root.wheels[string.lower(sid)] = wheels
         end
      end
   end
   -- A clip name the scripts play, by the word behind its animation prefix,
   -- and a peasant tool's actor index, by the word behind its actor prefix.
   root.animation = function(word: string): string
      return need("gc_anim_" .. word)
   end
   root.peasant_tool = function(word: string): number
      return need("gc_actor_peasant_" .. word)
   end
   -- A distance the scripts give in pixels, in tiles as their own routine
   -- converts it.
   root.pixels_to_tiles = function(pixels: number): number
      return float(G._misc_PixelsToTiles(pixels))
   end

   -- What a scenery object of a base name yields, as its initial state
   -- decides when the engine creates it; nil for nothing.
   root.yields = function(base: string): C3ResourceKind?
      local object = B.CreatePlayerGameObjectHandleByHandle(
         B.GetPlayerHandleByIndex(G.gc_playerind_misc),
         G.gc_racename_env,
         base,
         0,
         0,
         0
      )
      local res = B.StateMachineGetArgDataByInd(object, 0)
      if res.itype < G.gc_resource_type_food or res.itype > G.gc_resource_type_coal then
         return nil
      end
      return constant(Words.resource, "gc_resource_type_", res.itype)
   end

   -- World marker prop names by scenario marker index.
   root.scenario_markers = {}
   local markerCount = G.gc_scenario_marker_count or 0
   for index = 0, markerCount - 1 do
      local propName = G.gConstScenarioMarkers[index]
      if propName ~= nil and propName ~= "" then
         table.insert(root.scenario_markers, { index = index, prop_name = propName })
      end
   end

   return root
end
