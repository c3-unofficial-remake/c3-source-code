--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- What the forces act on, from what the team saw (war/intel and war/picture
-- hold the rest): the enemy's groups, remembered past the server's own
-- window with a confidence that halves with age; the targets worth a
-- force's march, each with the enemy force known round it; and the threats
-- on own ground.
local Enums = require "@lib/enums"
local vec = require "@lib/vec"
local world = require "@pkg/world"
type Point = world.Point
type Entity = world.Entity
local intel = require "@pkg/war/intel"
local picture = require "@pkg/war/picture"

export type Group = {
   id: number,
   x: number,
   z: number,
   vx: number,
   vz: number,
   foot: number,
   horse: number,
   guns: number,
   strength: number,
   owner: number,
   landmass: number,
   seen: number,
   confidence: number,
   visible: boolean,
}
export type TargetKind = "center" | "port" | "mine" | "peasants" | "lines" | "building" | "group"
export type Target = {
   key: string,
   kind: TargetKind,
   x: number,
   z: number,
   value: number,
   -- The enemy force known round it, and what of the enemy's unseen army
   -- may stand there.
   defence: number,
   owner: number,
   landmass: number,
   -- A building's id, to bring it down.
   id: number?,
}
export type Threat = {
   x: number,
   z: number,
   strength: number,
   horse: number,
   owner: number,
   -- Whether peasants or a town centre are within its reach.
   hits: boolean,
   -- Whether it is small and fast: riders after the peasants.
   raid: boolean,
}

local sight = {
   groups = {} :: { Group },
   targets = {} :: { Target },
   threats = {} :: { Threat },
   -- The own force in the field and the enemies' estimated together.
   own = 0,
   enemy = 0,
   unlocated = 0,
}

-- A group's strength by its arms, as war/intel weighs a unit of each.
local FOOT, HORSE, GUN = 10, 8, 10
-- Seconds in which a remembered group's confidence halves, and the
-- confidence under which it is forgotten.
local HALF_LIFE = 90
local FORGOTTEN = 0.1
-- How near a target the enemy force round it is counted, how near an
-- enemy's start its unseen army is taken to stand, and the cell peasants
-- are grouped by.
local DEFENCE_RADIUS = 50
local GROUP_RADIUS = 90
local TOWN_RADIUS = 45
local PEASANT_CELL = 24
-- What a target is worth, by its kind; peasants are worth so much a head.
local VALUE = { center = 100, port = 70, mine = 45, lines = 35, building = 8, peasant = 4 }
-- A threat whose horse is this share of it, and whose force is under this,
-- is a raid.
local RAID_HORSE = 0.5
local RAID_FORCE = 400
-- How far beyond own ground an approaching group is a threat.
local APPROACH = 90

local remembered: { [number]: Group } = {}

local function update_groups()
   local now = world.seconds
   local tps = c3.turn().ticks_per_second
   local rows = c3.seen.armies {
      relation = Enums.BotRelation.Hostile :: any,
      medium = Enums.ObjectMedium.Land :: any,
   }
   local fresh: { [number]: boolean } = {}
   for index = 1, rows.count do
      local id = rows:id(index)
      local at = rows:position(index)
      local velocity = rows:velocity(index)
      local foot, horse, guns = rows:foot(index), rows:horse(index), rows:artillery(index)
      local seen = rows:seen_tick(index) / tps
      local group = remembered[id]
      if group == nil then
         group = {
            id = id,
            x = at.x,
            z = at.z,
            vx = velocity.x,
            vz = velocity.z,
            foot = foot,
            horse = horse,
            guns = guns,
            strength = 0,
            owner = rows:owner(index),
            landmass = rows:landmass(index),
            seen = seen,
            confidence = 1,
            visible = false,
         }
         remembered[id] = group
      end
      group.x, group.z, group.vx, group.vz = at.x, at.z, velocity.x, velocity.z
      group.foot, group.horse, group.guns = foot, horse, guns
      group.strength = foot * FOOT + horse * HORSE + guns * GUN
      group.owner, group.landmass, group.seen = rows:owner(index), rows:landmass(index), seen
      group.visible = rows:in_sight(index) > 0
      fresh[id] = true
   end
   local groups: { Group } = {}
   for id, group in remembered do
      group.confidence = 0.5 ^ (math.max(0, now - group.seen) / HALF_LIFE)
      if not fresh[id] then
         group.visible = false
      end
      if group.confidence < FORGOTTEN then
         remembered[id] = nil
      else
         groups[#groups + 1] = group
      end
   end
   table.sort(groups, function(a: Group, b: Group): boolean
      return a.strength * a.confidence > b.strength * b.confidence
   end)
   sight.groups = groups
end

-- The enemy force round a point: what is known there, and near an enemy's
-- start the part of its army the team has not seen anywhere.
function sight.defence(point: Point, owner: number?): number
   local defence = intel.near(point, DEFENCE_RADIUS)
   for _, enemy in intel.enemies do
      if owner and enemy.slot ~= owner then
         continue
      end
      if enemy.alive and enemy.start and world.distance(point, enemy.start) <= TOWN_RADIUS then
         defence += math.max(0, enemy.estimate - enemy.known)
      end
   end
   return defence
end

-- A target's defence is weighed when a module first reads it: of the
-- thousand targets a map seen whole holds, a think reads a few.
local LAZY = {
   __index = function(target: any, key: string): any
      if key ~= "defence" then
         return nil
      end
      local defence = sight.defence(target, target.owner)
      -- What may join a group in the field is everything known round it.
      if target.kind == "group" then
         defence = math.max(defence, intel.near(target, GROUP_RADIUS))
      end
      rawset(target, "defence", defence)
      return defence
   end,
}

local function add(
   targets: { Target },
   key: string,
   kind: TargetKind,
   at: Point,
   value: number,
   owner: number,
   id: number?
)
   targets[#targets + 1] = setmetatable({
      key = key,
      kind = kind,
      x = at.x,
      z = at.z,
      value = value,
      owner = owner,
      landmass = world.landmass(at),
      id = id,
   }, LAZY) :: any
end

local function update_targets()
   local targets: { Target } = {}
   local ROLE = world.ROLE
   local cells: { [number]: { x: number, z: number, count: number, owner: number } } = {}
   local facts = world.facts
   for _, other in world.hostile do
      local fact = facts[other.definition] or nil
      if fact == nil then
         continue
      end
      if fact.building then
         local role = fact.ai_role
         local kind: TargetKind, value = "building", VALUE.building
         if fact.usage == Enums.ObjectUsage.Center then
            kind, value = "center", VALUE.center
         elseif role == ROLE.port then
            kind, value = "port", VALUE.port
         elseif fact.usage == Enums.ObjectUsage.Mine then
            kind, value = "mine", VALUE.mine
         elseif
            role == ROLE.barracks
            or role == ROLE.stable
            or role == ROLE.diplomacy
            or role == ROLE.depot
         then
            kind, value = "lines", VALUE.lines
         end
         if kind ~= "building" then
            add(targets, kind .. ":" .. other.id, kind, other, value, other.owner, other.id)
         end
      elseif fact.usage == Enums.ObjectUsage.Peasant then
         local key = (math.floor(other.x / PEASANT_CELL) + 4096) * 8192
            + math.floor(other.z / PEASANT_CELL)
            + 4096
         local cell = cells[key]
         if cell == nil then
            cell = { x = 0, z = 0, count = 0, owner = other.owner }
            cells[key] = cell
         end
         cell.x += other.x
         cell.z += other.z
         cell.count += 1
      end
   end
   for key, cell in cells do
      local at = { x = cell.x / cell.count, z = cell.z / cell.count }
      add(targets, "peasants:" .. key, "peasants", at, cell.count * VALUE.peasant, cell.owner)
   end
   for _, group in sight.groups do
      if group.confidence >= 0.5 then
         add(targets, "group:" .. group.id, "group", group, group.strength / 4, group.owner)
      end
   end
   sight.targets = targets
end

local function update_threats()
   local threats: { Threat } = {}
   for _, group in picture.groups do
      local raid = group.horse >= group.force * RAID_HORSE and group.force <= RAID_FORCE
      threats[#threats + 1] = {
         x = group.x,
         z = group.z,
         strength = group.force,
         horse = group.horse,
         owner = group.owner,
         hits = picture.threatens_town(group),
         raid = raid,
      }
   end
   -- A group closing on own ground over land is a threat before it enters.
   local home = world.home
   local land = world.landmass(home)
   for _, group in sight.groups do
      if not group.visible or group.landmass ~= land then
         continue
      end
      local far = world.distance(group, home)
      if far > APPROACH + 60 or picture.home(group) then
         continue
      end
      local closing = (home.x - group.x) * group.vx + (home.z - group.z) * group.vz > 0
      if closing then
         threats[#threats + 1] = {
            x = group.x,
            z = group.z,
            strength = group.strength,
            horse = group.horse * HORSE,
            owner = group.owner,
            hits = false,
            raid = group.horse * HORSE >= group.strength * RAID_HORSE
               and group.strength <= RAID_FORCE,
         }
      end
   end
   table.sort(threats, function(a: Threat, b: Threat): boolean
      if a.hits ~= b.hits then
         return a.hits
      end
      return a.strength > b.strength
   end)
   sight.threats = threats
end

function sight.think()
   update_groups()
   update_targets()
   update_threats()
   sight.own = intel.own(world.soldiers)
   for _, gun in world.guns do
      sight.own += intel.force(gun)
   end
   -- The enemy one seat faces: the strongest enemy, or the enemies' share
   -- of each of the seat's team over each hostile team, whichever is more.
   -- Against everyone's sum a seat among many never sees the odds to
   -- leave home.
   local total, strongest = 0, 0
   sight.unlocated = 0
   for _, one in intel.enemies do
      if one.alive then
         local estimate = one.estimate
         if one.start == nil and not world.revealed then
            -- A missing town says nothing about the size of its army.
            -- Leave room for pressure but require evidence for a rout.
            sight.unlocated += 1
            estimate = math.max(estimate, sight.own * 0.8, FOOT)
         end
         total += estimate
         strongest = math.max(strongest, estimate)
      end
   end
   sight.enemy =
      math.max(strongest, total / (math.max(1, world.hostile_teams) * (1 + world.ally_count)))
end

-- The allied armies' strength the team sees within a radius of a point,
-- weighed as the enemy's groups are.
function sight.allied(point: Point, radius: number): number
   local rows = c3.seen.armies {
      relation = Enums.BotRelation.Ally :: any,
      medium = Enums.ObjectMedium.Land :: any,
      at = vec.xz(point.x, point.z),
      radius = radius,
   }
   local total = 0
   for index = 1, rows.count do
      total += rows:foot(index) * FOOT + rows:horse(index) * HORSE + rows:artillery(index) * GUN
   end
   return total
end

function sight.draw()
   for _, group in sight.groups do
      c3.draw {
         at = vec.xz(group.x, group.z),
         radius = 4 + math.sqrt(group.strength),
         color = if group.visible then 0xff3030 else 0x904040,
      }
   end
end

return sight
