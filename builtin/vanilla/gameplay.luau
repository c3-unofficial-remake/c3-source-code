--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The base game's gameplay data, as the gameplay stage's first layer: the
-- original's scripts run, the seam reads their state in the original's
-- shape, and the functions here map it to the game's rows: one definition
-- a thing, a nation holding its own roster, research and menus, every
-- name of another row a reference to it.
local data: C3GameplayData = ...
local C3 = require "@lib/shared"
local Enums = require "@lib/enums"
local Custom = require "@vanilla/custom"
local Starts = require "@vanilla/starts"
local Presets = require "@vanilla/presets"
require "@original/transpile"()
local original: any = require "@original/definitions"()
local customs = Custom(C3.read)

local Kind, Usage, Medium, Upgrade =
   Enums.GameplayMovementClassification,
   Enums.ObjectUsage,
   Enums.ObjectMedium,
   Enums.UpgradeEffectType
local lower = string.lower

local function fail(message: string): never
   error(message, 0)
end

-- A resource vector as the amounts it has.
local function amounts(vector: any): { C3ResourceAmount }
   local rows = {}
   for _, entry in ipairs(vector or {}) do
      if entry.value ~= 0 then
         rows[#rows + 1] = { resource = entry.resource, value = entry.value }
      end
   end
   return rows
end

-- Sounds -----------------------------------------------------------------------
-- The original's sound library, a cue by its word. Guns' and peasants'
-- footsteps start quieter.
local FOOTSTEPS = { walkartwheels = 0.35, walkartmortar = 0.35, walkpea = 0.1 }
local soundCues: { C3SoundCueDefinition }, cues: { [string]: C3SoundCueDefinition } = {}, {}
for index, sound in ipairs(original.sounds) do
   local variants = {}
   for at, variant in ipairs(sound.variants) do
      variants[at] = variant.name
   end
   soundCues[index] = {
      id = sound.word,
      loudness = sound.loudness,
      footstep_volume = FOOTSTEPS[sound.word],
      variants = variants,
   }
   cues[sound.word] = soundCues[index]
end
-- The building sounds the original plays by name instead, on the
-- listener, as loud as its other listener sounds.
for _, word in ipairs {
   "bldaca",
   "bldart",
   "bldba2",
   "bldbar",
   "bldbla",
   "bldcen",
   "bldcentur",
   "bldcoa",
   "blddip",
   "bldgol",
   "bldhou",
   "bldiro",
   "bldmar",
   "bldmil",
   "bldpor",
   "bldsga",
   "bldsta",
   "bldsto",
   "bldswa",
   "bldtem",
   "bldtemtur",
   "bldtow",
   "bldwga",
   "bldwwa",
} do
   if not cues[word] then
      table.insert(soundCues, {
         id = word,
         loudness = (cues.selectship or fail "the original has no selectship sound").loudness,
         variants = { word },
      })
      cues[word] = soundCues[#soundCues]
   end
end
local function cue(word: string): C3SoundCueDefinitionId?
   return if cues[word] then word else nil
end

-- Projectiles and weapons ------------------------------------------------------
-- The original names a projectile by a word in a weapon and by a number
-- in another projectile; here it has one id, the word.
local projectileByWord: { [string]: string }, projectileByNumber: { [number]: string } = {}, {}
for _, projectile in ipairs(original.projectiles) do
   projectileByWord[lower(projectile.sid)] = projectile.sid
   projectileByNumber[projectile.id] = projectile.sid
end

local function projectiles(numbers: any): { C3ProjectileDefinitionId }
   local ids = {}
   for index, entry in ipairs(numbers or {}) do
      ids[index] = projectileByNumber[entry.value]
         or fail("a projectile list names projectile " .. entry.value .. ", which is not defined")
   end
   return ids
end

-- The scorch a projectile leaves is one of four variants of its decal,
-- picked at random.
local SCORCH_VARIANTS = 4
local function scorches(decal: string?): { string }
   local names = {}
   if decal and decal ~= "" then
      for variant = 0, SCORCH_VARIANTS - 1 do
         names[#names + 1] = decal .. variant
      end
   end
   return names
end

local function projectile(source: any): C3ProjectileDefinition
   local explosions = {}
   for _, explosion in ipairs(source.custom_explosions) do
      if explosion.ids then
         explosions[#explosions + 1] = {
            medium = explosion.medium,
            minimum = explosion.min,
            maximum = explosion.max,
            of = projectiles(explosion.ids),
         }
      end
   end
   return {
      id = source.sid,
      propagation = source.propagation,
      damage = source.damage,
      radius = source.radius,
      gravity = source.gravity,
      angle = source.angle,
      speed = source.speed,
      time = source.time,
      owner_damage = source.use_owner_damage,
      owner_points = source.use_owner_custom_points,
      owner_effect = source.use_owner_fx,
      collides = source.collision_detection,
      spares_friendly_buildings = source.check_friend_on_line,
      rotates = source.rotate,
      sound = cue(source.sound),
      offscreen_skip_chance = source.volume_clipped_frequency,
      model = source.model,
      effect = source.fx,
      trail = source.trail_fx,
      explosion_decals = scorches(source.explosion_decal),
      children = {
         minimum = source.children.min,
         maximum = source.children.max,
         of = projectiles(source.children.ids),
      },
      explosions = explosions,
      sync = projectiles(source.sync_ids),
   }
end

local function weapon(source: any): C3WeaponDefinition
   local fires: string? = nil
   if string.find(source.projectile, "%S") then
      fires = projectileByWord[lower(source.projectile)]
         or fail(
            "weapon '" .. source.id .. "' fires '" .. source.projectile .. "', which is not defined"
         )
   end
   return {
      id = source.id,
      kind = source.kind,
      damage = source.damage,
      minimum_range = source.radius_min,
      maximum_range = source.radius_max,
      added_range = source.add_radius,
      detect_minimum = source.detect_radius_min,
      detect_maximum = source.detect_radius_max,
      pause = source.pause,
      dispersion = source.dispersion,
      targets = source.attack_mask,
      volley = 0,
      shot_effect = source.fx_shot,
      cost = amounts(source.cost),
      projectile = fires,
      -- The original passes a slot's kind to its damage unchanged, so a weapon
      -- of no kind that hits (the Turkish yacht's PPOINTTKOR) meets the
      -- protection no definition sets.
      kindless = source.kind == Enums.WeaponKind.None and (fires ~= nil or source.damage ~= 0),
   }
end

-- Objects ----------------------------------------------------------------------
local weaponKinds: { [string]: C3WeaponKind } = {}
for _, source in ipairs(original.weapons) do
   weaponKinds[source.id] = source.kind
end
local MOUNTED = { [Usage.FastHorse] = true, [Usage.HeavyHorse] = true }
local CAVALRY = { [Usage.FastHorse] = true, [Usage.HeavyHorse] = true, [Usage.HorseShooter] = true }
local WALKS = {
   [Usage.Peasant] = "walkpea",
   [Usage.FastHorse] = "walkcavfast",
   [Usage.HeavyHorse] = "walkcavslow",
   [Usage.HorseShooter] = "walkcavslow",
   [Usage.Cannon] = "walkartwheels",
   [Usage.Mortar] = "walkartwheels",
   [Usage.MultiBarrelCannon] = "walkartwheels",
   [Usage.SuperMortar] = "walkartmortar",
}

-- The sounds the original's scripts pick for an object by what it is.
local function sounds(source: any, building: boolean, mover: boolean): C3ObjectSounds
   local sid = lower(source.sid)
   local ship = not building and not source.artillery and source.media == Medium.Water
   -- Footsteps by usage, else silent on water.
   local walk: string? = nil
   if mover then
      walk = WALKS[source.usage]
      if not walk and source.media ~= Medium.Water then
         walk = "walkinfcloth"
         for _, entry in ipairs(source.protection) do
            if entry.kind == Enums.WeaponKind.Canister and entry.value > 0 then
               walk = "walkinfmetal"
            end
         end
      end
   end
   -- A building sounds its name when built.
   local built: string? = nil
   if building then
      built = if sid == "turcen" or sid == "algcen"
         then "bldcentur"
         elseif sid == "turtem" or sid == "algtem" then "bldtemtur"
         else "bld" .. string.sub(sid, -3)
   end
   -- The death sound by kind.
   local death = if building
      then "deathbld"
      elseif ship then "deathship"
      elseif source.artillery then "deathart"
      elseif CAVALRY[source.usage] then "deathcav"
      else "deathinf"
   local peasant = source.usage == Usage.Peasant
   return {
      walk = if walk then cue(walk) else nil,
      walk_loaded = if peasant then cue "walkpeastone" else nil,
      select = if ship
         then cue "selectship"
         elseif peasant then cue "selectpeasant"
         elseif built then cue(built)
         else nil,
      death = cue(death),
      built = if built then cue(built) else nil,
      -- The research sound by the object's name, mines apart.
      researched = cue(
         if source.usage == Usage.Mine then "upgmine" else "upg" .. string.sub(sid, -3)
      ),
      -- A peasant's work sounds.
      construct = if peasant then cue "workconstruct" else nil,
      gather_stone = if peasant then cue "workstone" else nil,
      gather_wood = if peasant then cue "workwood" else nil,
   }
end

-- A melee blow: sabre for a sword, pike for a pike unless mounted.
local function blow(source: any, weapon: string): C3SoundCueDefinitionId?
   local kind = weaponKinds[weapon]
   if kind == Enums.WeaponKind.Sword or kind == Enums.WeaponKind.Pike and MOUNTED[source.usage] then
      return cue "sabre"
   end
   if kind == Enums.WeaponKind.Pike then
      return cue "pike"
   end
   return nil
end

-- A gate's door: its country's door by the gate's name, turned by the
-- gate's sprite; the eur and ukr door models sit 45 degrees off.
local DOORS = { eur = -45, ukr = -45, rus = 0, tur = 0 }
local DOOR_ROLLS = { [14] = 90, [15] = 0, [16] = 45, [17] = 135 }
local function door(sid: string): C3GateDoor?
   local country = string.sub(lower(sid), 1, 3)
   local offset = DOORS[country]
   if not offset then
      return nil
   end
   local sprites: { C3GateSprite } = {}
   for number = 14, 17 do
      sprites[#sprites + 1] =
         { name = lower(sid) .. "_" .. number, roll = DOOR_ROLLS[number] + offset }
   end
   return { name = country .. "door", sprites = sprites }
end

-- Mercenaries whose counts add up for their cost growth.
local PRICE_SHARES = {
   archerdip = "archerturdip",
   archerturdip = "archerdip",
   dragoon18dip = "lightcavalrydip",
   lightcavalrydip = "dragoon18dip",
}

local firstNamed: { [string]: string } = {}
local LADDER = "ferry_ladder"

local function object(source: any): C3ObjectDefinition
   local building: boolean = source.building or source.wall or source.gate
   local kind = if source.gate
      then Kind.Gate
      elseif source.wall then Kind.Wall
      elseif building then Kind.Building
      elseif source.usage == Usage.Field then Kind.Field
      else Kind.Mover
   local mover = kind == Kind.Mover

   local protection = {}
   for _, entry in ipairs(source.protection) do
      if entry.value ~= 0 then
         protection[#protection + 1] = { kind = entry.kind, value = entry.value }
      end
   end
   local mounts = {}
   for index, mount in ipairs(source.weapons) do
      mounts[index] = {
         slot = mount.index,
         enabled = mount.enabled,
         weapon = mount.weapon,
         blow = blow(source, mount.weapon),
      }
   end

   -- What artillery a depot holds, by type; no list for what holds none.
   local capacity: { number }? = nil
   for index, entry in ipairs(source.artillery_deposits) do
      if entry.value ~= 0 then
         local values = {}
         for at, each in ipairs(source.artillery_deposits) do
            values[at] = each.value
         end
         capacity = values
         break
      end
   end

   -- The points the custom object file gives it go to the block they are for.
   -- Exits on what neither houses nor carries anyone lead nowhere and are
   -- left out, as the 16-player mod's ketch has them.
   local custom: Custom.Custom = customs[lower(source.sid)] or {}
   local carries = source.transport > 0
   if not building and not carries and custom.exits then
      C3.warn(
         "'" .. source.id .. "' neither houses nor carries anyone: its exit points are left out"
      )
   end
   if not building and (custom.builder_points or custom.delivery_point or custom.decal) then
      fail("'" .. source.id .. "' is no building, yet has a building's custom points")
   end
   local hull: any = nil
   if mover and source.media == Medium.Water then
      hull = original.ships[lower(source.sid)] or fail("ship '" .. source.id .. "' was not set up")
   elseif custom.hull then
      fail("'" .. source.id .. "' is no ship, yet has a hull box")
   end

   -- The hull's children; a transport lowers its ladder child when it lands.
   local children: { C3ShipChild } = {}
   for index, child in ipairs(if hull then hull.children else {}) do
      children[index] = {
         name = child.name,
         flag_offset = child.flag_offset,
         ladder = if carries and lower(child.name) == LADDER then true else nil,
      }
   end

   local mine: C3MineBlock? = nil
   if source.usage == Usage.Mine then
      local produced = amounts(source.produce)
      if #produced ~= 1 then
         fail("mine '" .. source.id .. "' must produce exactly one resource")
      end
      mine = {
         resource = produced[1].resource,
         output = produced[1].value,
         capacity = source.peasantabsorber,
         exit_delay = source.exitmaxdelay,
      }
   end

   return {
      id = source.id,
      alias = source.sid,
      kind = kind,
      usage = source.usage,
      medium = source.media,
      radius = source.radius,
      vision = source.vision,
      materials = source.mmask,
      ai_force = source.aiforce,
      health = { hit_points = source.maxhp, shield = source.shield, protection = protection },
      economy = {
         build_time = source.buildtime,
         cost_growth = source.costpercent,
         score = source.score,
         available = source.produce_enabled,
         mercenary = source.mercenary,
         no_hunger = source.no_hungry,
         shares_price_count_with = if source.mercenary
            then firstNamed[PRICE_SHARES[lower(source.sid)] or ""]
            else nil,
         price = amounts(source.price),
         upkeep = amounts(source.consume),
         produces = amounts(source.produce),
         -- As in the Renaissance mod, a left click never repeats officers,
         -- drummers and ferries: what the flags make officers and drummers,
         -- and what carries.
         no_repeat_on_click = source.officer or source.drummer or carries,
      },
      death = {
         explosion_radius = source.explradius,
         explosion_medium = source.explmedia,
         slow = source.slowdeath,
      },
      capture = {
         capturable = source.capture,
         captures = source.can_capture,
         protects = source.protector,
      },
      combat = {
         search_radius = source.searchradius,
         targets = source.kmask,
         needs_gold = source.turnoff,
         attack_point = source.artprepare,
         turn_rate = source.rotatespeed,
         mounts = mounts,
         check_building_target_line_of_fire = source.check_building_target_line_of_fire,
         shot_points = custom.shot_points,
      },
      mover = if mover
         then { walk_animation_rate = source.walkintervalfactor, fast = source.fastunit }
         else nil,
      building = if building
         then {
            housing = source.farm,
            rally = source.can_set_rally,
            market = source.market,
            artillery_capacity = capacity,
            builder_points = custom.builder_points,
            exits = custom.exits,
            delivery_point = custom.delivery_point,
            -- A building's decal is named after it.
            decal = if custom.decal
               then {
                  name = source.sid .. "d",
                  scale = custom.decal.scale,
                  offset_x = custom.decal.offset_x,
                  offset_y = custom.decal.offset_y,
                  angle = custom.decal.angle,
               }
               else nil,
            door = if source.gate then door(source.sid) else nil,
            accepts = source.resource_base,
         }
         else nil,
      mine = mine,
      ship = if hull
         then {
            fires_left = source.shot_left_flank,
            fires_right = source.shot_right_flank,
            fires_back = source.shot_back,
            hull = custom.hull,
            inertia = hull.inertia,
            dummy_height = hull.dummy_height,
            children = children,
         }
         else nil,
      transport = if carries
         then { capacity = source.transport, exit_delay = source.exitmaxdelay, exits = custom.exits }
         else nil,
      fishing = if source.usage == Usage.Fisher
         then { rate = source.fishing_speed, load = source.fishing_max }
         else nil,
      artillery = if source.artillery
         then { type = source.artind, wheels = original.wheels[lower(source.sid)] }
         else nil,
      sounds = sounds(source, building, mover),
      icon = source.icon,
   }
end

local sources: { [string]: any } = {}
for _, source in ipairs(original.objects) do
   sources[source.id] = source
   firstNamed[lower(source.sid)] = firstNamed[lower(source.sid)] or source.id
end

-- Formations -------------------------------------------------------------------
local formationByWord: { [string]: string } = {}
local function formation(source: any): C3FormationDefinition
   formationByWord[lower(source.sid)] = source.sid
   return {
      id = source.sid,
      symmetry = source.symmetry,
      bonus_damage = source.bonus_damage,
      bonus_shield = source.bonus_shield,
      bonus_damage_hold = source.bonus_damage_hold,
      bonus_shield_hold = source.bonus_shield_hold,
      width = source.width,
      height = source.height,
      cells = source.cells,
   }
end

-- Nations ------------------------------------------------------------------------
-- The effects that change a stat of the definitions they name, and the
-- ones that name definitions without one.
local STATS = {
   [Upgrade.Damage] = true,
   [Upgrade.DamagePercent] = true,
   [Upgrade.Protection] = true,
   [Upgrade.PricePercent] = true,
   [Upgrade.BuildTimePercent] = true,
   [Upgrade.AttackPausePercent] = true,
   [Upgrade.AttackRangePercent] = true,
   [Upgrade.AttackDispersionPercent] = true,
   [Upgrade.FishingPercent] = true,
   [Upgrade.SpeedPercent] = true,
}
local NAMING = {
   [Upgrade.EnableUnit] = true,
   [Upgrade.LifePercent] = true,
   [Upgrade.Shield] = true,
   [Upgrade.Healing] = true,
}
-- A price research's text parameters: the definitions it prices, then a
-- percent for each resource, as the original reads them.
local PRICE_TARGETS = 13

-- The rows of one of the original's per-country tables, by country.
local known: { [string]: boolean } = {}
for _, country in ipairs(original.countries) do
   known[lower(country.sid)] = true
end
local function by_country(rows: any, what: string): { [string]: { any } }
   local grouped: { [string]: { any } } = {}
   for index, row in ipairs(rows or {}) do
      local key = lower(tostring(row.country))
      if not known[key] then
         fail(what .. "[" .. index .. "] names unknown country '" .. tostring(row.country) .. "'")
      end
      grouped[key] = grouped[key] or {}
      table.insert(grouped[key], row)
   end
   return grouped
end

local research = original.research or {}
local production = original.production or {}
local memberships = by_country(original.country_memberships, "country_memberships")
local placements = by_country(original.country_editor_placements, "country_editor_placements")
local upgrades, links =
   by_country(research.upgrades, "research.upgrades"), by_country(research.links, "research.links")
local hosts, private =
   by_country(research.hosts, "research.hosts"), by_country(research.private, "research.private")
local prerequisites = by_country(original.prerequisites, "prerequisites")
local producers, locks =
   by_country(production.producers, "production.producers"),
   by_country(production.unit_locks, "production.unit_locks")
local recruitment = by_country((original.formations or {}).recruitment, "formations.recruitment")

-- The voices a move order plays: a drummer's, an English or Scottish
-- bagpiper's instead, and a free officer's; in a squad a drummer sounds its
-- officer too and an officer alone is silent. Drummers and officers are
-- what their flags say.
local PIPERS = { eng = true, sco = true }
local function voices(
   key: string,
   alias: string,
   source: any
): ({ C3SoundCueDefinitionId }, { C3SoundCueDefinitionId })
   local function voice(word: string): C3SoundCueDefinitionId
      return cue(word) or fail("the original has no " .. word .. " sound")
   end
   if alias == "bagpiper" and PIPERS[key] then
      return { voice "bagpiper" }, { voice "bagpiper", voice "officer" }
   end
   if source.drummer then
      return { voice "drummer" }, { voice "drummer", voice "officer" }
   end
   if source.officer then
      return { voice "officer" }, {}
   end
   return {}, {}
end

-- The sides of a new editor map.
local EDITOR_SIDES = {
   aus = 0,
   eng = 1,
   fra = 2,
   tur = 3,
   ukr = 4,
   rus = 5,
   pol = 6,
   hun = 7,
   swe = 8,
   pru = 9,
   spa = 10,
   ven = 11,
   alg = 12,
   net = 13,
   den = 14,
   por = 15,
}

-- The countries the original's units table names no nation for: the
-- mercenaries' and the two the editor alone places. Our own text names them.
local NATION_LABELS =
   { mis = "ui.cheats.nation.mis", tat = "ui.cheats.nation.tat", lit = "ui.cheats.nation.lit" }

local function nation(country: any): C3NationDefinition
   local key = lower(country.sid)
   local function at(what: string): string
      return country.sid .. " " .. what
   end

   -- The roster, in the original's member order.
   local members: { C3NationMember }, memberOf: { [string]: C3NationMember } = {}, {}
   for _, membership: any in ipairs(memberships[key] or {}) do
      local alias = lower(sources[membership.object].sid)
      if memberOf[alias] then
         fail(at("has two members named '" .. alias .. "'"))
      end
      local alone, squad = voices(key, alias, sources[membership.object])
      local member: C3NationMember = {
         id = sources[membership.object].sid,
         object = membership.object,
         enabled = membership.enabled,
         ai_role = membership.airole,
         builds = {},
         hosts = {},
         requires = {},
         voices = alone,
         squad_voices = squad,
      }
      members[#members + 1] = member
      memberOf[alias] = member
   end
   local function member(word: string, what: string): C3NationMember
      return memberOf[lower(word)]
         or fail(at(what .. " names '" .. word .. "', which is not in its roster"))
   end
   -- A definition a table names that need not be in the roster.
   local function named(word: string, what: string): C3ObjectDefinitionId
      local own = memberOf[lower(word)]
      return if own
         then own.object :: string
         else firstNamed[lower(word)] or fail(
            at(what .. " names '" .. word .. "', which is not defined")
         )
   end

   local researchOf: { [string]: C3ResearchDefinition } = {}
   local function requirements(words: any, what: string): { C3Requirement }
      local rows = {}
      for index, entry in ipairs(words or {}) do
         local own, studied = memberOf[lower(entry.id)], researchOf[lower(entry.id)]
         if own then
            rows[index] = { member = own.id }
         elseif studied then
            rows[index] = { research = studied.id }
         else
            fail(
               at(
                  what
                     .. " requires '"
                     .. entry.id
                     .. "', which is neither in its roster nor its research"
               )
            )
         end
      end
      return rows
   end

   -- Research that requires what the country never has can never be done
   -- and is left out: a mod's research for every nation may need a century
   -- research one of them lacks.
   local defined, unmet = {}, {}
   for _, upgrade: any in ipairs(upgrades[key] or {}) do
      defined[lower(upgrade.id)] = true
   end
   for _, access: any in ipairs(prerequisites[key] or {}) do
      if defined[lower(access.target)] and not memberOf[lower(access.target)] then
         for _, entry in ipairs(access.requires or {}) do
            if
               not memberOf[lower(entry.id)]
               and not defined[lower(entry.id)]
               and not unmet[lower(access.target)]
            then
               unmet[lower(access.target)] = true
               C3.warn(
                  at(
                     "research '"
                        .. access.target
                        .. "' requires '"
                        .. entry.id
                        .. "', which is neither in its roster nor its research: the research is left out"
                  )
               )
            end
         end
      end
   end

   local rows: { C3ResearchDefinition } = {}
   for _, upgrade: any in ipairs(upgrades[key] or {}) do
      -- The original fills an unused slot with a research named null.
      if upgrade.id ~= "null" and not unmet[lower(upgrade.id)] then
         local effect = upgrade.effect_type
         local targets, kinds, percents = {}, {}, {}
         if STATS[effect] or NAMING[effect] then
            for _, parameter in ipairs(upgrade.string_params or {}) do
               local word: string = parameter.value
               local pricing = effect == Upgrade.PricePercent and parameter.index >= PRICE_TARGETS
               if pricing then
                  local resource = original.resources[parameter.index - PRICE_TARGETS + 1]
                  local percent = tonumber(word)
                  if resource and (not percent or percent % 1 ~= 0) then
                     fail(
                        at("research '" .. upgrade.id .. "' has the price percent '" .. word .. "'")
                     )
                  end
                  if resource and percent ~= 0 then
                     percents[#percents + 1] = { resource = resource, value = percent :: number }
                  end
               elseif effect == Upgrade.EnableUnit or string.find(word, "%S") then
                  -- The original skips a stat's target its country lacks.
                  if not STATS[effect] or memberOf[lower(word)] then
                     targets[#targets + 1] =
                        member(word, "research '" .. upgrade.id .. "'").id :: string
                  end
               end
            end
         end
         if STATS[effect] then
            for _, parameter in ipairs(upgrade.int_params) do
               if parameter.weapon_kind == false then
                  fail(at("research '" .. upgrade.id .. "' names weapon kind " .. parameter.value))
               end
               if parameter.weapon_kind ~= Enums.WeaponKind.None then
                  kinds[#kinds + 1] = parameter.weapon_kind
               end
            end
         end
         local row: C3ResearchDefinition = {
            id = upgrade.id,
            enabled = upgrade.enabled,
            individual = upgrade.individual,
            private = false,
            century = lower(upgrade.id) == key .. "cen.1",
            level = upgrade.level,
            branch = upgrade.branch,
            x = upgrade.x,
            y = upgrade.y,
            duration = upgrade.time_seconds,
            effect = effect,
            value = upgrade.value,
            tooltip = upgrade.tooltip_type,
            price = amounts(upgrade.price),
            targets = targets,
            weapon_kinds = kinds,
            price_percents = percents,
            activates = {},
            requires = {},
            icon = upgrade.icon,
         }
         rows[#rows + 1] = row
         researchOf[lower(upgrade.id)] = row
      end
   end

   -- A link whose research is not defined is dead: the original ignores it.
   for _, link: any in ipairs(links[key] or {}) do
      local from, to = researchOf[lower(link.source)], researchOf[lower(link.target)]
      if from and to then
         table.insert(from.activates :: { string }, to.id :: string)
      end
   end
   for _, registration: any in ipairs(private[key] or {}) do
      if unmet[lower(registration.id)] then
         continue
      end
      local row = researchOf[lower(registration.id)]
         or fail(at("registers the unknown research '" .. registration.id .. "' as private"))
      row.private = true
   end

   for _, access: any in ipairs(prerequisites[key] or {}) do
      if unmet[lower(access.target)] then
         continue
      end
      local what = "'" .. access.target .. "'"
      local own, studied = memberOf[lower(access.target)], researchOf[lower(access.target)]
      if own then
         own.requires = requirements(access.requires, what)
      elseif studied then
         studied.requires = requirements(access.requires, what)
      else
         fail(
            at(
               "sets requirements for "
                  .. what
                  .. ", which is neither in its roster nor its research"
            )
         )
      end
   end

   for _, producer: any in ipairs(producers[key] or {}) do
      local builds = member(producer.producer, "production").builds :: { C3BuildOption }
      for _, build in ipairs(producer.builds or {}) do
         local product = member(build.sid, "production of '" .. producer.producer .. "'").id
         local listed = false
         for _, other in ipairs(builds) do
            if other.product == product then
               if other.x ~= build.x or other.y ~= build.y then
                  fail(
                     at(
                        "builds '"
                           .. build.sid
                           .. "' in two places of '"
                           .. producer.producer
                           .. "'"
                     )
                  )
               end
               listed = true
            end
         end
         if not listed then
            builds[#builds + 1] = { product = product, x = build.x, y = build.y }
         end
      end
   end
   for _, lock: any in ipairs(locks[key] or {}) do
      local own = memberOf[lower(lock.sid)]
      if own then
         if own.limit or lock.lock_id == "" or lock.count <= 0 then
            fail(at("limits '" .. lock.sid .. "' wrongly"))
         end
         own.limit = { group = lock.lock_id, count = lock.count }
      end
   end
   for _, host: any in ipairs(hosts[key] or {}) do
      local offered = {}
      for _, entry in ipairs(host.research or {}) do
         if entry.id ~= "null" and not unmet[lower(entry.id)] then
            local row = researchOf[lower(entry.id)]
               or fail(
                  at("offers the unknown research '" .. entry.id .. "' at '" .. host.host .. "'")
               )
            offered[#offered + 1] = row.id :: string
         end
      end
      if host.host ~= "null" or #offered > 0 then
         local own = member(host.host, "research")
         if #(own.hosts :: { string }) > 0 then
            fail(at("has two research menus for '" .. host.host .. "'"))
         end
         own.hosts = offered
      end
   end

   -- The editor's palette: by category, then the highest priority, then slot.
   local palette: { any } = {}
   for index, placement: any in ipairs(placements[key] or {}) do
      palette[index] = {
         member = member(placement.object, "editor palette").id,
         category = placement.category,
         priority = placement.priority,
         slot = placement.slot,
         order = index,
      }
   end
   table.sort(palette, function(first, second)
      if first.category ~= second.category then
         return (first.category :: any) < (second.category :: any)
      end
      if first.priority ~= second.priority then
         return first.priority > second.priority
      end
      if first.slot ~= second.slot then
         return first.slot < second.slot
      end
      return first.order < second.order
   end)
   local entries: { C3PaletteEntry } = {}
   for index, entry in ipairs(palette) do
      entries[index] = { member = entry.member, category = entry.category }
   end

   local officers: { C3Recruitment } = {}
   for index, profile: any in ipairs(recruitment[key] or {}) do
      local units, sets = {}, {}
      for at_, unit in ipairs(profile.units or {}) do
         units[at_] = named(unit.sid, "recruitment")
      end
      for at_, set in ipairs(profile.formations or {}) do
         local shapes = {}
         for each, mask in ipairs(set.masks or {}) do
            shapes[each] = formationByWord[lower(mask.sid)]
               or fail(at("recruits into the unknown formation '" .. mask.sid .. "'"))
         end
         sets[at_] = { shapes = shapes }
      end
      officers[index] = {
         officer = named(profile.officer, "recruitment"),
         drummer = if profile.drummer and profile.drummer ~= ""
            then named(profile.drummer, "recruitment")
            else nil,
         units = units,
         formations = sets,
      }
   end

   return {
      id = country.sid,
      playable = country.playable,
      editor_side = EDITOR_SIDES[key],
      members = members,
      palette = entries,
      research = rows,
      recruitment = officers,
      label = NATION_LABELS[key],
      -- A country's music is the sound its id names.
      music = key,
   }
end

-- The data ---------------------------------------------------------------------
local rows = {
   projectiles = {} :: { C3ProjectileDefinition },
   weapons = {} :: { C3WeaponDefinition },
   objects = {} :: { C3ObjectDefinition },
   formations = {} :: { C3FormationDefinition },
   nations = {} :: { C3NationDefinition },
}
for index, source in ipairs(original.projectiles) do
   rows.projectiles[index] = projectile(source)
end
for index, source in ipairs(original.weapons) do
   rows.weapons[index] = weapon(source)
end
for index, source in ipairs(original.objects) do
   rows.objects[index] = object(source)
end
-- The original's first formation is its own word for none.
for _, source in ipairs((original.formations or {}).shapes or {}) do
   if source.id ~= 0 then
      table.insert(rows.formations, formation(source))
   end
end
for index, country in ipairs(original.countries) do
   rows.nations[index] = nation(country)
end
data.projectiles, data.weapons, data.objects = rows.projectiles, rows.weapons, rows.objects
data.formations, data.nations, data.sound_cues = rows.formations, rows.nations, soundCues
local nationByName: { [string]: string } = {}
for _, country in ipairs(original.countries) do
   nationByName[lower(country.sid)] = country.sid
end
data.starts = Starts(C3.read, original.data_version, nationByName, Presets.start_option)
local presets = Presets.presets
presets.peace_times = Presets.peace_times(original.peace_minutes)
do
   local objectOf: { [string]: C3ObjectDefinition } = {}
   for _, row in ipairs(rows.objects) do
      objectOf[row.id :: string] = row
   end
   local members: { Presets.Member }, balloons: { string }, seenResearch = {}, {}, {}
   for _, listed in ipairs(rows.nations) do
      for _, member in ipairs(listed.members :: { C3NationMember }) do
         local row = objectOf[member.object :: string]
         members[#members + 1] = {
            alias = member.id :: string,
            usage = row.usage :: C3ObjectUsage,
            water = row.medium == Medium.Water,
            market = sources[member.object :: string].market == true,
         }
      end
      for _, study in ipairs(listed.research :: { C3ResearchDefinition }) do
         if study.effect == Upgrade.Balloon then
            local id, prefix = study.id :: string, listed.id :: string
            if string.sub(id, 1, #prefix) == prefix then
               id = string.sub(id, #prefix + 1)
            end
            if not seenResearch[id] then
               seenResearch[id] = true
               balloons[#balloons + 1] = id
            end
         end
      end
   end
   presets.content = Presets.content(members, balloons)
   presets.content_selects = Presets.content_selects
end
data.presets = presets

local explosions = original.explosions
explosions.building_debris, explosions.building_nodes = projectiles(explosions.building_nodes), nil
explosions.ship_debris, explosions.ship_nodes = projectiles(explosions.ship_nodes), nil
local globals = original.globals
-- The workers that may head for one resource at once, by its kind; a
-- worker that names none heads for any of seven.
local Resource = Enums.ResourceKind
local TARGETERS = { [Resource.Food] = 4, [Resource.Wood] = 3, [Resource.Stone] = 7 }
local OTHER_TARGETERS = 7
-- What a tree or a stone starts with, as the scenery's initial state rolls
-- it: a tree by its roll's band, a stone always the same.
local AMOUNTS: { [C3ResourceKind]: { C3AmountBandRow } } = {
   [Resource.Wood] = {
      { above = 0.8, base = 8000, spread = 1 },
      { above = 0.65, base = 125, spread = 4 },
      { above = 0.2, base = 10, per_roll = 50, per_roll_spread = 50 },
      { base = 10 },
   },
   [Resource.Stone] = { { base = 10000000 } },
}
local combat = original.combat
local gathering: { C3GatheringRow } = {}
for index, row in ipairs(original.gathering) do
   gathering[index] = {
      resource = row.resource,
      hits = row.hits,
      portion = row.portion,
      workers = row.attackers,
      work_radius = row.radius,
      targeters = TARGETERS[row.resource]
         or fail("no targeters for resource " .. tostring(row.resource)),
      amounts = AMOUNTS[row.resource],
   }
end
-- Key colours for 16 players (0..15) plus mercenaries (16): the game's
-- own, then white, magenta and grey where it gives none.
local DEFAULT_EXTENDED_COLORS: { [number]: C3PlayerColor } = {
   [15] = { red = 232 / 255, green = 232 / 255, blue = 238 / 255 },
   [16] = { red = 212 / 255, green = 48 / 255, blue = 212 / 255 },
   [17] = { red = 120 / 255, green = 120 / 255, blue = 120 / 255 },
}
-- The locale key naming each colour, by the same index.
local COLOR_NAMES = {
   "red",
   "blue",
   "turquoise",
   "purple",
   "orange",
   "green",
   "light_blue",
   "pink",
   "yellow",
   "teal",
   "light_green",
   "olive",
   "brown",
   "dark_grey",
   "white",
   "magenta",
   "grey",
}
local playerColors: { C3PlayerColor } = {}
local stockColors = original.interface.player_colors
for index = 1, math.max(#stockColors, 17) do
   local entry = stockColors[index]
      or DEFAULT_EXTENDED_COLORS[index]
      or fail("no colour for player " .. index)
   local name = COLOR_NAMES[index]
   playerColors[index] = {
      red = entry.red,
      green = entry.green,
      blue = entry.blue,
      name = if name ~= nil then "ui.player_color." .. name else nil,
   }
end

data.rules = {
   market = original.market,
   market_trade_weight = original.market_trade_weight,
   explosions = explosions,
   player_colors = playerColors,
   alarm_interval = original.interface.alarm_interval_seconds,
   gathering = gathering,
   gathering_workers = globals.attackers,
   gathering_targeters = OTHER_TARGETERS,
   food_per_unit = globals.food_per_unit,
   field_hit_points = globals.field_hp,
   capture_radius = globals.capture_radius,
   protection_radius = globals.protection_radius,
   block_shot_radius = globals.block_shot_radius,
   expensive_cannons_factor = globals.expensive_cannons,
   expensive_mercenaries_factor = globals.expensive_mercenaries,
   progress_per_construct_hit = globals.progress_per_hit,
   repair_hit_points = globals.repair_hp,
   squad_hold_seconds = globals.squad_hold_seconds,
   squad_dismiss_share = globals.squad_dismiss_share,
   construct_hit_build_time = globals.construct_hit_build_time,
   -- Values that only the original's routines hold, where a mod that edits
   -- the routine sets its own.
   -- Protected artillery blows up when its captors outnumber one, two,
   -- three or four protectors this much.
   overwhelming_captors = { 1, 4, 8, 11 },
   -- An AI's captured building or unit dies unless a roll stays within its
   -- chance.
   building_capture_keep_chance = 0.25,
   capture_keep_chances = {
      { usage = Usage.SuperMortar, chance = 0.46875 * 1.25 },
      { usage = Usage.Cannon, chance = 0.3125 * 1.25 },
      { usage = Usage.Mortar, chance = 0.125 * 1.125 },
      { usage = Usage.Peasant, chance = 0.546875 },
   },
   -- The caps on a price's growth.
   mercenary_price_cap = 2,
   price_cap = 20000,
   -- How a mill sows: rows of fields each way a step apart on a grid
   -- turned 45 degrees, each field standing along the grid's diagonal (in the
   -- game's axes); a field grows by stages and rests once reaped.
   sowing = {
      field = globals.field,
      rows = 7,
      spacing = 1.6981,
      yaw = -135,
      stage_seconds = 21.875,
      regrow_seconds = 31.25,
   },
   -- A felled tree's stump by a roll, the first stump rescaled by another.
   stumps = {
      {
         number = 2,
         model = "pinestump.2",
         mesh = "pinestump2.mesh",
         above = 0.9,
         minimum_scale = 1,
      },
      {
         number = 3,
         model = "pinestump.3",
         mesh = "pinestump3.mesh",
         above = 0.7,
         minimum_scale = 1,
      },
      {
         number = 1,
         model = "pinestump.1",
         mesh = "pinestump1.mesh",
         above = 0.2,
         minimum_scale = 0.8,
         scale_spread = 0.5,
      },
      { number = 4, model = "pinestump.4", mesh = "pinestump4.mesh", minimum_scale = 1 },
   } :: { C3StumpRow },
   -- Headshots and the moving cavalry penalty.
   headshot_chance = 0.05,
   headshot_damage = 500,
   moving_cavalry_penalty = 5,
   -- The bridge the original lays: its pieces and where it lays them, the
   -- turned pieces maps hold, and its pieces' collider walkway, measured
   -- from the collider meshes at the pieces' model scale.
   bridge = {
      name = "misbridge",
      start_piece = "misbridge4",
      span_pieces = { "misbridge2", "misbridge3" },
      end_piece = "misbridge1",
      turned = {
         { name = "misbridge4a", of = "misbridge4" },
         { name = "misbridge2a", of = "misbridge2" },
         { name = "misbridge3a", of = "misbridge3" },
         { name = "misbridge1a", of = "misbridge1" },
      },
      scale = 1.15,
      span = 2.81,
      end_offset = 1.07,
      height = 0.4876,
      walkway = 0.124,
      half_width = 1.5,
      knee = 1.65,
      foot = 2.31,
      pad = 2.23,
      foot_depth = 0.78,
      knee_share = 0.6,
      model_scale = 0.6334,
   },
   -- Where an academy's balloon goes: the ring round the academy and the
   -- 2x2 collision object it tries each spot with.
   balloon = {
      object = original.balloon_object,
      ring_step = 2.5,
      angle_step = 20,
      drift_after = 18,
      tries = 36,
      give_up_angle = 270,
      probe_size = 2,
   },
   -- The famine and mutiny odds, out of the 32768 of the scripts' random
   -- roll, by the shortages rule: mild, normal and harsh are the original's
   -- easy, normal and hard difficulty.
   shortage_odds = {
      { rule = "mild", famine = 5, mutiny = 100 },
      { rule = "normal", famine = 12, mutiny = 200 },
      { rule = "harsh", famine = 50, mutiny = 6000 },
   },
   -- A gun holds a canister shot unless the enemies round six points along
   -- its line, weighted, number four times its friends; a multi-barrel
   -- cannon weighs the near points more. A cannonball looks round its
   -- target as far as its dispersion spreads, plus a mortar's or any
   -- other gun's margin.
   friendly_fire = {
      enemy_share = 4,
      canister_samples = {
         { radius = 0.47, distance = 0.75, weight = 4 },
         { radius = 0.94, distance = 1.5, weight = 4 },
         { radius = 1.41, distance = 3, weight = 4 },
         { radius = 2.35, distance = 4.875, weight = 4 },
         { radius = 2.82, distance = 6.75, weight = 4 },
         { radius = 3.29, distance = 8.625, weight = 2 },
      },
      canister_weights = { { usage = Usage.MultiBarrelCannon, weights = { 5, 4, 3, 1, 1, 1 } } },
      explosion_margin = 1.25,
      explosion_margins = { { usage = Usage.Mortar, margin = 3.75 } },
   },
   -- The Renaissance mod's mortars rule: the super-mortar's first weapon
   -- by the rule, its pause in frames and dispersion in pixels as the mod
   -- sets them, and a shot's iron and coal.
   mortars = {
      {
         rule = "stronger",
         damage = 200,
         pause_frames = 125,
         dispersion = original.pixels_to_tiles(100),
         shot_cost = {
            { resource = Enums.ResourceKind.Iron, value = 10 },
            { resource = Enums.ResourceKind.Coal, value = 15 },
         },
      },
      {
         rule = "weaker",
         damage = 200,
         pause_frames = 500,
         dispersion = original.pixels_to_tiles(400),
         shot_cost = {
            { resource = Enums.ResourceKind.Iron, value = 40 },
            { resource = Enums.ResourceKind.Coal, value = 60 },
         },
      },
   },
   -- Combat and squads.
   melee_attack_radius = combat.melee_attack_radius,
   melee_guard_search_radius = combat.melee_guard_search_radius,
   victim_at_target_radius = combat.victim_at_target_radius,
   run_away_delay = combat.run_away_delay,
   attack_radius_dispersion = combat.attack_radius_dispersion,
   body_material = combat.body_material,
   building_material = combat.building_material,
   wood_material = combat.wood_material,
   iron_material = combat.iron_material,
   officer_search_radius = combat.officer_search_radius,
   -- A captor within the block-shot radius holds a captive's next shot 100
   -- frames.
   blocked_shot_seconds = 100 * combat.frames_to_time,
   death = original.death,
   -- The fleet and the players.
   transport_open_seconds = original.fleet.open_trap_seconds,
   ship_ashore_check_seconds = original.fleet.find_best_position_seconds,
   ship_construction_roll = original.fleet.ship_construction_roll,
   player_check_seconds = original.fleet.check_exists_seconds,
   -- A fishing boat roams 0.5..1.5 times this far and unloads this near
   -- its port.
   fishing_roam_radius = 15,
   fishing_unload_distance = 4,
   -- An infinite order whose unit costs food waits under this much food.
   infinite_order_food_reserve = 500,
   market_ai_role = original.market_ai_role,
   -- Market costs relax 2.5% of their gap a second.
   market_recovery_per_second = 0.025,
   -- Mines' raw income per authored frame banks over 256/1.024.
   resource_income_divisor = 250,
   -- Under 500 food or gold a player hears it runs low.
   low_resource_notice = 500,
   -- A unit that could not pay for a shot waits 64 frames.
   unpaid_shot_wait_seconds = 64 * combat.frames_to_time,
   -- The formation limits a move sets. The water branch leaves the line
   -- width at the initial 30 and the group distance at the rotate brush's 0,
   -- so ships never chain.
   land_move_brush = {
      max_groups_angle = 20,
      max_groups_distance = 20,
      max_line_width = 40,
      row_shift = 1,
   },
   water_move_brush = {
      max_groups_angle = 10,
      max_groups_distance = 0,
      max_line_width = 30,
      row_shift = 2,
   },
   -- A wall piece killed by a hit takes down every wall and gate this near;
   -- no other wall may stand this near a gate's centre.
   wall_breach_radius = 1.5,
   gate_neighbor_radius = 1.85,
   -- The building placement test: the unit and resource radii its callers
   -- pass, the stone and food margins and the height delta it holds, and the
   -- port point's least distance.
   placement = {
      building_clearance = original.placement.building_clearance,
      deposit_radius = original.placement.deposit_radius,
      unit_radius = 0.26,
      resource_radius = 0.5,
      stone_margin = 0.45,
      food_margin = 0.5,
      height_delta = 0.275,
      port_point_minimum_distance = 7.5,
   },
   mercenary_nation = nationByName[lower(original.mercenary_country)]
      or fail "the mercenary country is no nation",
   -- A definition's fog sight radius is floor(20 + 4 * vision).
   vision_base = 20,
   vision_per_level = 4,
   unit_collision_radius = original.unit_collision_radius,
}
-- What scenery's names say beyond what it yields. Winter drops leaf trees;
-- only the desert shows desert scenery; the palettes hide the field a mill
-- sows and the original's helper unit. A sown field's look by stage:
-- resting, sprouting to ripe, mature, harvested, nearly depleted, each
-- with its winter look.
data.scenery = {
   winter_dropped = { "leaftree" },
   desert_only = { "desert" },
   hidden = { globals.field, "unitbox" },
   field_looks = {
      globals.field .. "7",
      globals.field .. "1",
      globals.field .. "2",
      globals.field .. "3",
      globals.field .. "4",
      globals.field,
      globals.field .. "5",
      globals.field .. "6",
   },
   winter_look = "w",
}
local vanillaCountries: { C3MapCountryIndex } = {}
for _, entry in ipairs(original.countries) do
   vanillaCountries[#vanillaCountries + 1] = { index = entry.slot, nation_id = entry.sid }
end
local vanillaMembers: { C3MapMemberIndex } = {}
for _, entry in ipairs(original.country_memberships) do
   vanillaMembers[#vanillaMembers + 1] =
      { nation_id = entry.country, member_index = entry.priority, object_sid = entry.sid }
end
local vanillaUpgrades: { C3MapUpgradeIndex } = {}
for _, entry in ipairs(original.research.upgrades or {}) do
   vanillaUpgrades[#vanillaUpgrades + 1] =
      { nation_id = entry.country, slot = entry.slot, upgrade_id = entry.id }
end
local vanillaFormations: { C3MapFormationIndex } = {}
for _, entry in ipairs(original.formations.shapes or {}) do
   vanillaFormations[#vanillaFormations + 1] = { index = entry.id, formation_id = entry.sid }
end
local vanillaMarkers: { C3MapMarkerIndex } = {}
for _, entry in ipairs(original.scenario_markers or {}) do
   vanillaMarkers[#vanillaMarkers + 1] = { index = entry.index, prop_name = entry.prop_name }
end
data.vanilla_map = {
   building_tag = original.collision_tags.building,
   wall_tag = original.collision_tags.wall,
   terrain_tag = original.collision_tags.terrain,
   water_tag = original.collision_tags.water,
   bridge_tag = original.collision_tags.bridge,
   land_border_tag = original.collision_tags.land_border,
   water_border_tag = original.collision_tags.water_border,
   shore_band_width = original.collision_tags.shore_band_width,
}

-- Animations ---------------------------------------------------------------------
-- The clips the original's unit scripts play, by their words, and the
-- states its ACLs call back into.
local anim = original.animation
local function word(name: string): C3ClipChoice
   return { name = anim(name) }
end
-- A unit's first clip of a kind: attack0's word without its weapon.
local function prefix(name: string): C3ClipChoice
   return { name = (string.gsub(name, "%d+$", "")), prefix = true }
end
local function plays(name: string, clips: { C3ClipChoice }): C3PresentationRole
   return { plays = anim(name), clips = clips }
end
data.animations = {
   walk = anim "walk",
   attacks = { anim "attack0", anim "attack1", anim "attack2" },
   deaths = { anim "death0", anim "death1", anim "death2" },
   -- The clips the end of an attack keeps the weapon's stance after; any
   -- other lowers it to plain idle.
   ready_stance = {
      anim "trans10",
      anim "trans20",
      anim "walk0",
      anim "prepare0",
      anim "attack0",
      anim "idle0",
      anim "trans01",
      anim "trans21",
      anim "walk1",
      anim "prepare1",
      anim "attack1",
      anim "idle1",
      anim "trans02",
      anim "trans12",
      anim "walk2",
      anim "prepare2",
      anim "attack2",
      anim "idle2",
   },
   attack_callback = "OnAclAnimationReachedAttack",
   attack_end_callback = "OnAclAnimationReachedAttackEnd",
   work_callback = "OnAclAnimationReachedWork",
   construct_callback = "OnAclAnimationReachedConstruct",
   -- What a unit plays while it works, carries, attacks, builds and dies;
   -- where an actor lacks the clip, the ones after it stand in (ours).
   presentation = {
      gathering_wood = plays("workwood", { word "workwood", word "workfood" }),
      gathering_stone = plays("workstone", { word "workstone" }),
      gathering_food = plays("workfood", { word "workfood", word "workwood" }),
      walking_with_wood = plays("walkwood", { word "walkwood" }),
      walking_with_food = plays("walkfood", { word "walkfood" }),
      walking_with_stone = plays("walkstone", { word "walkstone" }),
      idle_with_wood = plays("idlewood", { word "idlewood" }),
      idle_with_food = plays("idlefood", { word "idlefood" }),
      idle_with_stone = plays("idlestone", { word "idlestone" }),
      -- A weapon's own clip replaces it at play time.
      attacking = plays("attack0", { prefix(anim "attack0") }),
      building = plays("construct", { word "construct", prefix(anim "attack0") }),
      dead = plays("death", { word "death", prefix(anim "death") }),
   },
   -- The tool a peasant's first child shows by the clip it plays; none
   -- for any other clip.
   peasant_tools = {
      { clip = anim "walkfood", actor = original.peasant_tool "bag" },
      { clip = anim "walkwood", actor = original.peasant_tool "lumber" },
      { clip = anim "walkstone", actor = original.peasant_tool "cart" },
      { clip = anim "idlefood", actor = original.peasant_tool "bag" },
      { clip = anim "idlewood", actor = original.peasant_tool "lumber" },
      { clip = anim "idlestone", actor = original.peasant_tool "cart" },
      { clip = anim "workfood", actor = original.peasant_tool "hoe" },
      { clip = anim "workwood", actor = original.peasant_tool "axe" },
      { clip = anim "workstone", actor = original.peasant_tool "pick" },
      { clip = anim "attack0", actor = original.peasant_tool "axe" },
      { clip = anim "construct", actor = original.peasant_tool "hammer" },
   },
}
C3.map_import = {
   countries = vanillaCountries,
   members = vanillaMembers,
   upgrades = vanillaUpgrades,
   formations = vanillaFormations,
   scenario_markers = vanillaMarkers,
}

-- Scenery ------------------------------------------------------------------------
-- What each scenery object yields, by the names a map gives it: its base
-- name and its prop file's. The original's scenery state decides, run as
-- the engine runs it when it creates the object, so a mod's own scenery
-- script decides for its trees.
local Sections = require "@original/sections"
local Rows = require "@original/rows"

local function read(path: string): string
   return C3.read(path) or fail("the original's " .. path .. " is missing")
end

-- The base name a prop declares: its first assignment of it, in any case.
local function baseName(text: string): string?
   for line in string.gmatch(text, "[^\r\n]+") do
      local key, value = string.match(line, "^%s*([%a_]+)%s*=%s*(.-)%s*$")
      if key and lower(key) == "basename" then
         return value
      end
   end
   return nil
end

local reader = Sections.reader(function(path: string)
   return Sections.parse(path, read(path))
end)
local yields: { C3SceneryYieldDefinition }, named: { [string]: boolean } = {}, {}
local function yield(name: string, resource: C3ResourceKind)
   if name ~= "" and not named[lower(name)] then
      named[lower(name)] = true
      yields[#yields + 1] = { name = name, resource = resource }
   end
end
for _, registry in ipairs(reader.all "data/objects/objects.lib") do
   local collection = Rows.opt_str(registry.root, "ObjectCollection.LoadFromFile")
   if
      Rows.opt_str(registry.root, "Name") == "env"
      and collection
      and string.find(collection, "%S")
   then
      for _, file in
         ipairs(Rows.list(reader.first(collection), "ObjectItems", function(item)
            return Rows.str(item, "PropertiesFileName")
         end))
      do
         if string.find(file, "%S") then
            local path = Sections.normalize(file)
            local stem = string.match(path, "([^/]*)%.[^./]*$") or path
            local base = baseName(read(path)) or stem
            local resource = original.yields(base)
            if resource ~= nil then
               yield(base, resource)
               yield(stem, resource)
            end
         end
      end
   end
end
data.scenery_yields = yields

-- Deposits -----------------------------------------------------------------------
-- The scenery a mine stands on: what its model yields, as the scenery state
-- decides; its desert look, the model the desert reloads it as; and the
-- patterns of the generator's group for it that cut the ground under each.
local DEPOSITS = {
   {
      model = "minegold",
      patterns = { "mng_1" },
      desert = { "desert_mng_1_a", "desert_mng_2_a", "desert_mng_3_a" },
   },
   {
      model = "mineiron",
      patterns = { "mni_1" },
      desert = { "desert_mni_1_a", "desert_mni_2_a", "desert_mni_3_a" },
   },
   {
      model = "minecoal",
      patterns = { "mnc_1" },
      desert = { "desert_mnc_1_a", "desert_mnc_2_a", "desert_mnc_3_a" },
   },
}
local deposits: { C3DepositDefinition } = {}
for _, row in ipairs(DEPOSITS) do
   local resource = original.yields(row.model)
      or fail("deposit '" .. row.model .. "' yields nothing")
   local desert = row.model .. "s"
   if original.yields(desert) ~= resource then
      fail("deposit '" .. desert .. "' yields otherwise than '" .. row.model .. "'")
   end
   deposits[#deposits + 1] = {
      model = row.model,
      resource = resource,
      desert_model = desert,
      patterns = row.patterns,
      desert_patterns = row.desert,
   }
end
data.deposits = deposits
-- The interface ------------------------------------------------------------------
-- How the selection panel shows the data's kinds.
local WK = Enums.WeaponKind
-- A weapon kind's damage hint, and the kinds whose protection the panel
-- shows, in its order, each with its hint. The original's hint routine
-- leaves the cannonball's damage text unset by a slip; its hint table
-- names it, and so do we.
local DAMAGE_HINTS = {
   [WK.Sword] = 0,
   [WK.Pike] = 1,
   [WK.Bullet] = 2,
   [WK.Arrow] = 3,
   [WK.Cannonball] = 4,
   [WK.Canister] = 5,
   [WK.FireArrow] = 6,
   [WK.MortarShell] = 7,
}
local PROTECTED = { WK.Sword, WK.Pike, WK.Bullet, WK.Arrow, WK.Cannonball, WK.Canister }
local kindLooks: { C3WeaponKindLook } = {}
local iconsOf: { [any]: any } = {}
for _, icons in ipairs(original.weapon_kind_icons) do
   iconsOf[icons.kind] = icons
end
for index, kind in ipairs(PROTECTED) do
   local icons = iconsOf[kind] or fail "the original has no icons for a protected weapon kind"
   kindLooks[#kindLooks + 1] = {
      kind = kind,
      damage_icon = icons.damage,
      damage_hint = "unitpanel.hint.damage.weaponkind." .. DAMAGE_HINTS[kind],
      protection_icon = icons.protection,
      protection_hint = "unitpanel.hint.protection.weaponkind." .. (index - 1),
   }
end
for _, icons in ipairs(original.weapon_kind_icons) do
   if not table.find(PROTECTED, icons.kind) then
      local hint = DAMAGE_HINTS[icons.kind]
      kindLooks[#kindLooks + 1] = {
         kind = icons.kind,
         damage_icon = icons.damage,
         damage_hint = if hint then "unitpanel.hint.damage.weaponkind." .. hint else nil,
      }
   end
end
-- A squad's formation buttons by the kind of formation, on foot and on
-- horse: the original turns a horse squad's buttons around and names two
-- of them its own way.
local CONTROL = original.control_icons
local function button(row: number, title: string, shape: string): C3FormationButtonLook
   return { row = row, title = "control.btn." .. title, icon = CONTROL .. shape .. "formation" }
end
-- The resources as the panels show them: in the resource panel's order,
-- which swaps the original's food and wood, each with its name's text key,
-- its icon and the HUD's marker by the resource's number, and the panel's
-- hint, which only food shows without its second line.
local RESOURCE_PANEL = { 2, 1, 3, 4, 5, 6 }
local resourceWords: { [any]: string } = {}
for enumName, kind in pairs(Enums.ResourceKind) do
   resourceWords[kind] = lower(enumName)
end
local resources: { C3ResourceLook } = {}
for _, number in ipairs(RESOURCE_PANEL) do
   local kind = original.resources[number] or fail("the original has no resource " .. number)
   local resourceWord = resourceWords[kind]
   resources[#resources + 1] = {
      resource = kind,
      name = resourceWord,
      label = "restype." .. number,
      icon = original.resource_icons .. number,
      marker = "hud.res." .. number,
      hint = "resourcepanel." .. resourceWord .. ".hint",
      hint_more = if kind ~= Enums.ResourceKind.Food
         then "resourcepanel." .. resourceWord .. ".hint.add"
         else nil,
   }
end
data.interface = {
   weapon_kinds = kindLooks,
   resources = resources,
   -- A depot's limit of each artillery type, by type.
   artillery_limits = {
      "unitpanel.info.artlimit.cannon",
      "unitpanel.info.artlimit.howitzers",
      "unitpanel.info.artlimit.mortars",
      "unitpanel.info.artlimit.multicannon",
   },
   horse_usages = { Usage.FastHorse, Usage.HeavyHorse, Usage.HorseShooter },
   formation_buttons = {
      {
         hotkey = "squad:rank",
         foot = button(0, "squadformline", "line"),
         horse = button(2, "squadformsquare", "square"),
      },
      {
         hotkey = "squad:column",
         foot = button(1, "squadformcolumn", "column"),
         horse = button(1, "cavsquadformwedge", "column"),
      },
      {
         hotkey = "squad:square",
         foot = button(2, "squadformsquare", "square"),
         horse = button(0, "cavsquadformline", "line"),
      },
   },
}
