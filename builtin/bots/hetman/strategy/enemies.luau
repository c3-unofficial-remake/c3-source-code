--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Per-opponent strategic model, built strictly from fair fog: army estimate
-- and arm composition, economy estimate, play profile (rush, boom, turtle,
-- raider, even), weak points (far mines, unguarded ports, exposed centres,
-- peasants, production lines), and observed defence response time and origin.
local Enums = require "@lib/enums"
local world = require "@pkg/world"
type Point = world.Point
type Entity = world.Entity
local intel = require "@pkg/war/intel"
local sight = require "@pkg/war/sight"
local picture = require "@pkg/war/picture"

export type Profile = "even" | "rush" | "boom" | "turtle" | "raider"
export type WeakKind = "far_mine" | "mine" | "port" | "center" | "peasants" | "lines"

export type Composition = {
   foot: number,
   shot: number,
   horse: number,
   guns: number,
   total: number,
   horse_share: number,
   shot_share: number,
   gun_share: number,
}

export type WeakPoint = {
   key: string,
   kind: WeakKind,
   id: number?,
   x: number,
   z: number,
   owner: number,
   landmass: number,
   distance_from_town: number,
   defence: number,
   value: number,
   exposure: number,
}

export type Sample = {
   t: number,
   own: number,
   enemy: number,
   own_eco: number,
   enemy_eco: number,
}

export type EnemyModel = {
   slot: number,
   alive: boolean,
   start: Point?,
   army: number,
   known: number,
   composition: Composition,
   eco: number,
   eco_ratio: number,
   score: number,
   centers: number,
   mines: number,
   far_mines: number,
   ports: number,
   lines: number,
   towers: number,
   peasants: number,
   profile: Profile,
   profile_at: number,
   army_away: boolean,
   army_distance: number,
   away_share: number,
   weak_points: { WeakPoint },
   response_seconds: number,
   response_samples: number,
   defence_origin: Point?,
   rushed_at: number,
   raided_at: number,
   came_at: number,
   scouted_at: number,
   samples: { Sample },
}

export type SavedEnemy = {
   slot: number,
   profile: string,
   profile_at: number,
   response_seconds: number,
   response_samples: number,
   defence_origin: Point?,
   rushed_at: number,
   raided_at: number,
   came_at: number,
   scouted_at: number,
   samples: { Sample },
}

export type Saved = {
   enemies: { SavedEnemy },
}

local enemies = {
   list = {} :: { EnemyModel },
   by_slot = {} :: { [number]: EnemyModel },
   primary = nil :: EnemyModel?,
   own_eco = 0,
   own_score = -1,
}

local ROLE = world.ROLE
local Usage = Enums.ObjectUsage
local SCAN_SECONDS = 3
local SAMPLE_SECONDS = 20
local MAX_SAMPLES = 8
local SHOT_REACH = 8
local FAR_MINE_DISTANCE = 36
local LOCAL_DEFENCE_RADIUS = 36
local NEARBY_DEFENCE_RADIUS = 72
local CORE_TOWN_RADIUS = 60
local EXPOSED_CENTER_DISTANCE = 55
local AWAY_DISTANCE = 70
local RUSH_MINUTES = 15
local RUSH_FORCE = 250
local RUSH_MIN_FLOOR = 150
local ALERT_SECONDS = 240
local PROFILE_HOLD_SECONDS = 90
local BOOM_MINUTE = 3.0
local BOOM_GROWTH = 1.25
local TURTLE_MINUTE = 8
local TURTLE_SECONDS = 210
local DEFAULT_RESPONSE = 45
local RESPONSE_ALPHA = 0.35
local PEASANT_CELL = 24

local BASE_VALUE: { [string]: number } = {
   far_mine = 75,
   mine = 48,
   port = 72,
   center = 100,
   peasants = 50,
   lines = 40,
}

local scanned_at = -math.huge
local sampled_at = -math.huge
local SCANS_PER_THINK = 2
local scan_cursor = 1
local scan_scores: { [number]: number }? = nil
local pending_load: { [number]: SavedEnemy } = {}

local function empty_composition(): Composition
   return {
      foot = 0,
      shot = 0,
      horse = 0,
      guns = 0,
      total = 0,
      horse_share = 0,
      shot_share = 0,
      gun_share = 0,
   }
end

local function make_model(raw: intel.Enemy): EnemyModel
   local saved = pending_load[raw.slot]
   pending_load[raw.slot] = nil
   local profile: Profile = "even"
   if saved then
      local p = saved.profile
      if p == "rush" or p == "boom" or p == "turtle" or p == "raider" or p == "even" then
         profile = p
      end
   end
   return {
      slot = raw.slot,
      alive = raw.alive,
      start = raw.start,
      army = raw.estimate,
      known = raw.known,
      composition = empty_composition(),
      eco = 0,
      eco_ratio = 1,
      score = -1,
      centers = 0,
      mines = 0,
      far_mines = 0,
      ports = 0,
      lines = 0,
      towers = 0,
      peasants = 0,
      profile = profile,
      profile_at = if saved then saved.profile_at else -1e9,
      army_away = false,
      army_distance = 0,
      away_share = 0,
      weak_points = {},
      response_seconds = if saved and saved.response_seconds > 0
         then saved.response_seconds
         else DEFAULT_RESPONSE,
      response_samples = if saved then saved.response_samples else 0,
      defence_origin = if saved then saved.defence_origin else nil,
      rushed_at = if saved then saved.rushed_at else -1e9,
      raided_at = if saved then saved.raided_at else -1e9,
      came_at = if saved then saved.came_at else 0,
      scouted_at = if saved then saved.scouted_at else 0,
      samples = if saved and saved.samples then saved.samples else {},
   }
end

local function compute_own_eco(): number
   local centers = world.built(ROLE.center)
   local mines = world.built(ROLE.gold_mine)
      + world.built(ROLE.iron_mine)
      + world.built(ROLE.coal_mine)
   local ports = world.built(ROLE.port)
   local lines = world.built(ROLE.barracks)
      + world.built(ROLE.stable)
      + world.built(ROLE.diplomacy)
      + world.built(ROLE.depot)
   local peasants = #world.peasants + world.miners
   return centers * 30 + mines * 22 + ports * 18 + lines * 15 + peasants * 1.5
end

local function read_scores(): { [number]: number }
   local scores: { [number]: number } = {}
   local starts = c3.map.starts()
   for index = 1, starts.count do
      local slot = starts:slot(index)
      if slot > 0 then
         scores[slot] = starts:score(index)
      end
   end
   return scores
end

local function update_composition(model: EnemyModel)
   local foot, shot, horse, guns = 0, 0, 0, 0
   local census = c3.seen.census(model.slot)
   for index = 1, census.count do
      local known = census:known(index)
      if known <= 0 then
         continue
      end
      local fact = world.fact_of(world.name(census:definition(index)))
      if fact == nil then
         continue
      end
      local weight = intel.force_of(fact)
      if weight <= 0 then
         continue
      end
      local total = known * weight
      if fact.artillery then
         guns += total
      elseif fact.mounted then
         horse += total
      elseif fact.attack_range >= SHOT_REACH then
         shot += total
      else
         foot += total
      end
   end
   local sum = foot + shot + horse + guns
   model.composition = {
      foot = foot,
      shot = shot,
      horse = horse,
      guns = guns,
      total = sum,
      horse_share = if sum > 0 then horse / sum else 0,
      shot_share = if sum > 0 then shot / sum else 0,
      gun_share = if sum > 0 then guns / sum else 0,
   }
end

local function town_distance(point: Point, raw: intel.Enemy): number
   local best = if raw.start then world.distance(point, raw.start) else 0
   for _, center in raw.centers do
      local d = world.distance(point, center)
      if d < best then
         best = d
      end
   end
   return best
end

-- What the enemy faced now is ahead of the others by, in priority.
local PRIMARY_LEAD = 60

local function update_army_position(
   model: EnemyModel,
   raw: intel.Enemy,
   on_home_half: { [sight.Group]: boolean }
)
   local total_strength, away_strength, weighted_dist = 0, 0, 0
   for _, group in sight.groups do
      if group.owner ~= model.slot then
         continue
      end
      local eff = group.strength * group.confidence
      if eff <= 0 then
         continue
      end
      local dist = town_distance(group, raw)
      total_strength += eff
      weighted_dist += dist * eff
      local home_half = on_home_half[group]
      if dist >= AWAY_DISTANCE or home_half then
         away_strength += eff
      end
      if group.visible and home_half then
         model.came_at = world.seconds
      end
   end
   if total_strength > 0 then
      model.army_distance = weighted_dist / total_strength
      model.away_share = away_strength / total_strength
      model.army_away = model.away_share >= 0.45
         and away_strength >= math.max(80, model.known * 0.35)
   else
      model.army_distance = 0
      model.away_share = 0
      model.army_away = false
   end
end

local function local_defence(point: Point, dist_from_town: number, raw: intel.Enemy): number
   local near = intel.near(point, LOCAL_DEFENCE_RADIUS)
   local wide = intel.near(point, NEARBY_DEFENCE_RADIUS)
   local def = near + math.max(0, wide - near) * 0.75
   if raw.alive and dist_from_town < CORE_TOWN_RADIUS then
      local town_weight = 1 - dist_from_town / CORE_TOWN_RADIUS
      def += math.max(0, raw.estimate - raw.known) * 0.55 * town_weight
   end
   return def
end

local function update_economy_and_weak_points(model: EnemyModel, raw: intel.Enemy, score: number)
   local centers, mines, far_mines, ports, lines, towers = 0, 0, 0, 0, 0, 0
   local weak: { WeakPoint } = {}
   local away_bonus = if model.army_away then 0.3 else 0

   for _, building in raw.buildings do
      local fact = world.fact(building)
      if fact == nil then
         continue
      end
      local role = fact.ai_role
      if
         fact.usage ~= Usage.Center
         and fact.usage ~= Usage.Mine
         and role ~= ROLE.port
         and role ~= ROLE.barracks
         and role ~= ROLE.stable
         and role ~= ROLE.diplomacy
         and role ~= ROLE.depot
      then
         if fact.usage == Usage.Tower and fact.armed then
            towers += 1
         end
         continue
      end
      local dist = town_distance(building, raw)
      local def = local_defence(building, dist, raw)
      local land = world.landmass(building)
      if fact.usage == Usage.Center then
         centers += 1
         local exp =
            math.clamp((dist / 120) + (if def < 120 then 0.35 else 0) + away_bonus, 0.1, 1.5)
         if dist >= EXPOSED_CENTER_DISTANCE or def < 150 or model.army_away then
            weak[#weak + 1] = {
               key = "center:" .. building.id,
               kind = "center",
               id = building.id,
               x = building.x,
               z = building.z,
               owner = model.slot,
               landmass = land,
               distance_from_town = dist,
               defence = def,
               value = BASE_VALUE.center,
               exposure = exp,
            }
         end
      elseif fact.usage == Usage.Mine then
         mines += 1
         local is_far = dist >= FAR_MINE_DISTANCE
         if is_far then
            far_mines += 1
         end
         local kind: WeakKind = if is_far then "far_mine" else "mine"
         local exp = math.clamp(
            (if is_far then 0.7 else 0.25)
               + math.min(0.5, dist / 180)
               + (if def < 80 then 0.35 else 0)
               + away_bonus,
            0.1,
            1.8
         )
         weak[#weak + 1] = {
            key = kind .. ":" .. building.id,
            kind = kind,
            id = building.id,
            x = building.x,
            z = building.z,
            owner = model.slot,
            landmass = land,
            distance_from_town = dist,
            defence = def,
            value = BASE_VALUE[kind],
            exposure = exp,
         }
      elseif role == ROLE.port then
         ports += 1
         local exp = math.clamp(
            0.45 + math.min(0.4, dist / 180) + (if def < 100 then 0.4 else 0) + away_bonus,
            0.1,
            1.6
         )
         weak[#weak + 1] = {
            key = "port:" .. building.id,
            kind = "port",
            id = building.id,
            x = building.x,
            z = building.z,
            owner = model.slot,
            landmass = land,
            distance_from_town = dist,
            defence = def,
            value = BASE_VALUE.port,
            exposure = exp,
         }
      elseif
         role == ROLE.barracks
         or role == ROLE.stable
         or role == ROLE.diplomacy
         or role == ROLE.depot
      then
         lines += 1
         if def < 180 or model.army_away then
            local exp = math.clamp(
               0.2 + math.min(0.3, dist / 180) + (if def < 100 then 0.25 else 0) + away_bonus,
               0.1,
               1.3
            )
            weak[#weak + 1] = {
               key = "lines:" .. building.id,
               kind = "lines",
               id = building.id,
               x = building.x,
               z = building.z,
               owner = model.slot,
               landmass = land,
               distance_from_town = dist,
               defence = def,
               value = BASE_VALUE.lines,
               exposure = exp,
            }
         end
      end
   end

   -- Cluster exposed enemy peasants by cell.
   local cells: { [number]: { x: number, z: number, count: number } } = {}
   for _, peasant in raw.peasants do
      local key = (math.floor(peasant.x / PEASANT_CELL) + 4096) * 8192
         + math.floor(peasant.z / PEASANT_CELL)
         + 4096
      local cell = cells[key]
      if cell == nil then
         cell = { x = 0, z = 0, count = 0 }
         cells[key] = cell
      end
      cell.x += peasant.x
      cell.z += peasant.z
      cell.count += 1
   end
   for key, cell in cells do
      if cell.count < 3 then
         continue
      end
      local at = { x = cell.x / cell.count, z = cell.z / cell.count }
      local dist = town_distance(at, raw)
      local def = local_defence(at, dist, raw)
      local exp = math.clamp(
         0.35 + math.min(0.45, dist / 160) + (if def < 70 then 0.4 else 0) + away_bonus,
         0.1,
         1.6
      )
      weak[#weak + 1] = {
         key = "peasants:" .. key,
         kind = "peasants",
         id = nil,
         x = at.x,
         z = at.z,
         owner = model.slot,
         landmass = world.landmass(at),
         distance_from_town = dist,
         defence = def,
         value = math.min(90, cell.count * 5),
         exposure = exp,
      }
   end

   table.sort(weak, function(a: WeakPoint, b: WeakPoint): boolean
      return a.value * a.exposure > b.value * b.exposure
   end)

   model.centers = centers
   model.mines = mines
   model.far_mines = far_mines
   model.ports = ports
   model.lines = lines
   model.towers = towers
   model.peasants = #raw.peasants
   model.weak_points = weak
   model.score = score
   if raw.looked > 0 or raw.counted > 0 then
      model.scouted_at = math.max(model.scouted_at, raw.looked, raw.counted)
   end

   local obs_eco = centers * 30 + mines * 22 + ports * 18 + lines * 15 + #raw.peasants * 1.5
   local own_eco = math.max(1, enemies.own_eco)
   local eco = obs_eco
   if score >= 0 and enemies.own_score > 0 then
      local score_eco = own_eco * math.clamp(score / math.max(1, enemies.own_score), 0.35, 2.5)
      if model.scouted_at == 0 then
         eco = score_eco
      else
         eco = math.max(obs_eco, 0.55 * obs_eco + 0.45 * score_eco)
      end
   elseif model.scouted_at == 0 then
      eco = own_eco * 0.9
   else
      eco = math.max(obs_eco, own_eco * 0.35)
   end
   model.eco = eco
   model.eco_ratio = own_eco / math.max(1, eco)
end

local function update_profile(model: EnemyModel, raw: intel.Enemy)
   local now = world.seconds
   local own = math.max(1, sight.own)

   -- Staging just outside the frontier during peace is not a rush.
   if world.tick < c3.rules.peace_end_tick then
      return
   end
   -- Check live threats from this opponent on own ground.
   for _, threat in sight.threats do
      if threat.owner ~= model.slot then
         continue
      end
      if threat.raid and threat.hits then
         model.raided_at = now
      elseif
         not threat.raid
         and world.minutes <= RUSH_MINUTES
         and (
            threat.strength >= RUSH_FORCE
            or (threat.strength >= RUSH_MIN_FLOOR and threat.strength >= own * 0.6)
         )
      then
         model.rushed_at = now
      end
   end
   if
      picture.intruders[model.slot]
      and picture.intruders[model.slot] >= RUSH_FORCE
      and world.minutes <= RUSH_MINUTES
   then
      model.rushed_at = now
   end

   local candidate: Profile = "even"
   local urgent = false

   local early_scouted_rush = world.minutes <= 9
      and raw.counted > 0
      and model.known >= math.max(200, own * 1.35)
      and model.lines >= 2
   if now - model.rushed_at < ALERT_SECONDS or early_scouted_rush then
      candidate = "rush"
      urgent = true
   elseif
      now - model.raided_at < ALERT_SECONDS
      or (
         model.composition.total >= 80
         and model.composition.horse_share >= 0.45
         and now - model.raided_at < ALERT_SECONDS * 1.5
      )
   then
      candidate = "raider"
      urgent = true
   else
      local scouted_boom = model.scouted_at > 0
         and world.minutes >= BOOM_MINUTE
         and (
            (model.centers >= 1 or model.mines >= 2 or model.peasants >= 15)
            and model.known <= math.max(80, own * 0.35)
            and model.lines <= 1
            and own >= 80
         )
      local counted_boom = raw.counted > 0
         and world.minutes >= BOOM_MINUTE
         and model.lines <= 1
         and model.known <= math.max(90, own * 0.35)
         and own >= 80
      local score_boom = world.minutes >= 4
         and model.score >= 0
         and enemies.own_score > 0
         and model.score >= enemies.own_score * 1.05
         and model.known <= own * 0.35
         and now - model.came_at >= 120
         and own >= 100
      local growth_boom = false
      if #model.samples >= 3 and world.minutes >= 5 and now - model.came_at >= 120 then
         local first, last = model.samples[1], model.samples[#model.samples]
         local own_gain = last.own - first.own
         local enemy_gain = math.max(0, last.enemy - first.enemy)
         if
            own_gain >= 80
            and own_gain > BOOM_GROWTH * math.max(20, enemy_gain)
            and model.army <= own * 0.85
         then
            growth_boom = true
         end
      end

      if scouted_boom or counted_boom or (raw.start and (score_boom or growth_boom)) then
         candidate = "boom"
         urgent = scouted_boom or counted_boom
      elseif
         model.towers >= 2
         or (raw.start and world.minutes >= TURTLE_MINUTE and now - model.came_at >= TURTLE_SECONDS)
      then
         candidate = "turtle"
      end
   end

   if
      candidate ~= model.profile
      and not urgent
      and now - model.profile_at < PROFILE_HOLD_SECONDS
   then
      candidate = model.profile
   end
   if candidate ~= model.profile then
      local prev = model.profile
      model.profile = candidate
      model.profile_at = now
      c3.report("enemy-profile", {
         slot = model.slot,
         from = prev,
         to = candidate,
         own = math.round(own),
         enemy = math.round(model.army),
         known = math.round(model.known),
         eco = math.round(model.eco),
      })
   end
end

function enemies.record_response(slot: number, seconds: number, origin: Point?)
   local model = enemies.by_slot[slot]
   if model == nil or seconds < 0 then
      return
   end
   if model.response_samples == 0 then
      model.response_seconds = seconds
   else
      model.response_seconds = model.response_seconds * (1 - RESPONSE_ALPHA)
         + seconds * RESPONSE_ALPHA
   end
   model.response_samples += 1
   if origin then
      local prev = model.defence_origin
      if prev == nil then
         model.defence_origin = { x = origin.x, z = origin.z }
      else
         model.defence_origin = {
            x = prev.x * (1 - RESPONSE_ALPHA) + origin.x * RESPONSE_ALPHA,
            z = prev.z * (1 - RESPONSE_ALPHA) + origin.z * RESPONSE_ALPHA,
         }
      end
   end
end

function enemies.think()
   local now = world.seconds
   enemies.own_eco = compute_own_eco()

   -- Which groups stand on the bot's half, weighed once for every enemy.
   local on_home_half: { [sight.Group]: boolean } = {}
   for _, group in sight.groups do
      on_home_half[group] = intel.home_half(group)
   end
   -- Ensure every known enemy in intel has a model.
   for _, raw in intel.enemies do
      local model = enemies.by_slot[raw.slot]
      if model == nil then
         model = make_model(raw)
         enemies.by_slot[raw.slot] = model
         enemies.list[#enemies.list + 1] = model
      end
      model.alive = raw.alive
      model.start = raw.start
      model.army = raw.estimate
      model.known = raw.known
      update_army_position(model, raw, on_home_half)
   end

   local full_scan = scan_scores == nil and now - scanned_at >= SCAN_SECONDS
   local take_sample = now - sampled_at >= SAMPLE_SECONDS
   if full_scan then
      scanned_at = now
      local read = read_scores()
      scan_scores, scan_cursor = read, 1
      enemies.own_score = read[c3.seat.slot] or -1
   end
   if take_sample then
      sampled_at = now
   end

   local primary: EnemyModel?, best_priority = nil, -math.huge
   local scanned = 0
   for index, raw in intel.enemies do
      local model = enemies.by_slot[raw.slot]
      if model == nil then
         continue
      end
      if scan_scores ~= nil and index == scan_cursor and scanned < SCANS_PER_THINK then
         update_composition(model)
         update_economy_and_weak_points(model, raw, scan_scores[model.slot] or -1)
         scan_cursor += 1
         scanned += 1
      end
      if take_sample and model.alive then
         table.insert(model.samples, {
            t = now,
            own = sight.own,
            enemy = model.army,
            own_eco = enemies.own_eco,
            enemy_eco = model.eco,
         })
         if #model.samples > MAX_SAMPLES then
            table.remove(model.samples, 1)
         end
      end
      if model.alive then
         update_profile(model, raw)
         local dist = if model.start then world.distance(world.home, model.start) else 300
         local threat_bonus = if model.profile == "rush" or model.profile == "raider"
            then 400
            else 0
         local priority = threat_bonus + model.army * 0.25 - dist
         -- The enemy faced now keeps the lead until another is clearly
         -- ahead: two at about one distance swapped with every estimate.
         if model == enemies.primary then
            priority += PRIMARY_LEAD
         end
         if priority > best_priority then
            primary, best_priority = model, priority
         end
      end
   end
   enemies.primary = primary
   if scan_cursor > #intel.enemies then
      scan_scores = nil
   end
end

function enemies.save(): Saved
   local list: { SavedEnemy } = {}
   -- Models are created when the roster is observed. A save can arrive
   -- earlier, including on a turn that the difficulty skips.
   for slot, saved in pending_load do
      if not enemies.by_slot[slot] then
         table.insert(list, saved)
      end
   end
   for _, model in enemies.list do
      list[#list + 1] = {
         slot = model.slot,
         profile = model.profile :: string,
         profile_at = model.profile_at,
         response_seconds = model.response_seconds,
         response_samples = model.response_samples,
         defence_origin = model.defence_origin,
         rushed_at = model.rushed_at,
         raided_at = model.raided_at,
         came_at = model.came_at,
         scouted_at = model.scouted_at,
         samples = model.samples,
      }
   end
   return { enemies = list }
end

function enemies.load(saved: Saved)
   scan_scores, scan_cursor, scanned_at = nil, 1, -math.huge
   table.clear(pending_load)
   for _, one in saved.enemies do
      pending_load[one.slot] = one
   end
end

return enemies
