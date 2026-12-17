--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Peasants at work: who gathers what. The mines are filled first; the hands
-- outside them farm, all of them until the starting plan's wood minute and
-- by its shares after it. A field takes only so many hands, so the farmers
-- are spread over the fields by their room, and the mills sow again as the
-- fields wear out.
local Enums = require "@lib/enums"
local vec = require "@lib/vec"
local Resource = Enums.ResourceKind
local levels = require "@pkg/levels"
local grid = require "@pkg/grid"
local world = require "@pkg/world"
type Entity = world.Entity
type Point = world.Point
local units = require "@pkg/units"
local treasury = require "@pkg/economy/treasury"
local plan = require "@pkg/plan"
local opening = require "@pkg/opening"
local claims = require "@pkg/economy/claims"
local intel = require "@pkg/war/intel"

local workers = {
   -- The shares of the hands outside the mines on wood and on stone now.
   wood = 0,
   stone = 0,
   -- Whether food is spare: more is in stock than the lines and the town
   -- take, so more hands may leave the fields.
   spare = false,
   short_sites = {} :: { [C3ResourceKind]: number },
}

-- Hands sent to one wood or stone patch, the hands a field object takes,
-- the most one command takes, gatherers moved off a resource over its share
-- a think, and how often the fields are sown.
local slots: { [C3ResourceKind]: number } = {}
for _, rule in c3.data.rules.gathering do
   slots[rule.resource] = rule.workers
end
local COMMAND_UNITS = 64
local SHIFT = 6
-- How far past the town's working reach a gatherer is before it is called
-- back to work nearer.
local FAR_SLACK = 20
local SOW_SECONDS = 20
local KINDS = { Resource.Food, Resource.Wood, Resource.Stone }
-- A peasant needs room to start walking before a mounted attacker reaches its firing distance.
local RAID_LEAD = 8
local RAID_NEAR = 14
local RAID_REACH = 22
local RAID_RIDERS = 4
local WITHDRAW = 16
local SAFE_RADIUS = 5
local QUIET_SECONDS = 7
-- A worker that withdrew goes back to work no sooner than so long after,
-- and only once no rider or captor stood within the widest raid reach of
-- it or its work for the quiet time: sent back as soon as the riders drew
-- off out of their own reach, it met them again on the way.
local SHELTER_LEAST = 20
local SHELTER = "shelter"
-- The peasants a think weighs ways out for (each asks routes and the
-- objects round it), and the peasant the next think starts at.
local WITHDRAW_WEIGHED = 48
local exits_weighed = 0
-- The own objects nearest a peasant weighed as its protected way out.
local EXIT_ROWS = 64
local withdraw_next = 1

type Rider = { id: number, x: number, z: number, reach: number }
type Raid = { [number]: { [number]: { Rider } } }
type Sheltered =
   { origin: Point, since: number, quiet: number?, delivery: Point?, worked: boolean? }
local sheltered: { [number]: Sheltered } = {}
local at_shelter: { Entity } = {}
local refuge_raiders: Raid = {}
local refuge_captors: Raid = {}
-- Both grids are rebuilt before this module reads their riders again.
local rider_pool: { Rider } = {}
local rider_count = 0
local capture_flags: { [number]: boolean } = {}
local protection_flags: { [number]: boolean } = {}
type Cornered = { captor: number, x: number, z: number }
local cornered: { [number]: Cornered } = {}

local function index_threat(raid: Raid, other: Entity, reach: number)
   local x, z = math.floor(other.x / RAID_REACH), math.floor(other.z / RAID_REACH)
   local column = raid[x]
   if column == nil then
      column = {}
      raid[x] = column
   end
   local cell = column[z]
   if cell == nil then
      cell = {}
      column[z] = cell
   end
   rider_count += 1
   local rider = rider_pool[rider_count]
   if rider == nil then
      rider = { id = other.id, x = other.x, z = other.z, reach = reach }
      rider_pool[rider_count] = rider
   else
      rider.id, rider.x, rider.z, rider.reach = other.id, other.x, other.z, reach
   end
   cell[#cell + 1] = rider
end

-- The riders and captors in sight near the town's peasants, its own
-- buildings, the patches it works and the work the sheltered left: the cells of seen troops round
-- each, not every troop on the map.
local function threats(): (Raid, Raid)
   local raid: Raid, captors: Raid = {}, {}
   rider_count = 0
   local troops = world.troops
   if troops.count == 0 then
      return raid, captors
   end
   local near: { [number]: boolean } = {}
   local centred: { [number]: boolean } = {}
   local function around(point: Point)
      local at = grid.key_of(troops, point.x, point.z)
      if centred[at] then
         return
      end
      centred[at] = true
      for across = -1, 1 do
         for along = -1, 1 do
            near[at + across * grid.COLUMN + along] = true
         end
      end
   end
   for _, peasant in world.peasants do
      around(peasant)
   end
   for _, resting in sheltered do
      around(resting.origin)
   end
   -- The work a peasant may be sent to is weighed against them too.
   for _, list in world.resources do
      for _, patch in list do
         around(patch)
      end
   end
   for _, lists in { world.buildings, world.sites } do
      for _, list in lists do
         for _, building in list do
            around(building)
         end
      end
   end
   local facts = world.facts
   for at in near do
      local cell = grid.cell(troops, at)
      if cell == nil then
         continue
      end
      for _, other in cell.items do
         local fact = facts[other.definition] or nil
         if fact == nil then
            continue
         end
         if fact.mounted and fact.armed then
            index_threat(
               raid,
               other,
               math.clamp(fact.attack_range + RAID_LEAD, RAID_NEAR, RAID_REACH)
            )
         end
         local captures = capture_flags[fact.index]
         if captures == nil then
            local capture = c3.data.definitions[fact.index].object.capture
            captures = capture.captures and not capture.capturable
            capture_flags[fact.index] = captures
         end
         if world.playing[other.owner] and captures then
            index_threat(
               captors,
               other,
               math.min(RAID_REACH, c3.data.rules.capture_radius + RAID_LEAD)
            )
         end
      end
   end
   for index = #rider_pool, rider_count + 1, -1 do
      rider_pool[index] = nil
   end
   return raid, captors
end

local function nearest_rider(raid: Raid, point: Point, minimum: number, radius: number?): Rider?
   local best: Rider?, least, near = nil, math.huge, 0
   local x, z = math.floor(point.x / RAID_REACH), math.floor(point.z / RAID_REACH)
   for ux = x - 1, x + 1 do
      local column = raid[ux]
      if column == nil then
         continue
      end
      for uz = z - 1, z + 1 do
         local cell = column[uz]
         if cell == nil then
            continue
         end
         for _, rider in cell do
            local dx, dz = rider.x - point.x, rider.z - point.z
            local distance = dx * dx + dz * dz
            local reach = radius or rider.reach
            if distance <= reach * reach then
               near += 1
               if distance < least then
                  best, least = rider, distance
               end
            end
         end
      end
   end
   return if near >= minimum then best else nil
end

local function protects_worker(definition: number): boolean
   local known = protection_flags[definition]
   if known ~= nil then
      return known
   end
   local found = c3.data.definitions[definition]
   if found == nil then
      protection_flags[definition] = false
      return false
   end
   local object = found.object
   local protects = object.capture.protects
      and not object.capture.capturable
      and object.kind ~= Enums.GameplayMovementClassification.Building
   protection_flags[definition] = protects
   return protects
end

-- Reaching a friendly protector breaks automatic capture. A nearby guard
-- can be safer than running directly away from a faster unit.
local function protected_exit(peasant: Entity, captor: Rider, captors: Raid): Point?
   exits_weighed += 1
   local from = vec.xz(peasant.x, peasant.z)
   local toward = vec.xz(captor.x, captor.z) - from
   -- The nearest few: in a town the circle holds hundreds of own objects,
   -- and one peasant weighed them all past the think's budget.
   local own =
      c3.own.objects { at = from, radius = WITHDRAW * 2, nearest = true, limit = EXIT_ROWS }
   for index = 1, own.count do
      if not protects_worker(own:definition(index)) then
         continue
      end
      local to = vec.flat(own:position(index))
      if vector.dot(to - from, toward) > 0 then
         continue
      end
      local point = { x = to.x, z = to.z }
      local nearby = nearest_rider(captors, point, 1)
      if nearby and world.distance(nearby, point) < c3.data.rules.capture_radius then
         continue
      end
      if
         c3.query.route(from, to, { medium = Enums.ObjectMedium.Land, known_buildings = true }).reachable
      then
         return point
      end
   end
   return nil
end

local function shelter(
   peasant: Entity,
   rider: Rider,
   raid: Raid,
   captors: Raid,
   escaping: boolean
): Point?
   exits_weighed += 1
   local land = world.landmass(peasant)
   if land == 0 then
      return nil
   end
   local home, from = vec.xz(world.home.x, world.home.z), vec.xz(peasant.x, peasant.z)
   local away = from - vec.xz(rider.x, rider.z)
   local inward = home - from
   if vector.magnitude(away) == 0 then
      away = inward
   end
   if vector.magnitude(away) == 0 then
      return nil
   end
   local retreat = vector.normalize(away)
   if vector.dot(away, inward) > 0 then
      retreat = vector.normalize(retreat + vector.normalize(inward))
   end
   local function reach(direction: vector): Point?
      local to = c3.query.safe_point {
         at = from + direction * WITHDRAW,
         radius = SAFE_RADIUS,
         medium = Enums.ObjectMedium.Land,
         landmass = land,
      }
      if to == nil then
         return nil
      end
      local point = { x = to.x, z = to.z }
      if nearest_rider(raid, point, 1) or nearest_rider(captors, point, 1) then
         return nil
      end
      if escaping then
         if world.distance(point, rider) <= world.distance(peasant, rider) then
            return nil
         end
      else
         local cover, hostile = intel.forces(point, RAID_REACH)
         if
            cover <= hostile
            and world.distance(point, world.home) >= world.distance(peasant, world.home)
         then
            return nil
         end
      end
      local route =
         c3.query.route(from, to, { medium = Enums.ObjectMedium.Land, known_buildings = true })
      return if route.reachable then point else nil
   end
   local straight = reach(retreat)
   if straight then
      return straight
   end
   -- A building or the bank can close the direct way out of a work site.
   local side = vec.xz(-retreat.z, retreat.x)
   return reach(vector.normalize(retreat + side)) or reach(vector.normalize(retreat - side))
end

local function guarded(at: vector, skip_posts: boolean?): boolean
   local radius = c3.data.rules.protection_radius
   local own = c3.own.objects { at = at, radius = radius }
   for index = 1, own.count do
      if skip_posts and units.owner(own:id(index)) == "post" then
         continue
      end
      if protects_worker(own:definition(index)) then
         return true
      end
   end
   local allies = c3.seen.objects { hostile = false, visible = true, at = at, radius = radius }
   for index = 1, allies.count do
      if protects_worker(allies:definition(index)) then
         return true
      end
   end
   return false
end

-- A soldier between the raid and the crew can cover a longer departure.
-- A lone picket behind the workers is the destination for their normal
-- escape and cannot screen that departure.
local function screened(peasant: Entity, foe: Rider): boolean
   local from = vec.xz(peasant.x, peasant.z)
   local axis = vec.xz(foe.x, foe.z) - from
   local distance = vector.magnitude(axis)
   if distance == 0 then
      return false
   end
   local toward = axis / distance
   local width = c3.data.rules.protection_radius
   local near = c3.own.objects { at = from + axis / 2, radius = distance / 2 + width }
   for i = 1, near.count do
      if units.owner(near:id(i)) == "post" or not protects_worker(near:definition(i)) then
         continue
      end
      local relative = vec.flat(near:position(i)) - from
      local along = vector.dot(relative, toward)
      if
         along >= 0
         and along <= distance
         and vector.magnitude(relative - toward * along) <= width
      then
         return true
      end
   end
   return false
end

local MINE_ROLES = { world.ROLE.gold_mine, world.ROLE.iron_mine, world.ROLE.coal_mine }

-- When the town is gone, its last pickets can be under the same fire as
-- its workers. A mine with a protector on clear ground is still a refuge.
local function guarded_mines(): { Point }
   local points: { Point } = {}
   for _, role in MINE_ROLES do
      for _, mine in world.standing(role) do
         local at = c3.query.safe_point {
            at = vec.xz(mine.x, mine.z),
            radius = c3.data.rules.protection_radius,
            medium = Enums.ObjectMedium.Land,
            landmass = world.landmass(mine),
         }
         if at and guarded(at) then
            table.insert(points, { x = at.x, z = at.z })
         end
      end
   end
   return points
end

local function refuge(peasant: Entity, rider: Rider, points: { Point }): Point?
   exits_weighed += 1
   local from = vec.xz(peasant.x, peasant.z)
   local approaching = vec.xz(rider.x, rider.z) - from
   local nearest: Point?, least = nil, math.huge
   for _, point in points do
      local to = vec.xz(point.x, point.z)
      local distance = world.distance(peasant, point)
      if
         distance >= least
         or distance <= c3.data.rules.protection_radius
         or vector.dot(approaching, to - from) >= 0
      then
         continue
      end
      if
         c3.query.route(from, to, { medium = Enums.ObjectMedium.Land, known_buildings = true }).reachable
      then
         nearest, least = point, distance
      end
   end
   return nearest
end

-- A missed shelter point cannot establish that a worker is trapped. Every
-- land route out must cross a cell at the edge of the capture circle.
local function can_leave_capture(worker: Entity, captor: Rider): boolean
   exits_weighed += 1
   local radius, map = c3.data.rules.capture_radius, c3.map
   local from, land = vec.xz(worker.x, worker.z), world.landmass(worker)
   local options = { medium = Enums.ObjectMedium.Land, known_buildings = true }
   if land == 0 or not c3.query.route(from, from, options).reachable then
      return true
   end
   local size = map.cell_size
   local left = math.max(0, math.floor((captor.x - radius - map.origin.x) / size) - 1)
   local right =
      math.min(map.columns - 1, math.floor((captor.x + radius - map.origin.x) / size) + 1)
   local top = math.max(0, math.floor((captor.z - radius - map.origin.z) / size) - 1)
   local bottom = math.min(map.rows - 1, math.floor((captor.z + radius - map.origin.z) / size) + 1)
   for row = top, bottom do
      for column = left, right do
         local x, z = map.origin.x + (column + 0.5) * size, map.origin.z + (row + 0.5) * size
         local dx, dz = math.abs(x - captor.x) + size / 2, math.abs(z - captor.z) + size / 2
         if dx * dx + dz * dz < radius * radius then
            continue
         end
         if
            world.landmass { x = x, z = z } == land
            and c3.query.route(from, vec.xz(x, z), options).reachable
         then
            return true
         end
      end
   end
   return false
end

local function withdraw()
   table.clear(at_shelter)
   local previous = cornered
   cornered = {}
   if world.economy.peace then
      table.clear(rider_pool)
      refuge_raiders, refuge_captors = {}, {}
      if next(sheltered) ~= nil then
         units.release_all(SHELTER)
         table.clear(sheltered)
      end
      return
   end
   local raid, captors = threats()
   refuge_raiders, refuge_captors = raid, captors
   if next(raid) == nil and next(captors) == nil and next(sheltered) == nil then
      return
   end
   local town_lost = #world.standing(world.ROLE.center) == 0 and next(captors) ~= nil
   local sites: { Point }? = nil
   local moved = 0
   -- A raid through a crowded town weighs each peasant's ways out against
   -- the hundreds of objects round it: past so many peasants weighed the
   -- rest wait for the next think, which starts where this one stopped.
   local peasants = world.peasants
   local total = #peasants
   exits_weighed = 0
   local first = if withdraw_next > total then 1 else withdraw_next
   withdraw_next = 1
   for step = 0, total - 1 do
      if exits_weighed >= WITHDRAW_WEIGHED then
         withdraw_next = (first + step - 1) % total + 1
         break
      end
      local peasant = peasants[(first + step - 1) % total + 1]
      local owner = units.owner(peasant.id)
      local fact = world.fact(peasant)
      local captor = if fact and fact.capturable then nearest_rider(captors, peasant, 1) else nil
      if captor and guarded(vec.xz(peasant.x, peasant.z)) then
         captor = nil
      end
      if
         levels.deny_capture
         and captor
         and world.distance(peasant, captor) < c3.data.rules.capture_radius
      then
         local before = previous[peasant.id]
         if
            before
            and before.captor == captor.id
            and before.x == peasant.x
            and before.z == peasant.z
            and not can_leave_capture(peasant, captor)
         then
            c3.command.delete { entity_ids = { peasant.id } }
            c3.report("worker-denied", { worker = peasant.id, captor = captor.id })
            continue
         end
         cornered[peasant.id] = { captor = captor.id, x = peasant.x, z = peasant.z }
      end
      local resting = sheltered[peasant.id]
      if owner == SHELTER and resting then
         if resting.delivery and peasant.extracting then
            resting.worked = true
         end
         if
            resting.delivery
            and resting.worked
            and world.distance(peasant, resting.delivery) <= c3.data.rules.protection_radius
         then
            units.release(peasant.id)
            sheltered[peasant.id] = nil
            continue
         end
         if
            nearest_rider(raid, peasant, 1, RAID_REACH)
            or nearest_rider(captors, peasant, 1, RAID_REACH)
         then
            resting.quiet = nil
         elseif
            nearest_rider(raid, resting.origin, 1, RAID_REACH)
            or nearest_rider(captors, resting.origin, 1, RAID_REACH)
         then
            resting.quiet = nil
            if not peasant.order then
               at_shelter[#at_shelter + 1] = peasant
            end
         else
            local quiet = resting.quiet or world.seconds
            resting.quiet = quiet
            if
               world.seconds - quiet >= QUIET_SECONDS
               and world.seconds - resting.since >= SHELTER_LEAST
            then
               units.release(peasant.id)
               sheltered[peasant.id] = nil
            end
         end
         -- A mounted raid can follow the workers to their first refuge.
         -- Let them finish walking, then look for another way out.
         local order = peasant.order
         if resting.quiet == nil and (not order or order.kind ~= Enums.UnitOrderKind.Move) then
            local pursuer = (if resting.delivery then captor else nil)
               or nearest_rider(raid, peasant, RAID_RIDERS)
            if pursuer then
               local point = shelter(peasant, pursuer, raid, captors, true)
               if point then
                  c3.command.move { unit_ids = { peasant.id }, to = vec.xz(point.x, point.z) }
                  if resting.delivery then
                     resting.origin = { x = peasant.x, z = peasant.z }
                  end
                  resting.since, resting.delivery, resting.worked = world.seconds, nil, nil
                  moved += 1
               end
            end
         end
         continue
      end
      local order = peasant.order
      local escape: Point? = nil
      if town_lost and fact and fact.capturable then
         local group = nearest_rider(captors, peasant, RAID_RIDERS, RAID_REACH)
         if group and screened(peasant, group) then
            local ours, theirs = intel.forces(peasant, RAID_REACH)
            if theirs > ours then
               local refuges = sites or guarded_mines()
               sites = refuges
               escape = refuge(peasant, group, refuges)
            end
         end
      end
      -- A single visible captor can take a worker. Other riders still
      -- have to form a group before the worker leaves its patch.
      if
         not captor
         and not escape
         and (owner ~= nil or order and order.kind ~= Enums.UnitOrderKind.Gather)
      then
         continue
      end
      local rider = captor or nearest_rider(raid, peasant, RAID_RIDERS)
      local point = escape
         or (if captor then protected_exit(peasant, captor, captors) else nil)
         or (if rider then shelter(peasant, rider, raid, captors, captor ~= nil) else nil)
      if
         point and units.claim(SHELTER, if captor or escape then "guard" else "economy", peasant.id)
      then
         sheltered[peasant.id] =
            { origin = { x = peasant.x, z = peasant.z }, since = world.seconds }
         c3.command.move { unit_ids = { peasant.id }, to = vec.xz(point.x, point.z) }
         moved += 1
      end
   end
   for id in sheltered do
      if units.owner(id) ~= SHELTER then
         sheltered[id] = nil
      end
   end
   if moved > 0 then
      c3.report("worker-withdrawal", { moved = moved })
   end
end

type MineContact = { captor: number, distance: number, at: number, evacuating: boolean }
local mine_contacts: { [number]: MineContact } = {}

local function mine_captor(host: Entity, at: vector): (number?, number)
   local seen = c3.seen.objects {
      hostile = true,
      visible = true,
      at = at,
      radius = 2 * c3.data.rules.protection_radius,
      nearest = true,
   }
   for index = 1, seen.count do
      -- A row can name a definition the data has no record for (a seen
      -- object of none): it captures nothing. Read as one, it failed the
      -- whole think on every turn.
      local found = c3.data.definitions[seen:definition(index)]
      if found == nil then
         continue
      end
      local object = found.object
      if
         world.playing[seen:owner(index)]
         and object.capture.captures
         and not object.capture.capturable
         and object.medium == Enums.ObjectMedium.Land
         and object.kind ~= Enums.GameplayMovementClassification.Building
      then
         local pos = seen:position(index)
         return seen:id(index), world.distance(host, { x = pos.x, z = pos.z })
      end
   end
   return nil, math.huge
end

function workers.protect()
   withdraw()
   local previous = mine_contacts
   mine_contacts = {}
   if world.economy.peace then
      return
   end
   for _, role in MINE_ROLES do
      for _, host in world.standing(role) do
         local fact, pit = world.fact(host), host.mine
         if not pit or not fact or not fact.capturable then
            continue
         end
         local at = vec.xz(host.x, host.z)
         local captor, distance = mine_captor(host, at)
         if not captor or guarded(at) then
            continue
         end
         local prior = previous[host.id]
         local following = prior ~= nil and prior.captor == captor
         local in_reach = distance < c3.data.rules.capture_radius
         local evacuating = in_reach
         if following and prior then
            local elapsed = world.seconds - prior.at
            local mine = c3.data.definitions[fact.index].object.mine
            if elapsed > 0 and mine then
               -- Waiting one more observation is safe if even the last
               -- miner still has time to leave before the captor arrives.
               local closing = (prior.distance - distance) / elapsed
               local release = math.max(0, pit.occupants - 1) * mine.exit_delay
               evacuating = evacuating
                  or prior.evacuating
                  or closing > 0
                     and distance - closing * (elapsed + release) < c3.data.rules.capture_radius
            end
         end
         mine_contacts[host.id] =
            { captor = captor, distance = distance, at = world.seconds, evacuating = evacuating }
         -- A soldier crossing the rim can pass the mine between capture
         -- checks. Only deny a mine to a captor that stays in reach.
         if
            levels.deny_capture
            and in_reach
            and following
            and prior ~= nil
            and prior.distance < c3.data.rules.capture_radius
            and distance <= prior.distance
         then
            c3.command.delete { entity_ids = { host.id } }
            c3.report(
               "mine-denied",
               { mine = host.id, captor = captor, crew = pit.occupants, distance = distance }
            )
         elseif evacuating and pit.occupants > 0 and (not prior or not prior.evacuating) then
            c3.command.production {
               kind = Enums.ProductionCommandKind.ReleaseMineWorkers,
               host_id = host.id,
               amount = pit.occupants,
            }
            c3.report(
               "mine-evacuated",
               { mine = host.id, captor = captor, crew = pit.occupants, distance = distance }
            )
         end
      end
   end
end

-- The stock of its metal over which an iron or coal mine takes no more
-- hands; the stock doubles, trebles and so on by this many minutes. Gold is
-- always dug.
local MINE_STOCK = 3000
local STOCK_MINUTES = 20
local FRONTIER_MINERS = 2

function workers.digs(metal: C3ResourceKind): boolean
   local stock = MINE_STOCK * (1 + math.floor(world.minutes / STOCK_MINUTES))
   return metal == Resource.Gold or (world.stock[metal] or 0) <= stock
end

local sown = -math.huge
-- The hands follow what the town lacks. While a goal lacks wood or stone
-- and food is not short, a step more of the hands goes to it every so
-- many seconds, up to the most; with plenty of it in stock and no goal
-- lacking it, or short of food, a step comes back. Food sold for wood
-- buys a third of a log a sheaf, at rates that worsen with every sale,
-- and a woodcutter cuts more than that. It starts at the plan's wood
-- minute, or at this one where the plan cuts none.
local NEED_MINUTE = 0
local NEED_STEP = 0.05
local NEED_MOST: { [C3ResourceKind]: number } = { [Resource.Wood] = 0.4, [Resource.Stone] = 0.25 }
local NEED_PLENTY: { [C3ResourceKind]: number } =
   { [Resource.Wood] = 15000, [Resource.Stone] = 10000 }
local FOOD_SPARE = 6000
-- With a crossing to supply, keep the shipyards and the market working
-- even between two purchases. The food reserve still feeds the army first.
local ISLAND_WOOD = 0.45
local ISLAND_STONE = 0.25
local island_crews = false
local needed: { [C3ResourceKind]: number } = { [Resource.Wood] = 0, [Resource.Stone] = 0 }
local weighed = -math.huge
-- And the mines: while food is spare, a step more of the peasants may go
-- down them, up to so much over the plan's share; short of food they come
-- back up. The fields feed far more than a foot army eats, and what the
-- town is short of from the tenth minute on is what the mines dig.
local MINER_STEP = 0.02
local MINER_MORE = 0.2
local FOOD_SHORT = 2500
local mining = 0
local released_at: { [number]: number } = {}
local rationing = false

-- The share of the hands on a resource: the plan's, and what the need adds.
local function share(kind: C3ResourceKind, planned: number): number
   if world.minutes < math.min(opening.plan.wood_minute, NEED_MINUTE) then
      return 0
   end
   local base = if world.minutes >= opening.plan.wood_minute then planned else 0
   return math.min(math.max(base, NEED_MOST[kind]), base + needed[kind])
end

local function weigh()
   if world.seconds - weighed < levels.worker_seconds then
      return
   end
   weighed = world.seconds
   local food = world.stock[Resource.Food] or 0
   local spare = food >= FOOD_SPARE
   workers.spare = spare
   rationing = world.economy.famine
      or (food < (if rationing then FOOD_SHORT else FOOD_SHORT * 0.4) and world.minutes > 3)
   -- A port purchase can briefly spend the surplus. Keep the island's
   -- wood and stone crews at work until the town actually runs short.
   island_crews = opening.apart
      and not world.economy.famine
      and (spare or island_crews and food >= FOOD_SHORT)
   if spare then
      mining = math.min(MINER_MORE, mining + MINER_STEP)
   elseif food < FOOD_SHORT then
      mining = math.max(0, mining - MINER_STEP)
   end
   for kind, most in NEED_MOST do
      local lacking = (plan.lacking[kind] or 0) > 0
      local targets = world.resources[kind]
      if lacking and food >= FOOD_SHORT and targets and #targets > 0 then
         needed[kind] = math.min(most, needed[kind] + NEED_STEP)
      elseif food < FOOD_SHORT or not lacking and (world.stock[kind] or 0) >= NEED_PLENTY[kind] then
         -- The food comes first: short of it, the hands go back.
         needed[kind] = math.max(0, needed[kind] - NEED_STEP)
      end
   end
end

local function ids(list: { Entity }, from: number, to: number): { number }
   local result: { number } = {}
   for index = from, math.min(to, #list) do
      result[#result + 1] = list[index].id
   end
   return result
end

-- Sows the first field a mill's menu offers. A field costs a little gold
-- and feeds everything else, so it does not wait for what a goal before it
-- has reserved.
local function field(host: number, menu: HostOptions)
   for _, entry in menu.options do
      world.learn(entry and entry.definition)
   end
   for _, entry in menu.options do
      local fact = entry and world.fact_of(entry.definition)
      if
         entry
         and fact
         and fact.usage == Enums.ObjectUsage.Field
         and entry.access == Enums.EconomyBlockReason.None
      then
         if not plan.affords(entry.costs) then
            return
         end
         plan.take(entry.costs)
         c3.command.production {
            host_id = host,
            kind = Enums.ProductionCommandKind.Enqueue,
            product = entry.definition,
            amount = 1,
         }
         return
      end
   end
end

local function sow()
   if world.seconds - sown < SOW_SECONDS then
      return
   end
   local mills = world.standing(world.ROLE.mill)
   if #mills == 0 then
      return
   end
   sown = world.seconds
   for _, mill in mills do
      local menu = c3.own.menu(mill.id)
      if menu then
         field(mill.id, menu)
      end
   end
end

-- A new frontier mine starts with hands already nearby, including the builders it has just freed.
local function nearest_hand(host: Entity, lists: { { Entity } }): Entity?
   local nearest, index, list = math.huge, 0, nil :: { Entity }?
   for _, hands in lists do
      for at, hand in hands do
         local far = world.distance(host, hand)
         if far < nearest then
            nearest, index, list = far, at, hands
         end
      end
   end
   return if list then table.remove(list, index) else nil
end

-- The former worksite is still occupied. A worker that has finished fleeing
-- may enter a mine by its refuge without crossing the fighting again.
local function mine_by_shelter(host: Entity, crew: { number }, room: number)
   if #at_shelter == 0 or not claims.secure(host) then
      return
   end
   local to = vec.xz(host.x, host.z)
   for index = #at_shelter, 1, -1 do
      local hand = at_shelter[index]
      if world.distance(hand, host) > WITHDRAW or units.owner(hand.id) ~= SHELTER then
         continue
      end
      local route = c3.query.route(
         vec.xz(hand.x, hand.z),
         to,
         { medium = Enums.ObjectMedium.Land, known_buildings = true }
      )
      if not route.reachable or route.length > WITHDRAW then
         continue
      end
      units.release(hand.id)
      sheltered[hand.id] = nil
      table.remove(at_shelter, index)
      crew[#crew + 1] = hand.id
      if #crew >= room then
         break
      end
   end
end

-- A gather order at a standing mine reserves a seat. The new
-- crew needs that reservation before its orders appear on the next turn.
local crew_at = -math.huge
local joining: { [number]: boolean } = {}
local mines: { [number]: boolean } = {}

function workers.available(): { Entity }
   if crew_at ~= world.seconds then
      crew_at = world.seconds
      table.clear(joining)
      table.clear(mines)
      for _, role in MINE_ROLES do
         for _, host in world.standing(role) do
            mines[host.id] = true
         end
      end
   end
   local hands: { Entity } = {}
   for _, hand in world.peasants do
      if units.owner(hand.id) ~= nil or joining[hand.id] then
         continue
      end
      local order = hand.order
      if order and order.kind == Enums.UnitOrderKind.Gather and mines[order.target_id] then
         continue
      end
      hands[#hands + 1] = hand
   end
   return hands
end

-- Free hands, then stone, wood and food gatherers, into the mines with room.
local function mine(free: { Entity }, working: { [C3ResourceKind]: { Entity } })
   -- The peasants walking to a mine, by the mine: its room is theirs.
   local walking: { [number]: number } = {}
   for _, peasant in world.peasants do
      local order = peasant.order
      if order and order.kind == Enums.UnitOrderKind.Gather then
         walking[order.target_id] = (walking[order.target_id] or 0) + 1
      end
   end
   local hosts: { Entity }, reserved: { [number]: number } = {}, {}
   local inside, miners = 0, 0
   for _, role in MINE_ROLES do
      for _, host in world.standing(role) do
         local pit = host.mine
         if pit then
            hosts[#hosts + 1] = host
            reserved[host.id] = walking[host.id] or 0
            inside += pit.occupants
            miners += pit.occupants + reserved[host.id]
         end
      end
   end
   -- Hands on the way to a mine still count among the peasants outside.
   local most = math.floor((#world.peasants + inside) * (opening.plan.miner_share + mining))
   local priority: { [number]: number } = {}
   for _, host in hosts do
      local fact = world.fact(host)
      local metal = fact and fact.mine_resource
      priority[host.id] = if metal
         then math.max(plan.lacking[metal] or 0, treasury.shortfall(metal, 60)) + (if metal
               == Resource.Gold
            then 150
            else 0)
         else 0
   end
   table.sort(hosts, function(a, b)
      return if priority[a.id] == priority[b.id]
         then a.id < b.id
         else priority[a.id] > priority[b.id]
   end)
   local available =
      { free, working[Resource.Stone], working[Resource.Wood], working[Resource.Food] }
   for _, host in hosts do
      local pit = host.mine
      if pit == nil then
         continue
      end
      local contact = mine_contacts[host.id]
      if contact and contact.evacuating then
         continue
      end
      local frontier = claims.frontier(host)
      if frontier and not claims.secure(host) then
         continue
      end
      local assigned = pit.occupants + reserved[host.id]
      local first = if frontier then math.max(0, FRONTIER_MINERS - assigned) else 0
      if world.seconds - (released_at[host.id] or -math.huge) < 20 then
         continue
      end
      local fact = world.fact(host)
      local metal = fact and fact.mine_resource
      local floor = if frontier then FRONTIER_MINERS elseif metal == Resource.Gold then 2 else 0
      local target = pit.capacity
      if rationing or (metal and not workers.digs(metal) and priority[host.id] == 0) then
         target = math.min(target, floor)
      elseif miners > most + 3 and priority[host.id] == 0 then
         target = math.max(floor, pit.occupants - (miners - most))
      end
      if pit.occupants > target then
         local amount = math.min(4, pit.occupants - target)
         miners -= amount
         released_at[host.id] = world.seconds
         c3.command.production {
            kind = Enums.ProductionCommandKind.ReleaseMineWorkers,
            host_id = host.id,
            amount = amount,
         }
         c3.report(
            "mine-rebalanced",
            { mine = host.id, released = amount, reason = if rationing then "food" else "surplus" }
         )
         continue
      end
      local room = math.min(target - assigned, math.max(first, most - miners))
      if room > 0 then
         local crew: { number } = {}
         mine_by_shelter(host, crew, room)
         while #crew < room do
            local hand = if #crew < first or opening.apart
               then nearest_hand(host, available)
               else table.remove(free) or table.remove(working[Resource.Stone]) or table.remove(
                  working[Resource.Wood]
               ) or table.remove(working[Resource.Food])
            if hand == nil then
               break
            end
            crew[#crew + 1] = hand.id
         end
         if #crew > 0 then
            for _, id in crew do
               joining[id] = true
            end
            c3.command.gather { unit_ids = crew, target_id = host.id }
         end
         miners += #crew
      end
   end
end

local function field_room(patch: Entity, hands: number): number
   return patch.objects * (slots[Resource.Food] or 0) - hands
end

function workers.fields_full(mills: { Entity }): boolean
   local fields = world.resources[Resource.Food]
   if fields == nil then
      return false
   end
   local sown = false
   for _, patch in fields do
      for _, mill in mills do
         if world.distance(patch, mill) <= c3.engine.mill_field_reach then
            if field_room(patch, patch.gatherers) > 0 then
               return false
            end
            sown = true
            break
         end
      end
   end
   return sown
end

-- Occupancy comes from live gather orders. Reserve each place immediately so
-- the resource-share and overflow passes cannot both promise the same place.
type District = { hands: number, places: number, delivery: Entity }
type Site = { patch: Entity, room: number, capacity: number, distance: number, district: District }
type Sites = { [C3ResourceKind]: { Site } }

local function worksites(): Sites
   local sites: Sites = {}
   for _, kind in KINDS do
      local list: { Site } = {}
      local districts: { [number]: District } = {}
      local deliveries: { number } = if kind == Resource.Food
         then { world.ROLE.mill }
         else { world.ROLE.center, world.ROLE.store }
      for _, patch in (world.resources[kind] or {}) :: { Entity } do
         local capacity = patch.objects * (slots[kind] or 0)
         if capacity > 0 then
            local nearest: Entity?, distance = nil, math.huge
            for _, role in deliveries do
               for _, host in world.standing(role) do
                  local walk = world.distance(host, patch)
                  if walk < distance then
                     nearest, distance = host, walk
                  end
               end
            end
            if not nearest then
               continue
            end
            local district = districts[nearest.id]
            if not district then
               district = { hands = 0, places = 0, delivery = nearest }
               districts[nearest.id] = district
            end
            district.hands += patch.gatherers
            district.places += capacity
            table.insert(list, {
               patch = patch,
               capacity = capacity,
               room = capacity - patch.gatherers,
               distance = distance,
               district = district,
            })
         end
      end
      sites[kind] = list
   end
   return sites
end

local function assign(
   free: { Entity },
   at: number,
   short: number,
   sites: { Site },
   kind: C3ResourceKind
): number
   while at <= #free and short > 0 do
      local best: Site?, least = nil, math.huge
      for _, site in sites do
         if site.room <= 0 then
            continue
         end
         local load = site.district.hands / site.district.places + 1 - site.room / site.capacity
         local walk = site.distance + world.distance(free[at], site.patch)
         local cost = load + walk / 100
         if cost < least then
            best, least = site, cost
         end
      end
      local site = best
      if not site then
         break
      end
      local crew = math.min(
         #free - at + 1,
         short,
         site.room,
         math.max(1, math.ceil(site.capacity / 4)),
         COMMAND_UNITS
      )
      c3.command.gather { unit_ids = ids(free, at, at + crew - 1), patch = site.patch.id }
      at += crew
      short -= crew
      site.room -= crew
      site.district.hands += crew
   end
   return at
end

-- Work behind the refuge has two legs. The patch and the protected drop-off
-- must both lie away from the ground the worker fled; when no local site fits,
-- a stranded worker may step inward to a nearby garrisoned town drop-off.
local function sheltered_jobs(sites: Sites)
   if #at_shelter == 0 then
      return
   end
   local function clear_walk(from: vector, to: vector): boolean
      local route =
         c3.query.route(from, to, { medium = Enums.ObjectMedium.Land, known_buildings = true })
      return route.reachable
         and route.danger == 0
         and route.length <= math.max(WITHDRAW * 2, vector.magnitude(to - from) * 1.5)
   end
   local deliveries: { [number]: boolean } = {}
   local garrisoned: { [number]: boolean } = {}
   local jobs: { Site } = {}
   for _, kind in KINDS do
      for _, site in sites[kind] do
         local patch = site.patch
         if
            site.room <= 0
            or not patch.visible
            or nearest_rider(refuge_raiders, patch, 1)
            or nearest_rider(refuge_captors, patch, 1)
         then
            continue
         end
         local host = site.district.delivery
         local to = vec.xz(host.x, host.z)
         if deliveries[host.id] == nil then
            deliveries[host.id] = guarded(to)
            garrisoned[host.id] = deliveries[host.id]
               and guarded(to, true)
               and not nearest_rider(refuge_raiders, host, 1)
               and not nearest_rider(refuge_captors, host, 1)
         end
         if deliveries[host.id] and clear_walk(vec.xz(patch.x, patch.z), to) then
            jobs[#jobs + 1] = site
         end
      end
   end
   if #jobs == 0 then
      return
   end
   local map = c3.map
   local routed: { [number]: { [number]: boolean } } = {}
   local function reachable(cell: number, from: vector, patch: Entity, at: vector): boolean
      local row = routed[cell]
      if not row then
         row = {}
         routed[cell] = row
      end
      local clear = row[patch.id]
      if clear == nil then
         clear = clear_walk(from, at)
         row[patch.id] = clear
      end
      return clear
   end
   local hired = 0
   for _, hand in at_shelter do
      local resting = sheltered[hand.id]
      if not resting then
         continue
      end
      local from = vec.xz(hand.x, hand.z)
      local back = vec.xz(resting.origin.x, resting.origin.z) - from
      local cell = math.floor((hand.z - map.origin.z) / map.cell_size) * map.columns
         + math.floor((hand.x - map.origin.x) / map.cell_size)
      local best: Site?, least = nil, WITHDRAW * 2
      for _, site in jobs do
         if site.room <= 0 then
            continue
         end
         local patch, host = site.patch, site.district.delivery
         local at, to = vec.xz(patch.x, patch.z), vec.xz(host.x, host.z)
         local gap = vector.magnitude(at - from)
         if
            gap < least
            and vector.dot(at - from, back) <= 0
            and vector.dot(to - from, back) <= 0
            and reachable(cell, from, patch, at)
         then
            best, least = site, gap
         end
      end
      if not best and world.seconds - resting.since >= QUIET_SECONDS * 2 then
         local home_distance = world.distance(hand, world.home)
         least = WITHDRAW * 3.5
         for _, site in jobs do
            if site.room <= 0 then
               continue
            end
            local patch, host = site.patch, site.district.delivery
            if not garrisoned[host.id] then
               continue
            end
            local at, to = vec.xz(patch.x, patch.z), vec.xz(host.x, host.z)
            local gap = vector.magnitude(at - from)
            if
               gap >= WITHDRAW * 2
               and gap < least
               and vector.dot(at - from, back) <= 0
               and vector.dot(to - from, back) <= 0
               and world.distance(patch, world.home) < home_distance
               and world.distance(host, world.home) < home_distance
               and reachable(cell, from, patch, at)
            then
               best, least = site, gap
            end
         end
      end
      if best then
         c3.command.gather { unit_ids = { hand.id }, patch = best.patch.id }
         resting.delivery, resting.worked = best.district.delivery, nil
         best.room -= 1
         best.district.hands += 1
         hired += 1
         if hired == SHIFT then
            break
         end
      end
   end
end

function workers.think()
   sow()
   local sites = worksites()
   local free: { Entity } = {}
   local working: { [C3ResourceKind]: { Entity } } =
      { [Resource.Food] = {}, [Resource.Wood] = {}, [Resource.Stone] = {} }
   local recalled = 0
   for _, peasant in workers.available() do
      local order = peasant.order
      if order == nil then
         free[#free + 1] = peasant
      elseif
         peasant.gathered ~= nil
         and recalled < SHIFT
         and not world.near(peasant, FAR_SLACK)
      then
         -- A hand at work far from the town (a captured one, or one whose
         -- patch was the nearest known) comes to work by it.
         recalled += 1
         free[#free + 1] = peasant
      elseif peasant.gathered ~= nil then
         local gatherers = working[peasant.gathered]
         if gatherers then
            table.insert(gatherers, peasant)
         end
      end
   end
   -- On takeover or after trees are depleted, relieve hands still seeking
   -- a place at an overcrowded patch. Leave active extractors on their job.
   for _, kind in KINDS do
      local list = working[kind]
      for _, site in sites[kind] do
         if site.room >= 0 or recalled >= SHIFT then
            continue
         end
         for i = #list, 1, -1 do
            local hand = list[i]
            if not hand.extracting and world.distance(hand, site.patch) <= c3.map.cell_size * 2 then
               table.insert(free, table.remove(list, i) :: Entity)
               recalled += 1
               site.room += 1
               if site.room >= 0 or recalled >= SHIFT then
                  break
               end
            end
         end
      end
   end
   weigh()
   mine(free, working)

   local hands = #free
      + #working[Resource.Food]
      + #working[Resource.Wood]
      + #working[Resource.Stone]
   workers.wood, workers.stone =
      share(Resource.Wood, opening.plan.wood_share), share(Resource.Stone, opening.plan.stone_share)
   if island_crews and world.built(world.ROLE.mill) > 0 then
      workers.wood = math.max(workers.wood, ISLAND_WOOD)
      workers.stone = math.max(workers.stone, ISLAND_STONE)
   end
   local wood = math.floor(hands * workers.wood)
   local stone = math.floor(hands * workers.stone)
   local fields = world.resources[Resource.Food]
   -- Until the first fields are grown the hands cut wood.
   if fields == nil or #fields == 0 then
      wood, stone = hands - stone, stone
   end
   local share: { [C3ResourceKind]: number } = {
      [Resource.Food] = hands - wood - stone,
      [Resource.Wood] = wood,
      [Resource.Stone] = stone,
   }

   -- A resource with more hands than its share gives a few to the others.
   for _, kind in KINDS do
      local over = #working[kind] - share[kind]
      for index = 1, math.min(SHIFT, over) do
         free[#free + 1] = working[kind][index]
      end
   end
   local at = 1
   for _, kind in KINDS do
      local before = at
      local short = math.min(#free - at + 1, share[kind] - #working[kind])
      at = assign(free, at, short, sites[kind], kind)
      workers.short_sites[kind] = math.max(0, short - (at - before))
   end
   for _, kind in KINDS do
      at = assign(free, at, #free - at + 1, sites[kind], kind)
   end
   sheltered_jobs(sites)
end

return workers
