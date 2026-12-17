--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The enemy as the team knows it, one picture an enemy: its soldiers in
-- sight or remembered, its town centres, peasants and buildings, and an
-- estimate of its army. Before the first count it projects what Hetman
-- has raised, using the recruiting it has evidence for at a scouted town.
-- After a soldier reaches the enemy's start it has
-- what was counted plus what it could have raised since, less the losses
-- seen since that count, or the soldiers known now when those are more.
local Enums = require "@lib/enums"
local Usage = Enums.ObjectUsage
local world = require "@pkg/world"
type Point = world.Point
type Entity = world.Entity

export type Enemy = {
   slot: number,
   start: Point?,
   -- The force and the heads of its soldiers the team knows.
   known: number,
   heads: number,
   -- Its army as estimated, and the force it is taken to raise a second:
   -- what two counts of it apart show, the bot's own rate by the lines
   -- seen until there are two.
   estimate: number,
   rate: number,
   measured: number?,
   sampled: number,
   sample: number,
   -- Known surviving and lost force together at the last count.
   raised_at_count: number,
   snapped: number,
   -- When one of its buildings was last in sight, and when a soldier of
   -- the bot's last stood by its start, in game seconds.
   looked: number,
   counted: number,
   centers: { Entity },
   peasants: { Entity },
   buildings: { Entity },
   -- The buildings that train soldiers.
   lines: number,
   -- The army stood at its start and found nothing there.
   cleared: boolean,
   -- Whether anything of it is left to find.
   alive: boolean,
}

export type Saved = { raised: number, hired: number }

local intel = {
   enemies = {} :: { Enemy },
   by_slot = {} :: { [number]: Enemy },
   -- Whether an armed enemy tower was ever seen.
   towers_seen = false,
   -- The force of every soldier the bot has raised.
   raised = 0,
}

-- What a tower counts for beside soldiers.
local TOWER_FORCE = 50
-- A unit's strength by its kind, a barracks' foot being 10: measured on
-- games of Hetman against itself, from the kills a kind made for each unit
-- raised and for each one lost. The engine's
-- own unit value is no measure of a fight: it counts a reiter as five
-- pikemen and a hired foot as a fifth of one, and an army weighed by it
-- attacks at odds it does not have.
local STRENGTH = {
   foot = 10,
   hired_foot = 6,
   shot = 13,
   horse_shot = 21,
   heavy_horse = 8,
   fast_horse = 6,
   gun = 10,
}
-- The reach from which a unit is a shot.
local SHOT_REACH = 8
-- The roles of the buildings that train soldiers.
local LINES =
   { [world.ROLE.barracks] = true, [world.ROLE.stable] = true, [world.ROLE.diplomacy] = true }
-- The least seconds the own raising rate is taken over, and how near an
-- enemy's start a soldier counts its army.
local RATE_SECONDS = 60
local COUNT_RADIUS = 15
-- The least seconds between two counts that measure an enemy's rate, and
-- the most seconds a count is taken to have grown for. A count that is
-- never renewed would otherwise grow without end at the rate guessed for
-- it, and an army that weighs itself against that waits at its base with
-- several times what the enemy has.
local SAMPLE_SECONDS = 45
local GROWTH_SECONDS = 240

-- Every soldier the bot raised by id, with when it was last read.
local counted: { [number]: number } = {}
local counted_swept = 0
local COUNTED_FORGET = 1800
local restored = false
local hired = 0

-- A cell's members and, by the same index, their forces: an own soldier
-- is placed as it is, with no record of its own.
type Cell = {
   members: { Point },
   forces: { number },
   total: number,
   visible: boolean,
   coal: number,
   iron: number,
}
type Grid = { [number]: { [number]: Cell } }
local CELL_SIZE = 24
local own_ground: Grid = {}
local enemy_visible: { [number]: { [number]: boolean } } = {}
local strength_weights = buffer.create((#c3.data.definitions + 1) * 8)
local mobile_weights = buffer.create(buffer.len(strength_weights))
local weighted: { [number]: boolean } = {}

local function mark_visible(point: Point, visible: boolean)
   if not visible then
      return
   end
   local x, z = math.floor(point.x / CELL_SIZE), math.floor(point.z / CELL_SIZE)
   local column = enemy_visible[x]
   if column == nil then
      column = {}
      enemy_visible[x] = column
   end
   column[z] = true
end

local function place(grid: Grid, unit: Point, force: number, fact: world.Fact?, visible: boolean?)
   local x, z = math.floor(unit.x / CELL_SIZE), math.floor(unit.z / CELL_SIZE)
   local column = grid[x]
   if not column then
      column = {}
      grid[x] = column
   end
   local cell = column[z]
   if not cell then
      cell = { members = {}, forces = {}, total = 0, visible = false, coal = 0, iron = 0 }
      column[z] = cell
   end
   local members = cell.members
   members[#members + 1] = unit
   cell.forces[#members] = force
   cell.total += force
   if fact then
      cell.coal += fact.shot_coal
      cell.iron += fact.shot_iron
   end
   if visible then
      cell.visible = true
   end
end

-- Only the firing lines within one grid cell of a visible enemy need an immediate delivery.
function intel.front_ammunition(): (number, number)
   local coal, iron = 0, 0
   for x, column in own_ground do
      for z, cell in column do
         if cell.coal == 0 and cell.iron == 0 then
            continue
         end
         local contact = false
         for nx = x - 1, x + 1 do
            local near = enemy_visible[nx]
            if not near then
               continue
            end
            for nz = z - 1, z + 1 do
               if near[nz] then
                  contact = true
                  break
               end
            end
            if contact then
               break
            end
         end
         if contact then
            coal += cell.coal
            iron += cell.iron
         end
      end
   end
   return coal, iron
end

local function strength(grid: Grid, point: Point, radius: number): number
   local total = 0
   local squared = radius * radius
   local bottom = math.floor((point.z - radius) / CELL_SIZE)
   local top = math.floor((point.z + radius) / CELL_SIZE)
   for x = math.floor((point.x - radius) / CELL_SIZE), math.floor((point.x + radius) / CELL_SIZE) do
      local column = grid[x]
      if not column then
         continue
      end
      local dx = math.abs(point.x - (x + 0.5) * CELL_SIZE) + CELL_SIZE * 0.5
      for z = bottom, top do
         local cell = column[z]
         if not cell then
            continue
         end
         local dz = math.abs(point.z - (z + 0.5) * CELL_SIZE) + CELL_SIZE * 0.5
         if dx * dx + dz * dz <= squared then
            total += cell.total
         else
            local forces = cell.forces
            for index, unit in cell.members do
               local ux, uz = unit.x - point.x, unit.z - point.z
               if ux * ux + uz * uz <= squared then
                  total += forces[index]
               end
            end
         end
      end
   end
   return total
end

-- The distance advantage of the home town over the nearest hostile start.
function intel.home_half(point: Point): (boolean, number)
   local nearest = math.huge
   for _, start in world.enemy_starts do
      nearest = math.min(nearest, world.distance(point, start))
   end
   if nearest == math.huge then
      nearest = 150
   end
   local margin = nearest - world.distance(point, world.home)
   return margin > 0, margin
end

-- The scout searches unseen land opposite the town.
function intel.unexplored(): Point?
   local map = c3.map
   local explored = c3.query.layer "explored"
   local best: Point?, least = nil, math.huge
   local across = {
      x = 2 * map.origin.x + map.columns * map.cell_size - world.home.x,
      z = 2 * map.origin.z + map.rows * map.cell_size - world.home.z,
   }
   local stride = math.max(1, math.ceil(math.max(map.rows, map.columns) / 24))
   for row = stride // 2, map.rows - 1, stride do
      for column = stride // 2, map.columns - 1, stride do
         local index = row * map.columns + column
         if buffer.readu8(explored, index) ~= 0 or buffer.readu8(map.cells, index) ~= 0 then
            continue
         end
         local point = {
            x = map.origin.x + (column + 0.5) * map.cell_size,
            z = map.origin.z + (row + 0.5) * map.cell_size,
         }
         local far = world.distance(across, point)
         if far < least and world.home_route(point) then
            best, least = point, far
         end
      end
   end
   return best
end

function intel.force_of(fact: world.Fact?): number
   if fact == nil or not fact.armed or fact.building or fact.usage == Usage.Peasant then
      return 0
   end
   if fact.artillery then
      return STRENGTH.gun
   end
   local horse = fact.mounted
   if fact.attack_range >= SHOT_REACH then
      return if horse then STRENGTH.horse_shot else STRENGTH.shot
   end
   if fact.usage == Usage.FastHorse then
      return STRENGTH.fast_horse
   end
   if horse then
      return STRENGTH.heavy_horse
   end
   return if fact.mercenary then STRENGTH.hired_foot else STRENGTH.foot
end

-- A definition's force once its facts are known: a list of every own
-- soldier is weighed several times a think, and each weighing costs a
-- table read a soldier this way.
local forces: { [string]: number } = {}
local function learned_force(definition: string): number
   local fact = world.fact_of(definition)
   local force = intel.force_of(fact)
   if fact then
      forces[definition] = force
   end
   return force
end

function intel.force(entity: Entity): number
   return forces[entity.definition] or learned_force(entity.definition)
end

-- The force of every soldier, kept for the think's list of them.
local weighed_soldiers: { Entity }?, soldiers_force = nil, 0

function intel.own(list: { Entity }): number
   if list == weighed_soldiers then
      return soldiers_force
   end
   local force = 0
   for _, entity in list do
      force += forces[entity.definition] or learned_force(entity.definition)
   end
   if list == world.soldiers then
      weighed_soldiers, soldiers_force = list, force
   end
   return force
end

-- Whether an own soldier or gun stands within the counting radius of a
-- point, read from the cells of own ground round it.
local function standing_by(point: Point): boolean
   local squared = COUNT_RADIUS * COUNT_RADIUS
   for x = math.floor((point.x - COUNT_RADIUS) / CELL_SIZE), math.floor((point.x + COUNT_RADIUS) / CELL_SIZE) do
      local column = own_ground[x]
      if not column then
         continue
      end
      for z = math.floor((point.z - COUNT_RADIUS) / CELL_SIZE), math.floor((point.z + COUNT_RADIUS) / CELL_SIZE) do
         local cell = column[z]
         if not cell then
            continue
         end
         for index, unit in cell.members do
            local dx, dz = unit.x - point.x, unit.z - point.z
            -- A soldier counts, as the count has always taken it; a gun or a
            -- tower does not.
            local fact = world.facts[(unit :: any).definition] or nil
            if
               fact
               and not fact.artillery
               and not fact.building
               and dx * dx + dz * dz <= squared
            then
               return true
            end
         end
      end
   end
   return false
end

function intel.update()
   for _, slot in world.opponents do
      if intel.by_slot[slot] then
         continue
      end
      local enemy: Enemy = {
         slot = slot,
         start = nil,
         known = 0,
         heads = 0,
         estimate = 0,
         rate = 0,
         measured = nil,
         sampled = 0,
         sample = 0,
         raised_at_count = 0,
         snapped = 0,
         looked = 0,
         counted = 0,
         centers = {},
         peasants = {},
         buildings = {},
         lines = 0,
         cleared = false,
         alive = true,
      }
      table.insert(intel.enemies, enemy)
      intel.by_slot[enemy.slot] = enemy
   end
   for index, slot in world.enemy_slots do
      local enemy = intel.by_slot[slot]
      if enemy then
         enemy.start = world.enemy_starts[index]
      end
   end
   table.clear(own_ground)
   table.clear(enemy_visible)
   -- An own soldier's facts are known: world.observe keeps no unit without.
   local facts = world.facts
   for _, soldier in world.soldiers do
      local fact = facts[soldier.definition] or nil
      local force = forces[soldier.definition] or learned_force(soldier.definition)
      place(own_ground, soldier, force, fact)
      if not counted[soldier.id] then
         counted[soldier.id] = world.seconds
         if not restored then
            intel.raised += force
            if fact and fact.mercenary then
               hired += force
            end
         end
      end
   end
   restored = false
   -- A soldier counted once is never counted again: one that is gone from
   -- a read for a while and comes back must not raise the estimate of every
   -- enemy measured by what the bot raised. Only those gone for long are
   -- forgotten.
   if world.seconds - counted_swept >= 60 then
      counted_swept = world.seconds
      for id, seen in counted do
         if world.by_id[id] then
            counted[id] = world.seconds
         elseif world.seconds - seen > COUNTED_FORGET then
            counted[id] = nil
         end
      end
   end
   for _, gun in world.guns do
      local fact = world.fact(gun)
      place(own_ground, gun, intel.force_of(fact), fact)
   end
   local own_towers: { Entity } = world.buildings[world.ROLE.tower] or {}
   for _, tower in own_towers do
      local fact = world.fact(tower)
      if fact and fact.armed then
         place(own_ground, tower, TOWER_FORCE, fact)
      end
   end

   for _, enemy in intel.enemies do
      enemy.known, enemy.heads, enemy.lines = 0, 0, 0
      enemy.centers, enemy.peasants, enemy.buildings = {}, {}, {}
   end
   for _, entity in world.hostile do
      local fact = facts[entity.definition] or nil
      if fact and not weighted[fact.index] then
         local force = if fact.building
            then (if fact.usage == Usage.Tower and fact.armed then TOWER_FORCE else 0)
            elseif fact.medium == Enums.ObjectMedium.Land then intel.force_of(fact)
            else 0
         buffer.writef64(strength_weights, fact.index * 8, force)
         buffer.writef64(mobile_weights, fact.index * 8, if fact.building then 0 else force)
         weighted[fact.index] = true
      end
      local enemy = intel.by_slot[entity.owner]
      if fact and fact.building then
         if fact.usage == Usage.Tower and fact.armed then
            intel.towers_seen = true
            mark_visible(entity, entity.visible)
         end
         if enemy then
            table.insert(enemy.buildings, entity)
            if fact.usage == Usage.Center then
               table.insert(enemy.centers, entity)
            end
            if LINES[fact.ai_role] then
               enemy.lines += 1
            end
            if entity.visible then
               enemy.looked = world.seconds
            end
         end
      elseif fact and fact.usage == Usage.Peasant then
         if enemy then
            table.insert(enemy.peasants, entity)
         end
      elseif fact and fact.medium == Enums.ObjectMedium.Land then
         local force = forces[entity.definition] or learned_force(entity.definition)
         if force > 0 then
            mark_visible(entity, entity.visible)
            if enemy then
               enemy.known += force
               enemy.heads += 1
            end
         end
      end
   end

   -- What the bot raises a second, and the lines it raises that with.
   local rate = intel.raised / math.max(RATE_SECONDS, world.seconds)
   local revealed = world.revealed
   local own_lines = 0
   for role in LINES do
      own_lines += world.built(role)
   end
   for _, enemy in intel.enemies do
      -- An enemy is out when its seat is: what Hetman has seen of it does
      -- not say, since a second town or a peasant in a mine keeps it in.
      enemy.alive = world.playing[enemy.slot] ~= false
      if revealed or (enemy.start and standing_by(enemy.start)) then
         enemy.counted = world.seconds
      end
      -- Once its town was seen, it raises by the lines seen there; a look
      -- may have missed a line, so a town with any raises half of what the
      -- bot does at the least.
      local share = if enemy.looked == 0
         then 1
         elseif enemy.lines == 0 then 0
         else math.clamp(enemy.lines / math.max(1, own_lines), 0.5, 1.5)
      local fallen = 0
      local include_hires = enemy.counted > 0 or enemy.lines == 0 or #enemy.centers == 0
      local census = c3.seen.census(enemy.slot)
      for index = 1, census.count do
         local lost = census:lost(index)
         if lost > 0 or not include_hires then
            local fact = world.fact_of(world.name(census:definition(index)))
            if lost > 0 then
               fallen += lost * intel.force_of(fact)
            end
            if fact and (fact.mercenary or fact.ai_role == world.ROLE.diplomacy) then
               include_hires = true
            end
         end
      end
      -- Two counts apart measure what it raises: what it has and has lost
      -- now over what it had and had lost then.
      if enemy.counted > enemy.sampled + SAMPLE_SECONDS then
         if enemy.sampled > 0 then
            enemy.measured =
               math.max(0, (enemy.known + fallen - enemy.sample) / (enemy.counted - enemy.sampled))
         end
         enemy.sampled, enemy.sample = enemy.counted, enemy.known + fallen
      end
      local measured = enemy.measured
      enemy.rate = if measured then math.min(measured, rate * 1.5) else rate * share
      if not enemy.alive then
         enemy.estimate, enemy.rate = 0, 0
      elseif revealed then
         enemy.estimate = enemy.known
      elseif enemy.counted > 0 then
         -- What it had at the count and has raised since, or what is known
         -- of it now, whichever is more: what is known now already holds
         -- what it raised since, so the two are not added.
         if enemy.counted > enemy.snapped then
            enemy.snapped, enemy.raised_at_count = enemy.counted, enemy.known + fallen
         end
         local growth = enemy.rate * math.min(GROWTH_SECONDS, world.seconds - enemy.counted)
         enemy.estimate = math.max(enemy.known, enemy.raised_at_count + growth - fallen)
      else
         -- When the town and its recruiting buildings have been scouted,
         -- charge it for hiring only after a diplomatic centre or a mercenary was seen.
         local raised = if include_hires then intel.raised else intel.raised - hired
         enemy.estimate = math.max(enemy.known, raised - fallen)
      end
   end
end

-- The known enemy force within a radius of a point, towers included.
function intel.near(point: Point, radius: number): number
   local force = c3.seen.weighted_sum(
      { hostile = true, at = vector.create(point.x, 0, point.z), radius = radius },
      strength_weights
   )
   return force
end

function intel.forces(point: Point, radius: number): (number, number)
   return strength(own_ground, point, radius), intel.near(point, radius)
end

-- The enemy soldiers in sight round a point: their force within
-- a near radius, and their force and middle within a far one.
function intel.groups(point: Point, near: number, far: number): (number, number, Point?)
   local filter =
      { hostile = true, visible = true, at = vector.create(point.x, 0, point.z), radius = far }
   local force, center = c3.seen.weighted_sum(filter, mobile_weights)
   if center == nil then
      return 0, 0, nil
   end
   filter.radius = math.min(near, far)
   local near_force = if near >= far then force else c3.seen.weighted_sum(filter, mobile_weights)
   return near_force, force, { x = center.x, z = center.z }
end

function intel.save(): Saved
   return { raised = intel.raised, hired = hired }
end

function intel.load(state: Saved)
   intel.raised, hired, restored = state.raised, state.hired, true
end

return intel
