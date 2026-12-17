--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- The bot's picture of the match, read once a think from the server's
-- perception index: its own units and buildings by role, the enemy objects
-- its team knows, the resource patches and deposits near home, the map and
-- the clock. Every other module reads the match here.
local Enums = require "@lib/enums"
local vec = require "@lib/vec"
local grid = require "@pkg/grid"
local layout = require "@pkg/layout"
local Resource = Enums.ResourceKind

-- A point as the modules carry it: the server's points are vectors, read
-- into these where a row comes in and made from them where a command or a
-- filter goes out.
export type Point = { x: number, z: number }

-- An object as the modules use it: an own one from c3.own.objects, another
-- from c3.seen.objects, a resource patch or a deposit.
export type Entity = {
   id: number,
   x: number,
   z: number,
   definition: string,
   owner: number,
   own: boolean,
   hostile: boolean,
   visible: boolean,
   -- Its order, when it has one.
   order: { kind: C3UnitOrderKind, target_id: number }?,
   -- The resource it gathers, or nil.
   gathered: C3ResourceKind?,
   extracting: boolean?,
   squad_id: number,
   can_receive_orders: boolean,
   inside: number?,
   -- An own object's: the tick its row last changed, and a building's
   -- progress, as the row has it.
   changed: number,
   progress: number,
   -- A mine's room.
   mine: { occupants: number, capacity: number }?,
   -- A patch's or a deposit's kind; a patch also has its gatherers and the
   -- resource objects in it.
   resource: C3ResourceKind?,
   gatherers: number,
   objects: number,
}

-- A squad shape an officer forms: the number a squad command names it by,
-- the group of shapes it is in and its troops.
export type Formation = { id: number, group: number, units: number }
-- What an officer forms: his drummer, whether a squad needs one, the
-- troops and the shapes.
export type Recruitment = {
   drummer: string?,
   needs_drummer: boolean,
   troops: { string },
   formations: { Formation },
}
-- What the modules need of a definition, from the gameplay c3.data.
export type Fact = {
   definition: string,
   index: number,
   ai_role: number,
   ai_force: number,
   usage: C3ObjectUsage,
   medium: C3ObjectMedium,
   building: boolean,
   armed: boolean,
   artillery: boolean,
   mercenary: boolean,
   -- Its walking speed, in world units a second, and whether it rides.
   speed: number,
   mounted: boolean,
   -- The match's capture rule lets it be taken.
   capturable: boolean,
   -- Its longest weapon's reach.
   attack_range: number,
   sight_radius: number,
   shot_coal: number,
   shot_iron: number,
   build_seconds: number,
   base_costs: { Cost },
   upkeep: { Cost },
   -- The percent the price of the next one of it is of the last one's, and
   -- the population a building of it houses.
   growth: number,
   housing: number,
   mine_resource: C3ResourceKind?,
}

local world = {
   -- The original AI's role ids (ai_role of a nation's member).
   ROLE = {
      peasant = 1,
      center = 3,
      mill = 4,
      barracks = 5,
      barracks18 = 6,
      store = 7,
      academy = 8,
      stable = 9,
      diplomacy = 10,
      depot = 11,
      market = 12,
      tower = 13,
      smith = 14,
      port = 16,
      house = 17,
      officer = 21,
      gold_mine = 18,
      iron_mine = 19,
      coal_mine = 20,
      pikeman = 23,
      musketeer = 25,
      musketeer18 = 29,
      cannon = 30,
      mortar = 32,
      mercenary = 52,
      pikeman18 = 54,
   },
   -- A definition's facts once asked for; false when it has none.
   facts = {} :: { [string]: Fact | false },
   -- The own country's definition of a role.
   of_role = {} :: { [number]: string },
   -- Every own object, and the peasants, land soldiers and guns that take
   -- orders.
   own = {} :: { Entity },
   -- Every own object of this think by its id.
   by_id = {} :: { [number]: Entity },
   peasants = {} :: { Entity },
   miners = 0,
   soldiers = {} :: { Entity },
   guns = {} :: { Entity },
   -- Finished buildings and building sites, by role.
   buildings = {} :: { [number]: { Entity } },
   sites = {} :: { [number]: { Entity } },
   -- Known enemy objects, in sight or as last seen.
   hostile = {} :: { Entity },
   -- The hostile buildings among them, and the hostile land units in
   -- sight by cell (grid.luau).
   strongholds = {} :: { Entity },
   troops = grid.new(32) :: grid.Grid<Entity>,
   -- Since when the population has had no room to grow (economy/lines.luau),
   -- in game seconds; nil while it has.
   full_since = nil :: number?,
   -- Resource patches near home that a peasant may work (world.safe), by kind, and the own stocks.
   resources = {} :: { [C3ResourceKind]: { Entity } },
   stock = {} :: { [C3ResourceKind]: number },
   -- What happened since the last think (EventRows).
   events = nil :: EventRows?,
   -- Each enemy's public start, or its first sighted town centre on a map
   -- without an assigned start.
   enemy_starts = {} :: { Point },
   opponents = {} :: { number },
   enemy_slots = {} :: { number },
   -- Counts each start found or moved, so what is weighed against the
   -- starts is kept until they change.
   starts_moved = 0,
   hidden_starts = false,
   -- Whether each seat still plays, by its slot, as the starts say this
   -- think.
   playing = {} :: { [number]: boolean },
   -- The allies still playing, with their starts, and the hostile teams
   -- still playing, this think.
   allies = {} :: { [number]: Point },
   ally_count = 0,
   hostile_teams = 0,
   -- The orders in the own hosts this think, by the host's id: the product
   -- of its endless order, and the items of its counted ones by product.
   endless = {} :: { [number]: string },
   ordered = {} :: { [number]: { [string]: number } },
   -- c3.own.economy() of this think.
   economy = {} :: { [string]: any },
   revealed = false,
   country = nil :: string?,
   home = { x = 0, z = 0 } :: Point,
   tick = 0,
   seconds = 0,
   minutes = 0,
   turn_seconds = 0,
}

local ROLE = world.ROLE
local own_start: Point?
local homed = false
-- How many patches of each kind are read near home, and how
-- far from a town centre a patch may be worked: the nearest patch the team
-- knows can lie across the map, and hands sent there feed nobody.
local RESOURCE_LIMIT = 40
local WORK_REACH = 60
local REFUSED = Enums.BotEventKind.Refused :: any
-- Definition names by index, as rows name a definition by its index.
local names: { [number]: string } = {}

function world.distance(a: Point, b: Point): number
   local dx, dz = a.x - b.x, a.z - b.z
   return math.sqrt(dx * dx + dz * dz)
end

local Kind = Enums.GameplayMovementClassification
local Usage = Enums.ObjectUsage
local WeaponKind = Enums.WeaponKind

local function costs(amounts: { C3ResourceAmountView }): { Cost }
   local list: { Cost } = {}
   for _, amount in amounts do
      if amount.value ~= 0 then
         list[#list + 1] = { kind = amount.resource, amount = amount.value }
      end
   end
   return list
end

-- What an officer forms, from his nation's recruitment; nil for any other
-- definition. It is read when it is asked for, not with the definition's
-- facts: it builds the nation's record and each of his shapes'. What it
-- found is kept only once it is whole, so a think cut short in it asks
-- again.
local recruited: { [string]: Recruitment } = {}
local looked_up: { [string]: boolean } = {}
function world.recruitment(definition: string?): Recruitment?
   local asked = definition or ""
   if looked_up[asked] then
      return recruited[asked]
   end
   local found = c3.data.definitions[asked]
   local nation = found and c3.data.nations[found.nation]
   if found == nil or nation == nil then
      looked_up[asked] = true
      return nil
   end
   for _, entry in nation.recruitment do
      if entry.officer == found.object.id then
         -- A definition is a nation's member; the data names an object.
         local members: { [string]: { string } } = {}
         for _, member in nation.members do
            if member.object then
               local list = members[member.object] or {}
               members[member.object] = list
               list[#list + 1] = found.nation .. "/" .. member.id
            end
         end
         local function named(object: string?): { string }
            local list: { string } = {}
            local of: { string } = members[object or ""] or {}
            for _, name in of do
               local definition = c3.data.definitions[name]
               if definition then
                  list[#list + 1] = definition.name
               end
            end
            return list
         end
         local troops: { string } = {}
         local leads = true
         for _, unit in entry.units do
            if unit == entry.officer then
               leads = false
            end
            for _, name in named(unit) do
               troops[#troops + 1] = name
            end
         end
         local formations: { Formation } = {}
         for group, set in entry.formations do
            for _, id in set.shapes do
               local shape = id and c3.data.formations[id]
               if shape then
                  local places = 0
                  for _, cell in shape.cells do
                     if not cell.officer then
                        places += 1
                     end
                  end
                  formations[#formations + 1] =
                     { id = shape.number, group = group - 1, units = places }
               end
            end
         end
         local formed: Recruitment = {
            drummer = named(entry.drummer)[1],
            needs_drummer = leads,
            troops = troops,
            formations = formations,
         }
         recruited[asked], looked_up[asked] = formed, true
         return formed
      end
   end
   looked_up[asked] = true
   return nil
end

-- The speed from which a unit rides.
local HORSE_SPEED = 1.8

local function describe(found: BotDefinition): Fact
   local object, economy = found.object, found.object.economy
   local armed, reach = false, 0
   local shot_coal, shot_iron = 0, 0
   for _, mount in object.combat.mounts do
      -- A mount is a weapon as the combat catalog takes it: enabled, and
      -- with a blow or a shot. A musician's dummy slot is none.
      local weapon = if mount.enabled and mount.weapon then c3.data.weapons[mount.weapon] else nil
      if
         weapon
         and (weapon.damage ~= 0 or weapon.projectile ~= nil)
         and weapon.kind ~= WeaponKind.None
         and weapon.kind ~= WeaponKind.Heal
      then
         armed = true
         reach = math.max(reach, weapon.maximum_range)
         local coal, iron = 0, 0
         for _, cost in weapon.cost do
            if cost.resource == Resource.Coal then
               coal += cost.value
            elseif cost.resource == Resource.Iron then
               iron += cost.value
            end
         end
         -- Alternate weapons on the same unit fire separately.
         shot_coal, shot_iron = math.max(shot_coal, coal), math.max(shot_iron, iron)
      end
   end
   local building = object.kind == Kind.Building
      or object.kind == Kind.Wall
      or object.kind == Kind.Gate
   local artillery = object.artillery ~= nil
   -- The match's capture rule (C3CapturePolicy): any but the default leaves
   -- only artillery among units, and two of them spare buildings.
   local rule = c3.rules.settings["capture"] or "default"
   local allowed = if building
      then rule ~= "only-artillery" and (rule ~= "no-centers-peasants" or object.usage ~= Usage.Center)
      else rule == "default" or artillery
   local usage = object.usage
   return {
      definition = found.name,
      index = found.index,
      ai_role = found.member.ai_role,
      ai_force = object.ai_force,
      usage = usage,
      medium = object.medium,
      building = building,
      armed = armed,
      artillery = artillery,
      mercenary = economy.mercenary,
      speed = found.speed,
      mounted = found.speed >= HORSE_SPEED,
      capturable = object.capture.capturable and allowed,
      attack_range = reach,
      build_seconds = economy.build_time,
      sight_radius = math.floor(20 + 4 * object.vision),
      shot_coal = shot_coal,
      shot_iron = shot_iron,
      base_costs = costs(economy.price),
      upkeep = costs(economy.upkeep),
      growth = economy.cost_growth,
      housing = if object.building then object.building.housing else 0,
      mine_resource = if object.mine then object.mine.resource else nil,
   }
end

-- Preserve the catalog order of roles and training lines without reading the object and weapons of every building.
local waiting: { string } = {}
local LEARNED_A_THINK = 12
local projects: { [string]: number } = {}
local members: { [string]: C3NationMemberView }? = nil

-- A nation may list a disabled generic troop before its own enabled
-- replacement. Keep catalog order among equally available members.
local disabled_role: { [number]: boolean } = {}
local function role(name: string, member: C3NationMemberView)
   local id = member.ai_role
   if id ~= 0 and (world.of_role[id] == nil or disabled_role[id] and member.enabled) then
      world.of_role[id] = name
      disabled_role[id] = not member.enabled
   end
end

local function own_members(nation: string): { [string]: C3NationMemberView }
   local known = members
   if known then
      return known
   end
   local catalog = c3.data.nations[nation]
   local indexed: { [string]: C3NationMemberView } = {}
   if catalog then
      for _, member in catalog.members do
         indexed[member.id] = member
      end
   end
   members = indexed
   return indexed
end

-- The first lookup materializes a nation's entire catalog in the VM.
-- Keep it out of the turn that reads a restored army and its orders.
function world.prepare_catalog()
   local rows = c3.own.objects { limit = 1 }
   if rows.count == 0 then
      return
   end
   local first = c3.data.definitions[rows:definition(1)]
   if first then
      world.country = first.nation
      own_members(first.nation)
   end
end

local function projects_of(builder: BotDefinition)
   local nation = builder.nation
   local known = own_members(nation)
   for _, build in builder.member.builds do
      if not build.product then
         continue
      end
      local name = nation .. "/" .. build.product
      if projects[name] ~= nil or world.facts[name] then
         continue
      end
      local member = known[build.product]
      if not member then
         world.learn(name)
         continue
      end
      role(name, member)
      for _, line in member.builds do
         if line.product then
            waiting[#waiting + 1] = nation .. "/" .. line.product
         end
      end
      projects[name] = member.ai_role
   end
end

local function remember(found: BotDefinition)
   local name = found.name
   if world.facts[name] then
      return
   end
   local fact = describe(found)
   local country = world.country
   if country ~= nil and found.nation == country and projects[name] == nil then
      role(name, found.member)
      if fact.usage == Usage.Peasant then
         projects_of(found)
      else
         world.facts[name] = fact
         for _, build in found.member.builds do
            if not build.product then
               continue
            end
            local product = country .. "/" .. build.product
            if fact.building then
               waiting[#waiting + 1] = product
            else
               world.learn(product)
            end
         end
      end
   end
   world.facts[name] = fact
   names[found.index] = name
end

function world.learn(name: string?)
   if name == nil or name == "" or world.facts[name] ~= nil then
      return
   end
   local found = c3.data.definitions[name]
   if found then
      remember(found)
   else
      world.facts[name] = false
   end
end

-- A captured builder's options may come from another nation and have no locally indexed projects.
function world.role_of(name: string): number?
   local project = projects[name]
   if project ~= nil then
      return project
   end
   world.learn(name)
   local fact = world.facts[name]
   return if type(fact) == "table" then fact.ai_role else nil
end

-- A definition's name by its index, learning its facts the first time.
function world.name(index: number): string
   local name = names[index]
   if name then
      return name
   end
   local found = c3.data.definitions[index]
   if found == nil then
      names[index] = ""
      return ""
   end
   remember(found)
   names[index] = found.name
   return found.name
end

-- A definition's index by its name, as a query's filter takes it; nil for
-- one the match has not. A building is placed by a definition of its own,
-- which no row and no menu's product names, so it is never learned.
function world.index(name: string?): number?
   local found = name and c3.data.definitions[name]
   return if found then found.index else nil
end

-- An own object of this think by its id, or nil.
function world.own_by_id(id: number): Entity?
   return world.by_id[id]
end

-- Whether a command of the seat's, by its number, came back refused this
-- think, and the refusal's extra: a construction's placement result.
function world.refused(number: number): (boolean, number)
   local events = world.events
   if events == nil then
      return false, 0
   end
   for index = 1, events.count do
      if (events:kind(index) :: any) == REFUSED and events:id(index) == number then
         return true, events:extra(index)
      end
   end
   return false, 0
end

function world.fact_of(definition: string?): Fact?
   if not definition then
      return nil
   end
   if projects[definition] ~= nil and world.facts[definition] == nil then
      world.learn(definition)
   end
   return world.facts[definition] or nil
end

function world.fact(entity: Entity): Fact?
   return world.fact_of(entity.definition)
end

-- The standing buildings of a role, its sites, and how many of each.
function world.standing(role: number): { Entity }
   return world.buildings[role] or {}
end

function world.unfinished(role: number): { Entity }
   return world.sites[role] or {}
end

function world.built(role: number): number
   return #world.standing(role)
end

function world.count(role: number): number
   return world.built(role) + #world.unfinished(role)
end

-- How many of a definition the lines have queued.
function world.queued(definition: string?): number
   if definition == nil then
      return 0
   end
   return c3.own.count(definition).queued
end

-- The landmass at a point, from the public map; 0 off the map.
function world.landmass(point: Point): number
   local column = math.floor((point.x - c3.map.origin.x) / c3.map.cell_size)
   local row = math.floor((point.z - c3.map.origin.z) / c3.map.cell_size)
   if column < 0 or row < 0 or column >= c3.map.columns or row >= c3.map.rows then
      return 0
   end
   return buffer.readi32(c3.map.regions, (row * c3.map.columns + column) * 4)
end

-- The nearest ground a soldier can be sent to: the point itself on land of
-- home's landmass, or of the landmass named, else the middle of the
-- nearest cell that is, by the public map's cells. A move to blocked ground, or to land across water,
-- makes the engine search the whole map for the way, once for every
-- squad told to go there.
local GROUND_RINGS = 40
-- By landmass, then by cell.
local grounded: { [number]: { [number]: Point } } = {}
function world.ground(point: Point, landmass: number?): Point
   local map = c3.map
   local size, columns, rows = map.cell_size, map.columns, map.rows
   local column = math.clamp(math.floor((point.x - map.origin.x) / size), 0, columns - 1)
   local row = math.clamp(math.floor((point.z - map.origin.z) / size), 0, rows - 1)
   local home = landmass or world.landmass(world.home)
   local function open(c: number, r: number): boolean
      if c < 0 or r < 0 or c >= columns or r >= rows then
         return false
      end
      local index = r * columns + c
      return buffer.readu8(map.cells, index) == 0
         and (home == 0 or buffer.readi32(map.regions, index * 4) == home)
   end
   if open(column, row) then
      return point
   end
   local key = row * columns + column
   local cache = grounded[home]
   if cache == nil then
      cache = {}
      grounded[home] = cache
   end
   local known = cache[key]
   if known then
      return known
   end
   local best: Point?, nearest = nil, math.huge
   for ring = 1, GROUND_RINGS do
      for side = -ring, ring do
         for _, cell in
            {
               { column + side, row - ring },
               { column + side, row + ring },
               { column - ring, row + side },
               { column + ring, row + side },
            }
         do
            if open(cell[1], cell[2]) then
               local middle = {
                  x = map.origin.x + (cell[1] + 0.5) * size,
                  z = map.origin.z + (cell[2] + 0.5) * size,
               }
               local far = world.distance(middle, point)
               if far < nearest then
                  best, nearest = middle, far
               end
            end
         end
      end
      -- A cell of a later ring is further than this ring's nearest by no
      -- more than a ring's corner: one more ring settles it.
      if best and nearest <= ring * size then
         break
      end
   end
   local found = best or point
   cache[key] = found
   return found
end

-- The land route from home; a deposit or survey point on another landmass has no route.
local route_home: Point?
local route_lengths: buffer?
function world.home_route(point: Point): number?
   local map = c3.map
   local column = math.floor((point.x - map.origin.x) / map.cell_size)
   local row = math.floor((point.z - map.origin.z) / map.cell_size)
   if column < 0 or row < 0 or column >= map.columns or row >= map.rows then
      return nil
   end
   local index = row * map.columns + column
   local landmass = world.landmass(world.home)
   if landmass == 0 or buffer.readi32(map.regions, index * 4) ~= landmass then
      return nil
   end
   local home = world.home
   local from, lengths = route_home, route_lengths
   if from == nil or lengths == nil or from.x ~= home.x or from.z ~= home.z then
      local ground = world.ground(home, landmass)
      lengths = c3.query.distances(vec.xz(ground.x, ground.z), Enums.ObjectMedium.Land)
      route_home, route_lengths = home, lengths
   end
   local length = buffer.readf32(lengths :: buffer, index * 4)
   return if length >= 0 then length else nil
end

local PLAYING = Enums.PlayerResult.Playing :: any
local HOSTILE = Enums.BotRelation.Hostile :: any
local ALLY = Enums.BotRelation.Ally :: any
local located: { [number]: boolean } = {}
local settlements: { [number]: Point } = {}

local function locate_enemy(slot: number, x: number, z: number, confirmed: boolean)
   local point = settlements[slot]
   if point then
      if not confirmed then
         return
      end
      point.x, point.z = x, z
   else
      local site = { x = x, z = z }
      settlements[slot] = site
      table.insert(world.enemy_starts, site)
      table.insert(world.enemy_slots, slot)
   end
   located[slot] = confirmed
   world.starts_moved += 1
end

local function entity(definition: string, id: number, x: number, z: number): Entity
   return {
      id = id,
      x = x,
      z = z,
      definition = definition,
      owner = c3.seat.slot,
      own = true,
      hostile = false,
      visible = true,
      order = nil,
      gathered = nil,
      squad_id = 0,
      can_receive_orders = false,
      mine = nil,
      resource = nil,
      gatherers = 0,
      objects = 0,
      changed = 0,
      progress = 0,
   }
end

-- An own object's entity holds what its row sets, and reads the rest from
-- here: there can be tens of thousands of them a think.
local OWN = {
   __index = {
      owner = c3.seat.slot,
      own = true,
      hostile = false,
      visible = true,
      gatherers = 0,
      objects = 0,
      progress = 0,
   },
}

-- An own object's entity from its row, with its build progress; nil for
-- a definition without facts.
local function own_entity(rows: OwnRows, index: number, id: number, changed: number): Entity?
   -- A known name and facts are read without a call.
   local named = rows:definition(index)
   local definition = names[named] or world.name(named)
   local fact: Fact? = world.facts[definition] or nil
   if fact == nil then
      fact = world.fact_of(definition)
   end
   if not fact then
      return nil
   end
   local at = rows:position(index)
   local kind: any = rows:order(index)
   local gathered: any = rows:gathered(index)
   -- Seven fields and an order fit a table of eight.
   local unit: any = {
      id = id,
      x = at.x,
      z = at.z,
      definition = definition,
      squad_id = rows:squad(index),
      can_receive_orders = rows:can_take_orders(index) and rows:inside(index) == 0,
      changed = changed,
   }
   if not unit.can_receive_orders then
      unit.inside = rows:inside(index)
   end
   if kind ~= 0 then
      unit.order = { kind = kind, target_id = rows:target(index) }
   end
   if gathered >= 0 then
      unit.gathered = gathered
      local activity = rows:activity(index)
      unit.extracting = activity == Enums.UnitActivityKind.GatheringFood
         or activity == Enums.UnitActivityKind.GatheringWood
         or activity == Enums.UnitActivityKind.GatheringStone
   end
   if fact.building then
      if rows:mine_capacity(index) > 0 then
         unit.mine =
            { occupants = rows:mine_occupants(index), capacity = rows:mine_capacity(index) }
      end
      unit.progress = rows:progress(index)
   end
   return setmetatable(unit, OWN)
end

-- The own objects as last read, by id. An unchanged row keeps its entity,
-- as most of a standing army is from one think to the next; an entity is
-- never changed once built, so one a module kept still reads as it was.
local kept: { [number]: Entity } = {}
local known_kept: { [number]: Entity } = {}
local known_facts: { [number]: Fact } = {}
local known_kinds: { [number]: any } = {}
-- Where the hostile rows' fields lie in their buffer (layout.luau).
local seen_layout: { stride: number, id: number, point: number, owner: number, visible: number }? =
   nil
local own_layout: { stride: number, id: number, changed: number }? = nil
local hostile_kinds: { [number]: { [string]: any } } = {}

-- When a place was last weighed (world.safe), by its key, and the places
-- the enemy held then. A place is kept a few seconds more by its key, so
-- the places weighed in one think are not all weighed again in one.
local SAFE_SECONDS = 10
local weighed: { [number]: number } = {}
local held: { [number]: boolean } = {}
local swept = 0
-- The own buildings and sites, and the known enemy buildings, by cell.
local GROUND_CELL = 64
local TROOP_CELL = 32
local own_ground = grid.new(GROUND_CELL) :: grid.Grid<Entity>
local enemy_ground = grid.new(GROUND_CELL) :: grid.Grid<Entity>

-- Whether peasants may work at a point: no known enemy fire reaches it, and
-- it is nearer an own building than a known enemy one, so it is not ground
-- the enemy holds.
-- A place with a key is weighed against the buildings every so many
-- seconds, not every think: buildings do not move. A patch's key is its
-- id negated, as patch ids are no object ids.
function world.safe(point: Point, danger: number, key: number?): boolean
   if danger > 0 then
      return false
   end
   if key and world.seconds - (weighed[key] or -math.huge) < SAFE_SECONDS + key % 4 then
      return held[key] ~= true
   end
   local enemy = grid.nearest(enemy_ground, point.x, point.z)
   local safe = enemy == math.huge or grid.any(own_ground, point.x, point.z, enemy)
   if key then
      weighed[key] = world.seconds
      held[key] = not safe
   end
   return safe
end

local function sweep_weighed()
   if world.seconds - swept < 60 then
      return
   end
   swept = world.seconds
   for key, at in weighed do
      if world.seconds - at > SAFE_SECONDS + 4 then
         weighed[key] = nil
         held[key] = nil
      end
   end
end

-- How far a point is from the town: from the nearest standing town centre,
-- from home while none stands.
function world.reach(point: Point): number
   local centers = world.standing(ROLE.center)
   local least = if #centers == 0 then world.distance(point, world.home) else math.huge
   for _, center in centers do
      least = math.min(least, world.distance(point, center))
   end
   return least
end

-- Whether a point is in working reach of the town: of home or of a town
-- centre, standing or being built.
function world.near(point: Point, slack: number?): boolean
   local reach = WORK_REACH + (slack or 0)
   if world.distance(point, world.home) <= reach then
      return true
   end
   for _, center in world.standing(ROLE.center) do
      if world.distance(point, center) <= reach then
         return true
      end
   end
   for _, center in world.unfinished(ROLE.center) do
      if world.distance(point, center) <= reach then
         return true
      end
   end
   return false
end

local function patches(kind: C3ResourceKind, into: { [C3ResourceKind]: { Entity } })
   local list: { Entity } = {}
   into[kind] = list
   local seen: { [number]: boolean } = {}
   local function district(at: Point)
      local rows = c3.seen.patches {
         kind = kind,
         at = vec.xz(at.x, at.z),
         radius = WORK_REACH,
         nearest = true,
         landmass = world.landmass(at),
         limit = RESOURCE_LIMIT,
      }
      for index = 1, rows.count do
         local id = rows:id(index)
         if seen[id] then
            continue
         end
         seen[id] = true
         local pos = rows:position(index)
         local patch = entity("", id, pos.x, pos.z)
         if not world.safe(patch, rows:danger(index), -1 - id) then
            continue
         end
         patch.own, patch.owner, patch.resource, patch.gatherers =
            false, 0, kind, rows:gatherers(index)
         patch.visible = rows:visible(index)
         patch.objects = rows:resources(index)
         list[#list + 1] = patch
      end
   end
   district(world.home)
   for _, center in world.standing(ROLE.center) do
      if world.distance(center, world.home) >= WORK_REACH / 3 then
         district(center)
      end
   end
end

-- The host drains events on every invocation, even when difficulty
-- postpones decisions. Keep the latest rows in order and consume once.
local HISTORY = 4096
local pending: EventRows? = nil

function world.receive(rows: EventRows, decide: boolean): EventRows?
   local previous = pending
   pending = nil
   if previous and rows.count == 0 then
      rows = previous
   elseif previous or (not decide and rows.count > HISTORY) then
      local stride = buffer.len(rows.buffer) // rows.count
      local fresh = math.min(HISTORY, rows.count)
      local kept = if previous then math.min(previous.count, HISTORY - fresh) else 0
      local data = buffer.create((fresh + kept) * stride)
      if previous and kept > 0 then
         buffer.copy(data, 0, previous.buffer, (previous.count - kept) * stride, kept * stride)
      end
      buffer.copy(data, kept * stride, rows.buffer, (rows.count - fresh) * stride, fresh * stride)
      rows = table.clone(rows)
      rows.buffer, rows.count = data, kept + fresh
   end
   if decide then
      return rows
   end
   if rows.count > 0 then
      pending = rows
   end
   return nil
end

function world.observe(events: EventRows): { [string]: any }
   local economy = c3.own.economy()
   local clock = c3.turn()
   world.economy = economy
   world.revealed = c3.seen.revealed()
   world.tick = clock.tick
   world.seconds = clock.tick / clock.ticks_per_second
   world.minutes = world.seconds / 60
   world.turn_seconds = clock.turn_ticks / clock.ticks_per_second
   world.events = events
   for i = 1, events.count do
      if events:kind(i) == Enums.BotEventKind.SlotResult then
         world.playing[events:slot(i)] = events:other(i) == PLAYING
      end
   end
   for _ = 1, LEARNED_A_THINK do
      local name = waiting[1]
      if name == nil then
         break
      end
      world.learn(name)
      table.remove(waiting, 1)
   end
   local starts = c3.map.starts()
   world.hidden_starts = false
   table.clear(world.opponents)
   table.clear(world.allies)
   world.ally_count = 0
   local hostile_teams: { [number]: boolean } = {}
   world.hostile_teams = 0
   for index = 1, starts.count do
      local slot = starts:slot(index)
      if slot == 0 then
         continue
      end
      world.playing[slot] = (starts:result(index) :: any) == PLAYING
      local relation = starts:relation(index) :: any
      if world.playing[slot] and relation == ALLY then
         local at = starts:position(index)
         world.allies[slot] = { x = at.x, z = at.z }
         world.ally_count += 1
      elseif world.playing[slot] and relation == HOSTILE then
         table.insert(world.opponents, slot)
         -- Team 0 is no team: each such seat is a side of its own.
         local team = starts:team(index)
         local side = if team == 0 then -slot else team
         if not hostile_teams[side] then
            hostile_teams[side] = true
            world.hostile_teams += 1
         end
      end
      if located[slot] then
         continue
      end
      if not starts:known(index) then
         if world.playing[slot] and (starts:relation(index) :: any) == HOSTILE then
            world.hidden_starts = true
         end
         continue
      end
      local at = starts:position(index)
      if slot == c3.seat.slot then
         own_start = { x = at.x, z = at.z }
      elseif (starts:relation(index) :: any) == HOSTILE then
         locate_enemy(slot, at.x, at.z, true)
      end
      located[slot] = true
   end
   world.stock = {
      [Resource.Food] = economy.food,
      [Resource.Wood] = economy.wood,
      [Resource.Stone] = economy.stone,
      [Resource.Gold] = economy.gold,
      [Resource.Iron] = economy.iron,
      [Resource.Coal] = economy.coal,
   }

   local own: { Entity }, peasants: { Entity }, soldiers: { Entity }, guns: { Entity } =
      {}, {}, {}, {}
   local buildings: { [number]: { Entity } }, sites: { [number]: { Entity } } = {}, {}
   local miners = 0
   local rows = c3.own.objects()
   if world.country == nil and rows.count > 0 then
      local first = c3.data.definitions[rows:definition(1)]
      world.country = first and first.nation
   end
   local facts = world.facts
   local still: { [number]: Entity } = {}
   if own_layout == nil and rows.count > 0 then
      local stride = (rows :: any).stride
      own_layout = {
         stride = stride,
         id = layout.f64(rows.id, stride),
         changed = layout.f64(rows.changed, stride),
      }
   end
   local own_data = rows.buffer
   local own_stride, at_own_id, at_changed = 0, 0, 0
   if own_layout then
      own_stride, at_own_id, at_changed = own_layout.stride, own_layout.id, own_layout.changed
   end
   for index = 1, rows.count do
      local base = (index - 1) * own_stride
      local id, changed =
         buffer.readf64(own_data, base + at_own_id), buffer.readf64(own_data, base + at_changed)
      local unit: Entity? = kept[id]
      if unit == nil or unit.changed ~= changed then
         unit = own_entity(rows, index, id, changed)
      end
      if unit then
         still[id] = unit
         own[#own + 1] = unit
         local fact = facts[unit.definition] :: Fact
         if fact.building then
            local progress = unit.progress
            local by_role = if progress >= 0 and progress < 1 then sites else buildings
            if by_role == buildings and unit.mine then
               miners += unit.mine.occupants
            end
            local list = by_role[fact.ai_role] or {}
            by_role[fact.ai_role] = list
            table.insert(list, unit)
         elseif unit.can_receive_orders then
            if fact.usage == Enums.ObjectUsage.Peasant then
               peasants[#peasants + 1] = unit
            elseif fact.artillery then
               guns[#guns + 1] = unit
            elseif fact.armed and fact.medium == Enums.ObjectMedium.Land then
               soldiers[#soldiers + 1] = unit
            end
         end
      end
   end
   kept, world.by_id = still, still
   world.own, world.peasants, world.soldiers, world.buildings, world.sites =
      own, peasants, soldiers, buildings, sites
   world.guns, world.miners = guns, miners

   local hostile: { Entity }, strongholds: { Entity } = {}, {}
   local seen_still: { [number]: Entity } = {}
   local known = c3.seen.objects { hostile = true }
   local troops = grid.new(TROOP_CELL) :: grid.Grid<Entity>
   local facts_still: { [number]: Fact } = {}
   local kinds_still: { [number]: any } = {}
   if seen_layout == nil and known.count > 0 then
      local stride = (known :: any).stride
      seen_layout = {
         stride = stride,
         id = layout.f64(known.id, stride),
         point = layout.point(known.position, stride),
         owner = layout.u8(known.owner, stride),
         visible = layout.u8(known.visible, stride),
      }
   end
   local data = known.buffer
   local stride, at_id, at_point, at_owner, at_visible = 0, 0, 0, 0, 0
   if seen_layout then
      stride, at_id, at_point = seen_layout.stride, seen_layout.id, seen_layout.point
      at_owner, at_visible = seen_layout.owner, seen_layout.visible
   end
   for index = 1, known.count do
      -- A row whose place, owner and sight are as last read keeps its
      -- entity and facts: an id names one definition for good.
      local base = (index - 1) * stride
      local id = buffer.readf64(data, base + at_id)
      local x, z = buffer.readf32(data, base + at_point), buffer.readf32(data, base + at_point + 4)
      local owner, visible =
         buffer.readu8(data, base + at_owner), buffer.readu8(data, base + at_visible) ~= 0
      local other: Entity? = known_kept[id]
      local fact: Fact? = known_facts[id]
      local kind = known_kinds[id]
      if other == nil or fact == nil or kind == nil or other.owner ~= owner then
         local definition = world.name(known:definition(index))
         fact = world.fact_of(definition)
         if fact == nil then
            continue
         end
         local kinds = hostile_kinds[owner]
         if kinds == nil then
            kinds = {}
            hostile_kinds[owner] = kinds
         end
         kind = kinds[definition]
         if kind == nil then
            kind = {
               __index = {
                  definition = definition,
                  owner = owner,
                  own = false,
                  hostile = true,
                  squad_id = 0,
                  can_receive_orders = false,
                  gatherers = 0,
                  objects = 0,
                  changed = 0,
                  progress = 0,
               },
            }
            kinds[definition] = kind
         end
         other = nil
      end
      if other == nil or other.x ~= x or other.z ~= z or other.visible ~= visible then
         other = setmetatable({ id = id, x = x, z = z, visible = visible }, kind) :: any
      end
      assert(other and fact)
      seen_still[id], facts_still[id], kinds_still[id] = other, fact, kind
      if owner > 0 and not located[owner] then
         -- A town can lose both centres and keep playing with miners.
         -- Its standing production buildings still identify its army.
         local center = fact.usage == Usage.Center
         if
            center
            or fact.ai_role == ROLE.barracks
            or fact.ai_role == ROLE.stable
            or fact.ai_role == ROLE.diplomacy
         then
            locate_enemy(owner, other.x, other.z, center)
         end
      end
      hostile[#hostile + 1] = other
      if fact.building then
         strongholds[#strongholds + 1] = other
      elseif visible and fact.medium == Enums.ObjectMedium.Land then
         grid.add(troops, other, other.x, other.z)
      end
   end
   world.hostile, world.strongholds, world.troops = hostile, strongholds, troops
   known_kept, known_facts, known_kinds = seen_still, facts_still, kinds_still
   own_ground, enemy_ground = grid.new(GROUND_CELL), grid.new(GROUND_CELL)
   for _, building in strongholds do
      grid.add(enemy_ground, building, building.x, building.z)
   end
   for _, lists in { buildings, sites } do
      for _, list in lists do
         for _, building in list do
            grid.add(own_ground, building, building.x, building.z)
         end
      end
   end
   sweep_weighed()

   -- Home is the first town centre, before it stands where the peasants are.
   local center = (buildings[ROLE.center] or sites[ROLE.center] or {})[1]
   local first = peasants[1]
   if center then
      world.home, homed = { x = center.x, z = center.z }, true
   elseif not homed then
      world.home, homed = own_start or (first and { x = first.x, z = first.z }) or world.home, true
   end

   local resources: { [C3ResourceKind]: { Entity } } = {}
   for _, kind in { Resource.Food, Resource.Wood, Resource.Stone } do
      patches(kind, resources)
   end
   world.resources = resources

   local endless: { [number]: string }, ordered: { [number]: { [string]: number } } = {}, {}
   local queue = c3.own.queue()
   for index = 1, queue.count do
      local host, product = queue:host(index), world.name(queue:product(index))
      if queue:endless(index) then
         endless[host] = endless[host] or product
      else
         local items = ordered[host] or {}
         ordered[host] = items
         items[product] = (items[product] or 0) + queue:amount(index)
      end
   end
   world.endless, world.ordered = endless, ordered
   return economy
end

return world
