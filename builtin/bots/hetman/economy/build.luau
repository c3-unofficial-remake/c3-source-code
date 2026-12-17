--!strict
-- SPDX-License-Identifier: GPL-3.0-or-later WITH LicenseRef-C3-Exception
-- Copyright (C) C3 contributors

-- Buildings: what the town wants next, where it goes and who builds it.
-- One new site is placed at a time; every site keeps hands until it stands.
local Enums = require "@lib/enums"
local vec = require "@lib/vec"
local Resource = Enums.ResourceKind
local world = require "@pkg/world"
local grid = require "@pkg/grid"
type Point = world.Point
type Entity = world.Entity
local units = require "@pkg/units"
local plan = require "@pkg/plan"
local levels = require "@pkg/levels"
local opening = require "@pkg/opening"
local claims = require "@pkg/economy/claims"
local workers = require "@pkg/economy/workers"
local market = require "@pkg/economy/market"
local intel = require "@pkg/war/intel"
local picture = require "@pkg/war/picture"
local scars = require "@pkg/war/scars"
local ports = require "@pkg/naval/ports"
local settlements = require "@pkg/economy/settlements"
local age = require "@pkg/economy/age"
local ships = require "@pkg/naval/ships"

local build = {
   -- The kinds of mine a free deposit waits for: a mine is deepened only
   -- when none does (economy/research.luau).
   open = 0,
}

local ROLE = world.ROLE
-- What each mine digs.
local ORE = {
   [ROLE.gold_mine] = Resource.Gold,
   [ROLE.iron_mine] = Resource.Iron,
   [ROLE.coal_mine] = Resource.Coal,
}
local MINE_ROLES = { ROLE.gold_mine, ROLE.iron_mine, ROLE.coal_mine }
-- Room kept free under the housing limit, and how long a placed site may
-- take to appear.
local HOUSING_ROOM = 20
-- The room kept grows with the town, a share of its population, and so many
-- houses go up at once.
local HOUSING_SHARE = 0.15
local HOUSES_AT_ONCE = 4
local APPEAR_SECONDS = 40
-- A site other than a town centre gets a hand for so many seconds of its
-- building time, between the least and the most: an academy that six hands
-- build keeps the diplomatic centre waiting.
local HAND_SECONDS = 25
local LEAST_HANDS = 3
local MOST_HANDS = 12
-- How many times over the budget pays a building that is built only from
-- what is spare, and the gold or wood from which a plan's step is such a
-- building too: a building's price climbs steeply with each one more of
-- it, and a price kept back for minutes starves everything after it.
local SPARE_TIMES = 1.2
local DEAR_GOLD = 4000
local DEAR_WOOD = 8000
-- The food in stock from which the market buys toward such a step: under
-- the stock over which the market sells food for gold, so the step's
-- price is bought before the mercenaries' gold.
local SPARE_BANK = 4000
-- The prices kept at once for roles that cannot be placed yet.
local KEPT = 2
-- The mines over the plan's: from this minute, and no more of a kind
-- than these.
local MINES_MINUTE = 4
local MINES_MOST = {
   [ROLE.gold_mine] = levels.gold_mines,
   [ROLE.iron_mine] = levels.iron_mines,
   [ROLE.coal_mine] = levels.coal_mines,
}
-- The price growth, in percent, up to which a country's barracks are cheap.
local CHEAP_GROWTH = 300
-- The food a peasant's worth of town pays for a line over the plan's, at
-- the market's rates: one that costs more than the peasants times this is
-- not asked for.
local LINE_FOOD = 450
-- How far from home a site goes, how far once nothing nearer is free,
-- and the points asked for.
local SPOT_REACH = 48
local MATURE_WORKFORCE_SHARE = 0.8
local EXPANSION_REACH = 32
local EXPANSION_ROLES = { ROLE.barracks18, ROLE.barracks, ROLE.stable, ROLE.diplomacy, ROLE.depot }
local SPOT_FAR = 96
local SPOTS = 16
-- Pages of build points asked past the nearest when they all lie on scars.
local SCARRED_PAGES = 3
local MILL_REACH = 24
local MILL_ROUTE = 32
local MILL_LIMIT = 5
-- How far from a mill the ground it sows reaches, the shares of it a
-- mill's site is asked to have free, the most first, and the points asked
-- for a building that keeps off that ground.
local MILL_GROUND = c3.engine.mill_field_reach
local MILL_SHARES = { 1, 0.8 }
local FIRST_MILL_SHARES = { 1, 0.8, 0.6 }
local MILL_EDGE = MILL_GROUND * math.sqrt(0.5)
local MILL_SAMPLES = { -MILL_EDGE, 0, MILL_EDGE }
local MILL_UNSEEN = 6
local MILL_CLEARANCE_COST = 30
-- A mill's ground on scars (war/scars) is weighed this much worse: its
-- fields are worked by the peasants a raid killed there.
local MILL_SCARRED_COST = 100
local SPOTS_BY_MILLS = 48
-- A wood or stone crew carries to the nearest storehouse or town centre.
-- Group neighbouring patches into a single delivery site.
local STORE_REACH = 18
local STORE_SURVEY_SECONDS = 20
local store_surveyed = -math.huge
local store_district: Point?
-- Give a newly standing mill time for its first fields to grow.
local MILL_SECONDS = 90
local milled, milled_at = 0, -math.huge
local last_barracks: number?
-- How near the place it was asked for a new site of the role is the one
-- asked for.
local SAME_SITE = 12

type Project = {
   role: number,
   wanted: number,
   x: number,
   z: number,
   request: number,
   at: number,
   had: number,
}

local retry_at: { [string]: number } = {}
local project: Project?
-- What this think chose to place, until build.place places it.
local wanted_now: {
   role: number,
   definition: string?,
   command: string?,
   ore: claims.Claim?,
   held: boolean,
   district: Point?,
}?
-- When a role last found no place or had its place refused, and the
-- seconds before it is tried again.
local failed: { [number]: number } = {}
local RETRY_SECONDS = 20
local SITE_RETRY_SECONDS = 60
-- A site refused for what the fog hides (C3ConstructionPlacementResult
-- Blocked, which the bot API has no enum for) is refused again at every
-- point near it: the builders never walk there, so the fog never lifts.
-- The ground this near it cools as one, for longer than a single point.
local BLOCKED = 12
local BLOCKED_REACH = 16
local BLOCKED_SECONDS = 300
local blocked: { { x: number, z: number, till: number } } = {}

local function cooling(point: Point): boolean
   for index = #blocked, 1, -1 do
      local area = blocked[index]
      if world.seconds >= area.till then
         table.remove(blocked, index)
      elseif world.distance(point, area) < BLOCKED_REACH then
         return true
      end
   end
   return world.seconds < (retry_at[point.x .. "," .. point.z] or 0)
end

function build.survey()
   settlements.survey(cooling)
end

-- In peace claim the frontier first, before the other town reaches it.
local function deposit(role: number, mature: boolean): claims.Claim?
   if not mature and world.count(role) >= MINES_MOST[role] then
      return nil
   end
   local best: claims.Claim?, nearest = nil, math.huge
   local ores: { claims.Claim } = claims.buildable[ORE[role]] or {}
   for _, ore in ores do
      local span = world.reach(ore)
      if world.economy.peace and not claims.frontier(ore) then
         span += claims.REACH
      end
      if span < nearest and not cooling(ore) then
         best, nearest = ore, span
      end
   end
   return best
end

local function opening_centres(): number
   return if world.minutes < levels.second_centre_minute then 1 else levels.centres
end

local function hands_of(fact: world.Fact?): number
   if fact == nil then
      return LEAST_HANDS
   end
   if fact.ai_role == ROLE.center then
      return opening.plan.center_hands
   end
   if fact.ai_role == ROLE.barracks18 then
      -- A developed town can finish this long project without tying up its whole workforce.
      return math.clamp(math.floor(#world.peasants * 0.15), MOST_HANDS, 30)
   end
   -- These prerequisites set the first hiring time in a no-peace opening.
   if
      opening.name == "five-thousand"
      and opening.mercenaries
      and levels.mercenaries > 0
      and world.built(ROLE.diplomacy) == 0
      and (
         fact.ai_role == ROLE.smith
         or fact.ai_role == ROLE.barracks
         or fact.ai_role == ROLE.academy
      )
   then
      return MOST_HANDS
   end
   return math.clamp(math.ceil(fact.build_seconds / HAND_SECONDS), LEAST_HANDS, MOST_HANDS)
end

-- The roles wanted, the first first: houses, the plan's steps, then what
-- the town outgrows; the roles that are built only from what is spare;
-- and the lines over the plan's among them, a barracks or a stable.
local function survey_stores()
   if world.seconds - store_surveyed < STORE_SURVEY_SECONDS then
      return
   end
   store_surveyed, store_district = world.seconds, nil
   local patches: { Entity } = {}
   local demand: { [number]: number } = {}
   for _, kind in { Resource.Wood, Resource.Stone } do
      local resources = world.resources[kind]
      if not resources then
         continue
      end
      for _, patch in resources do
         local nearest = math.huge
         for _, role in { ROLE.store, ROLE.center } do
            for _, host in world.standing(role) do
               nearest = math.min(nearest, world.distance(host, patch))
            end
         end
         if nearest > STORE_REACH and world.landmass(patch) == world.landmass(world.home) then
            patches[#patches + 1] = patch
            demand[patch.id] = math.min(nearest, SPOT_REACH)
               * (patch.gatherers + math.min(8, patch.objects))
         end
      end
   end
   -- A patch further than the store's reach weighs nothing for an anchor:
   -- only the cells round it are read.
   local cells = grid.new(STORE_REACH) :: grid.Grid<Entity>
   for _, patch in patches do
      grid.add(cells, patch, patch.x, patch.z)
   end
   local best = 0
   for _, anchor in patches do
      local x, z, score = 0, 0, 0
      for _, cell in grid.near(cells, anchor.x, anchor.z, STORE_REACH) do
         for _, patch in cell.items do
            local weight = demand[patch.id]
               * math.max(0, 1 - world.distance(anchor, patch) / STORE_REACH)
            x += patch.x * weight
            z += patch.z * weight
            score += weight
         end
      end
      if score > best then
         best, store_district = score, { x = x / score, z = z / score }
      end
   end
end

-- Keep room for the recruits that can arrive while the builders raise a
-- house. A large old army occupies housing but does not recruit faster.
local function housing_room(mature: boolean): number
   local room = HOUSING_ROOM + world.economy.population * HOUSING_SHARE
   local house = world.fact_of(world.of_role[ROLE.house])
   if mature and house and house.build_seconds > 0 then
      local function arriving(definition: string): number
         local product = world.fact_of(definition)
         return if product
               and not product.building
               and product.usage ~= Enums.ObjectUsage.Field
               and product.build_seconds > 0
            then house.build_seconds / product.build_seconds
            else 0
      end
      local recruits = 0
      for _, definition in world.endless do
         recruits += arriving(definition)
      end
      for host, products in world.ordered do
         if world.endless[host] then
            continue
         end
         local line = 0
         for definition in products do
            line = math.max(line, arriving(definition))
         end
         recruits += line
      end
      room = math.min(room, HOUSING_ROOM + math.ceil(recruits))
   end
   return math.min(room, opening.limit - world.economy.population)
end

local function wanted(
   another_mill: boolean,
   another_depot: boolean?,
   mature: boolean
): ({ number }, { [number]: boolean }, { number }, { [number]: claims.Claim })
   local roles: { number } = {}
   local spare: { [number]: boolean } = {}
   local another: { number } = {}
   local ores: { [number]: claims.Claim } = {}
   build.open = 0
   for _, role in MINE_ROLES do
      local ore = deposit(role, mature)
      if ore then
         ores[role] = ore
         build.open += 1
      end
   end
   local room = housing_room(mature)
   -- What stands is in the housing already, a town centre's and a
   -- barracks' as a house's. What is being built of them is on its way:
   -- a house raised beside a town centre's site is wood for nothing.
   local coming = 0
   for role, sites in world.sites do
      if mature or role ~= ROLE.house then
         for _, site in sites do
            local fact = world.fact(site)
            coming += if fact then fact.housing else 0
         end
      end
   end
   if
      world.economy.housing + coming - world.economy.population < room
      and world.built(ROLE.center) > 0
      and #world.unfinished(ROLE.house) < HOUSES_AT_ONCE
   then
      roles[#roles + 1] = ROLE.house
   end
   for _, step in opening.plan.steps do
      -- A level that hires no mercenaries raises no diplomatic centre, and
      -- one that keeps no guns no depot; a mine waits for a deposit.
      local played = (step.role ~= ROLE.diplomacy or levels.mercenaries > 0)
         and (step.role ~= ROLE.depot or levels.guns > 0)
      -- Against towers the guns do not wait for their minute.
      local due = step.minute == nil
         or world.minutes >= step.minute
         or step.role == ROLE.depot and intel.towers_seen
      local count = if step.role == ROLE.center
         then math.min(step.count, opening_centres())
         else step.count
      if
         played
         and due
         and world.count(step.role) < count
         and (not ORE[step.role] or ores[step.role])
         and not table.find(roles, step.role)
      then
         roles[#roles + 1] = step.role
      end
   end
   -- What the sea wants where it leads to an enemy (naval/ships.luau).
   for _, role in ships.wanted() do
      if not table.find(roles, role) then
         roles[#roles + 1] = role
      end
   end
   if another_depot and not table.find(roles, ROLE.depot) then
      roles[#roles + 1] = ROLE.depot
   end
   survey_stores()
   if
      store_district
      and #world.unfinished(ROLE.store) == 0
      and not table.find(roles, ROLE.store)
   then
      roles[#roles + 1] = ROLE.store
   end
   -- A lost mine or an unclaimed border in peace can change hands before
   -- a line goes up. Deposits behind the town can wait for the opening.
   if world.minutes >= MINES_MINUTE then
      for _, role in MINE_ROLES do
         local ore = ores[role]
         if ore and #world.unfinished(role) == 0 then
            local at = table.find(roles, role)
            if ore.state == "lost" or world.economy.peace and claims.frontier(ore) then
               if at then
                  table.remove(roles, at)
               end
               table.insert(roles, if roles[1] == ROLE.house then 2 else 1, role)
               break
            elseif not at then
               roles[#roles + 1] = role
            end
         end
      end
   end
   -- When the firing line lacks a volley, work a safe coal deposit near a town centre.
   -- The market can cover the fight while the first shaft is being built.
   local coal = ores[ROLE.coal_mine]
   if
      coal
      and not world.economy.peace
      and world.count(ROLE.coal_mine) == 0
      and world.built(ROLE.mill) > 0
      and world.built(ROLE.barracks) > 0
      and world.near(coal)
   then
      local needed = intel.front_ammunition()
      if needed > (world.stock[Resource.Coal] or 0) then
         local at = table.find(roles, ROLE.coal_mine)
         if at then
            table.remove(roles, at)
         end
         table.insert(roles, if roles[1] == ROLE.house then 2 else 1, ROLE.coal_mine)
      end
   end
   if another_mill and not table.find(roles, ROLE.mill) then
      table.insert(roles, if roles[1] == ROLE.house then 2 else 1, ROLE.mill)
   end
   -- Another barracks once every one is busy, a goal like any other: its
   -- price is kept and what it lacks is bought. A barracks trains for a
   -- fraction of what the town earns, so the barracks are what bounds the
   -- army, and food sold for gold while they are few hires a tenth of the
   -- soldiers they would have trained. How fast the price climbs is the
   -- country's: where each costs five times the one before and takes
   -- gold, the third is dear already, and a dear one is built only from
   -- what is spare; where it is wood and three times, the fifth is.
   -- Where the price climbs slowly, wood and stone pay for more of them
   -- than the level's: a third more.
   local barracks = world.fact_of(world.of_role[ROLE.barracks])
   local cap = levels.barracks
      + (
         if barracks and barracks.growth <= CHEAP_GROWTH then math.floor(levels.barracks / 3) else 0
      )
   local built = world.built(ROLE.barracks)
   -- A barracks that just opened has no visible queue until the next think.
   -- Price the next infantry line alongside the first stable while the old lines are busy.
   local opened = built > 1
      and last_barracks == built - 1
      and world.count(ROLE.stable) == 0
      and table.find(roles, ROLE.stable) ~= nil
      and world.full_since == nil
   last_barracks = built
   if
      built > 0
      and built < cap
      and #world.unfinished(ROLE.barracks) == 0
      and not table.find(roles, ROLE.barracks)
   then
      local queued = world.queued(world.of_role[ROLE.pikeman])
         + world.queued(world.of_role[ROLE.musketeer])
      if queued >= built or opened and queued >= built - 1 then
         roles[#roles + 1] = ROLE.barracks
         another[#another + 1] = ROLE.barracks
      end
   end
   -- Another stable the same way, once every one trains without end: a
   -- stable's price doubles where a barracks' climbs three and five
   -- times, so where the barracks are dear the horse is the line the
   -- town's food can still buy.
   if
      world.built(ROLE.stable) > 0
      and world.count(ROLE.stable) < levels.stables
      and #world.unfinished(ROLE.stable) == 0
      and not table.find(roles, ROLE.stable)
   then
      local busy = true
      for _, host in world.standing(ROLE.stable) do
         busy = busy and world.endless[host.id] ~= nil
      end
      if busy then
         roles[#roles + 1] = ROLE.stable
         another[#another + 1] = ROLE.stable
      end
   end
   -- What an idle bank buys (the plan's lines_most): one more of a role
   -- that trains soldiers when every one it has is busy. Stock that lies
   -- while the lines are full is an army not raised.
   for role, most in opening.plan.lines_most do
      if
         world.built(role) > 0
         and world.count(role) < most
         and #world.unfinished(role) == 0
         and not table.find(roles, role)
      then
         local busy = true
         for _, host in world.standing(role) do
            busy = busy
               and (world.endless[host.id] ~= nil or next(world.ordered[host.id] or {}) ~= nil)
         end
         if busy then
            roles[#roles + 1] = role
            spare[role] = true
         end
      end
   end
   return roles, spare, another, ores
end

local function mill_cell(x: number, z: number): number?
   local map = c3.map
   local column = math.floor((x - map.origin.x) / map.cell_size)
   local row = math.floor((z - map.origin.z) / map.cell_size)
   if column < 0 or column >= map.columns or row < 0 or row >= map.rows then
      return nil
   end
   return row * map.columns + column
end

-- The build query leaves trees out because an ordinary building may clear
-- them. Sowing cannot, so a remembered wood patch counts against the site.
local function mill_ground_cost(point: Point, trees: PatchRows, explored: buffer): number
   local cost = 0
   local reach = MILL_GROUND + c3.map.cell_size
   for index = 1, trees.count do
      local tree = trees:position(index)
      local distance = world.distance(point, { x = tree.x, z = tree.z })
      local overlap = math.clamp((reach - distance) / MILL_GROUND, 0, 1)
      cost += trees:resources(index) * overlap * overlap
   end
   for _, dx in MILL_SAMPLES do
      for _, dz in MILL_SAMPLES do
         local cell = mill_cell(point.x + dx, point.z + dz)
         if cell == nil or buffer.readu8(explored, cell) == 0 then
            cost += MILL_UNSEEN
         end
      end
   end
   return cost
end

local function find_mill_spot(
   definition: number,
   mills: { Entity },
   inner: number,
   reach: number,
   route_limit: number,
   shares: { number },
   explored_only: boolean
): Point?
   local centers: { Point } = { world.home }
   for _, center in world.standing(ROLE.center) do
      if world.distance(center, world.home) > 0 then
         centers[#centers + 1] = center
      end
   end
   local hands_here = workers.available()
   local explored = c3.query.layer "explored"
   local route_options: RouteOptions = { medium = Enums.ObjectMedium.Land, known_buildings = true }
   local candidates: { { point: Point, from: vector, to: vector, from_cell: number, to_cell: number, score: number } } =
      {}
   for _, center in centers do
      local landmass = world.landmass(center)
      local from_cell = mill_cell(center.x, center.z)
      if landmass == 0 or from_cell == nil then
         continue
      end
      local staffed = false
      for _, hand in hands_here do
         if world.distance(hand, center) <= MILL_REACH and world.landmass(hand) == landmass then
            staffed = true
            break
         end
      end
      if not staffed then
         continue
      end
      local from = vec.xz(center.x, center.z)
      local trees = c3.seen.patches {
         kind = Resource.Wood,
         at = from,
         radius = reach + MILL_GROUND + c3.map.cell_size,
      }
      local found: { [string]: boolean } = {}
      for _, share in shares do
         local points = c3.query.build_points {
            definition = definition,
            at = from,
            min_radius = inner,
            max_radius = reach,
            clearance = MILL_GROUND * share,
            landmass = landmass,
            danger = 0,
            limit = SPOTS_BY_MILLS,
         }
         for index = 1, points.count do
            local to = points:position(index)
            local point = { x = to.x, z = to.z }
            local key = point.x .. "," .. point.z
            if cooling(point) or found[key] then
               continue
            end
            local to_cell = mill_cell(to.x, to.z)
            if to_cell == nil or explored_only and buffer.readu8(explored, to_cell) == 0 then
               continue
            end
            local apart = true
            for _, mill in mills do
               if world.distance(point, mill) <= MILL_GROUND then
                  apart = false
                  break
               end
            end
            if not apart then
               continue
            end
            found[key] = true
            local score = mill_ground_cost(point, trees, explored)
               + (1 - share) * MILL_CLEARANCE_COST
               + world.distance(point, center) / reach
               + (if scars.scarred(point) then MILL_SCARRED_COST else 0)
            candidates[#candidates + 1] = {
               point = point,
               from = from,
               to = to,
               from_cell = from_cell,
               to_cell = to_cell,
               score = score,
            }
         end
      end
   end
   table.sort(candidates, function(a, b): boolean
      return a.score < b.score
   end)
   local checked: { [number]: boolean } = {}
   for _, site in candidates do
      local key = site.from_cell * c3.map.columns * c3.map.rows + site.to_cell
      if checked[key] then
         continue
      end
      checked[key] = true
      local route = c3.query.route(site.from, site.to, route_options)
      if route.reachable and route.length <= route_limit and route.danger == 0 then
         return site.point
      end
   end
   return nil
end

local function mill_spot(definition: number): Point?
   local mills = world.standing(ROLE.mill)
   local near = find_mill_spot(definition, mills, 0, MILL_REACH, MILL_ROUTE, MILL_SHARES, true)
   if near then
      return near
   end
   if #mills == 0 then
      -- A town with no room for its first fields can work farther out before its food runs out.
      return find_mill_spot(definition, mills, 0, SPOT_REACH, SPOT_REACH, FIRST_MILL_SHARES, false)
   end
   -- The existing fields are full. Look beyond the occupied town for
   -- explored sowing ground within a safe walk of its workers.
   return find_mill_spot(definition, mills, MILL_REACH, SPOT_REACH, SPOT_REACH, MILL_SHARES, true)
end

-- The nearest point near home where the building fits, as the team knows
-- the ground; a point refused before is passed over, and one on ground
-- where the town lost men lately (war/scars) while another fits. A mill
-- goes by its own place when one is free there. A town built full grows
-- outward.
local function spot(definition: string?, role: number, held: boolean): Point?
   local placed = world.index(definition)
   if placed == nil then
      return nil
   end
   if role == ROLE.mill then
      return mill_spot(placed)
   end
   if role == ROLE.port then
      return ports.site(placed, cooling)
   end
   local function first(filter: BuildPointFilter, kept: { Point }): Point?
      local scarred: Point? = nil
      local asked = filter
      -- When every point of a page that fits lies on scars, the next ones
      -- out are asked, a few pages at most.
      for _ = 1, SCARRED_PAGES do
         local points = c3.query.build_points(asked)
         local furthest = 0
         for index = 1, points.count do
            local at = points:position(index)
            local point = { x = at.x, z = at.z }
            furthest =
               math.max(furthest, math.sqrt((at.x - asked.at.x) ^ 2 + (at.z - asked.at.z) ^ 2))
            local free = not cooling(point)
            for _, mill in kept do
               free = free and world.distance(point, mill) > MILL_GROUND
            end
            if
               free
               and (
                  not held
                  or picture.home(point)
                     and world.safe(point, intel.near(point, EXPANSION_REACH))
               )
            then
               if not scars.scarred(point) then
                  return point
               end
               scarred = scarred or point
            end
         end
         local most = asked.max_radius or SPOT_REACH
         if scarred == nil or points.count < (asked.limit or 0) or furthest + 1 >= most then
            break
         end
         asked = table.clone(asked)
         asked.min_radius = math.floor(furthest) + 1
      end
      return scarred
   end
   local home = vec.xz(world.home.x, world.home.z)
   -- Nothing else goes on the ground a mill sows: the mills that stand,
   -- the ones being built and the one just placed.
   local mills: { Point } = {}
   for _, mill in world.standing(ROLE.mill) do
      mills[#mills + 1] = mill
   end
   for _, mill in world.unfinished(ROLE.mill) do
      mills[#mills + 1] = mill
   end
   if project and project.role == ROLE.mill then
      mills[#mills + 1] = project
   end
   local district = store_district
   -- A point on scars is taken only once the rings round home have none
   -- off them; the storehouse's own scarred point first.
   local scarred: Point? = nil
   if role == ROLE.store and district then
      local reach = STORE_REACH
      for _, delivery in { ROLE.store, ROLE.center } do
         for _, host in world.standing(delivery) do
            reach = math.min(reach, world.distance(host, district) - STORE_REACH / 2)
         end
      end
      local point = if reach > 0
         then first({
            definition = placed,
            at = vec.xz(district.x, district.z),
            max_radius = reach,
            landmass = world.landmass(world.home),
            limit = SPOTS_BY_MILLS,
         }, mills)
         else nil
      if point and not scars.scarred(point) or point == nil and world.built(ROLE.store) > 0 then
         return point
      end
      scarred = point
   end
   local landmass = if held then world.landmass(world.home) else nil
   for _, ring in { { 0, SPOT_REACH }, { SPOT_REACH, SPOT_FAR } } do
      if held and ring[1] > 0 then
         break
      end
      local point = first({
         definition = placed,
         at = home,
         min_radius = ring[1],
         max_radius = ring[2],
         landmass = landmass,
         limit = if #mills > 0 then SPOTS_BY_MILLS else SPOTS,
      }, mills)
      if point and not scars.scarred(point) then
         return point
      end
      scarred = scarred or point
   end
   return scarred
end

local function ids(list: { Entity }): { number }
   local result: { number } = {}
   for index, entity in list do
      result[index] = entity.id
   end
   return result
end

-- The nearest free peasants to a point, claimed for a site.
local function hands(task: string, point: Point, count: number): { Entity }
   local free = workers.available()
   local distance: { [number]: number } = {}
   for _, hand in free do
      local x, z = hand.x - point.x, hand.z - point.z
      distance[hand.id] = x * x + z * z
   end
   table.sort(free, function(a: Entity, b: Entity): boolean
      return distance[a.id] < distance[b.id]
   end)
   local taken: { Entity } = {}
   for index = 1, math.min(count, #free) do
      if units.claim(task, "economy", free[index].id) then
         taken[#taken + 1] = free[index]
      end
   end
   return taken
end

-- The construction option of a role on a builder's menu, with what it
-- still needs built first resolved to that building's option; and the
-- role's own option, when what it needs is being built.
local function option(
   role: number,
   by_role: { [number]: ObjectOption },
   by_definition: { [string]: ObjectOption }
): (ObjectOption?, ObjectOption?)
   local found: ObjectOption? = by_role[role]
   for _ = 1, 6 do
      if found == nil or found.access ~= Enums.EconomyBlockReason.MissingBuilding then
         break
      end
      local missing: ObjectOption?
      for _, required in found.required_buildings do
         local prerequisite = required and by_definition[required]
         local required_role = required and prerequisite and world.role_of(required)
         if required_role and world.count(required_role) == 0 then
            missing = missing or prerequisite
         end
      end
      if missing == nil then
         return nil, found
      end
      found = missing
   end
   return found
end

-- What an option costs in food, at what the market sells food for and
-- sells the option's resources at; nothing for none.
local function worth(chosen: ObjectOption?): number
   local food = world.economy.sell[(Resource.Food :: any) + 1] or 0
   if chosen == nil or food <= 0 then
      return 0
   end
   local sum = 0
   for _, cost in chosen.costs :: { Cost } do
      sum += cost.amount * (if cost.kind == Resource.Food
         then 1
         else (world.economy.buy[(cost.kind :: any) + 1] or 0) / food)
   end
   return sum
end

-- What an option costs, every resource together; nothing for none.
local function total(chosen: ObjectOption?, waiting: ObjectOption?): number
   local one = chosen or waiting
   local sum = 0
   for _, cost in (if one then one.costs else {}) :: { Cost } do
      sum += cost.amount
   end
   return sum
end

function build.mature_economy(): boolean
   return #world.peasants + world.miners >= levels.peasants * MATURE_WORKFORCE_SHARE
      and world.built(ROLE.center) >= 2
      and (world.stock[Resource.Food] or 0) >= SPARE_BANK
end

-- Compare actual stock: a market price for materials already in the bank
-- can disqualify the only alternative to an expensive Austrian barracks.
local function expansion(by_role: { [number]: ObjectOption }): number?
   if world.full_since ~= nil then
      return nil
   end
   local hold, threat = intel.forces(world.home, EXPANSION_REACH)
   if threat > hold then
      return nil
   end
   local best: number?, least = nil, math.huge
   -- A new host must stand and train before its line expands again.
   -- Other fully occupied production lines can grow in the meantime.
   for _, role in EXPANSION_ROLES do
      local hosts, offer = world.standing(role), by_role[role]
      if
         #hosts == 0
         or #world.unfinished(role) > 0
         or not offer
         or (offer.access ~= Enums.EconomyBlockReason.None and offer.access ~= Enums.EconomyBlockReason.InsufficientResources)
         or not (plan.affords(offer.costs, SPARE_TIMES) or market.fund_building(
            offer.costs,
            SPARE_TIMES,
            opening.plan.mercenary_gold
         ))
         or world.seconds - (failed[role] or -math.huge) < RETRY_SECONDS
      then
         continue
      end
      local busy = true
      for _, host in hosts do
         local product = world.fact_of(world.endless[host.id] or next(world.ordered[host.id] or {}))
         if
            not product
            or not plan.affords(product.base_costs)
            or not picture.home(host)
            or not world.safe(host, intel.near(host, EXPANSION_REACH), host.id)
         then
            busy = false
            break
         end
      end
      if not busy then
         continue
      end
      -- Another host adds one line to those already working. Compare the
      -- share of the stock it costs to the proportional increase in output.
      local share = 0
      for _, cost in offer.costs do
         if cost then
            share = math.max(share, cost.amount / math.max(1, plan.budget[cost.kind] or 0))
         end
      end
      local price = share * #hosts
      if price < least then
         best, least = role, price
      end
   end
   return best
end

function build.think(another_depot: boolean?)
   for at, till in retry_at do
      if world.seconds >= till then
         retry_at[at] = nil
      end
   end
   local placed = project
   if placed then
      local rejected, placement = world.refused(placed.request)
      if rejected then
         retry_at[placed.x .. "," .. placed.z] = world.seconds + SITE_RETRY_SECONDS
         if placement == BLOCKED then
            blocked[#blocked + 1] =
               { x = placed.x, z = placed.z, till = world.seconds + BLOCKED_SECONDS }
         end
         failed[placed.wanted] = world.seconds
      end
      if rejected or world.seconds - placed.at > APPEAR_SECONDS then
         units.release_all "build:new"
         project = nil
      elseif world.count(placed.role) > placed.had then
         -- The site is there: the crew that placed it is its own from here
         -- on, and builds it to the end. Freed instead, the builders were
         -- the nearest free hands to the next site and left this one.
         local site: Entity?, nearest = nil, SAME_SITE
         for _, candidate in world.unfinished(placed.role) do
            local far = world.distance(candidate, placed)
            if far <= nearest then
               site, nearest = candidate, far
            end
         end
         for _, peasant in units.of("build:new", world.peasants) do
            units.release(peasant.id)
            if site then
               units.claim("build:" .. site.id, "economy", peasant.id)
            end
         end
         project = nil
      end
   end

   -- Every site keeps its hands; a site that stands gives them back.
   local crews: { [string]: number } = {}
   for _, peasant in world.peasants do
      local task = units.owner(peasant.id)
      if task then
         crews[task] = (crews[task] or 0) + 1
      end
   end
   local standing: { [string]: boolean } = {}
   for site_role, sites in world.sites do
      for _, site in sites do
         local task = "build:" .. site.id
         standing[task] = true
         if ORE[site_role] and not claims.secure(site) then
            continue
         end
         if
            site_role == ROLE.center
            and world.built(ROLE.center) > 0
            and settlements.exposed(site)
         then
            local crew = units.of(task, world.peasants)
            if #crew > 0 then
               c3.command.move { unit_ids = ids(crew), to = vec.xz(world.home.x, world.home.z) }
               units.release_all(task)
            end
            continue
         end
         -- A wall is built by its own crew (economy/walls): a crew for each
         -- of its pieces took most of the town's hands off its work.
         local found = c3.data.definitions[site.definition]
         local usage = found and found.object.usage
         if usage == Enums.ObjectUsage.WeakWall or usage == Enums.ObjectUsage.HardWall then
            continue
         end
         local short = hands_of(world.fact(site)) - (crews[task] or 0)
         if short > 0 then
            local more = hands(task, site, short)
            if #more > 0 then
               c3.command.construct {
                  builder_ids = ids(more),
                  definition = site.definition,
                  existing_id = site.id,
               }
            end
         end
      end
   end
   for _, peasant in world.peasants do
      local task = units.owner(peasant.id)
      if
         task
         and string.sub(task, 1, 6) == "build:"
         and not standing[task]
         and task ~= "build:new"
      then
         units.release(peasant.id)
      end
   end

   local builder = world.peasants[1]
   local menu = builder and c3.own.menu(builder.id, true)
   if menu == nil then
      return
   end
   local by_definition: { [string]: ObjectOption }, by_role: { [number]: ObjectOption } = {}, {}
   for _, entry in menu.options do
      local definition = entry and entry.definition
      if entry and definition then
         by_definition[definition] = entry
         local role = world.role_of(definition)
         if role and not by_role[role] then
            by_role[role] = entry
         end
      end
   end
   -- The first wanted roles keep their price from the goals after them,
   -- whether they wait for the price or for what they need built; the
   -- first that can be placed now is placed, one a think. Only so many
   -- prices are kept: the whole town's kept at once leaves the research
   -- and the lines nothing.
   local kept = 0
   local placing = project == nil
   local mills = world.standing(ROLE.mill)
   if #mills ~= milled then
      milled, milled_at = #mills, world.seconds
   end
   local no_mill_site = #world.unfinished(ROLE.mill) == 0
   local mature = levels.late_share > 0 and build.mature_economy()
   local another_mill = #mills > 0
      and #mills < levels.mills
      and (mature or #mills < MILL_LIMIT or (workers.short_sites[Resource.Food] or 0) > 0)
      and no_mill_site
      and world.minutes >= opening.plan.second_mill_minute
      and world.seconds - milled_at >= MILL_SECONDS
      and (workers.fields_full(mills) or (workers.short_sites[Resource.Food] or 0) > 0)
   local first_mill = #mills == 0 and no_mill_site
   local roles, spare, another, ores = wanted(another_mill, another_depot, mature)
   local house_offer = by_role[ROLE.house]
   local housing_due = placing
      and roles[1] == ROLE.house
      and house_offer ~= nil
      and house_offer.access == Enums.EconomyBlockReason.None
      and world.seconds - (failed[ROLE.house] or -math.huge) >= RETRY_SECONDS
      and plan.draw_capital(house_offer.costs)
   local project_name = if placing and not housing_due then age.project() else nil
   local age_offer = project_name and by_definition[project_name]
   local age_role = project_name and world.role_of(project_name)
   if
      age_offer
      and age_role
      and world.seconds - (failed[age_role] or -math.huge) >= RETRY_SECONDS
   then
      if
         age_offer.access == Enums.EconomyBlockReason.None and plan.draw_capital(age_offer.costs)
      then
         wanted_now = {
            role = age_role,
            definition = age_offer.definition,
            command = age_offer.command_definition,
            held = true,
         }
         return
      end
      if
         age_offer.access == Enums.EconomyBlockReason.None
         or age_offer.access == Enums.EconomyBlockReason.InsufficientResources
      then
         plan.lack(age_offer.costs, 1, project_name)
         plan.take(age_offer.costs)
         kept += 1
      end
   end
   local center = by_role[ROLE.center]
   -- The age project's price is taken from the plan above, so a new centre
   -- goes ahead only on what is left; holding it back while the project
   -- saves left a slow town without another centre.
   local district = if placing and not housing_due then settlements.ready(center) else nil
   if district and center then
      wanted_now = {
         role = ROLE.center,
         definition = center.definition,
         command = center.command_definition,
         held = true,
         district = district,
      }
      return
   end
   for _, extra in another do
      -- A line over the plan's takes its turn by its price: before the
      -- first of the plan's steps that costs more than it. Behind a
      -- stable that waits minutes for its wood, a barracks that costs a
      -- quarter of it and trains twice the soldiers is not built at all.
      local line, behind = option(extra, by_role, by_definition)
      local own = total(line, behind)
      local last = table.find(roles, extra) or 0
      -- And only at a price the town bears: each costs several times the
      -- one before, and the last ones cost the food of half a game sold
      -- for wood at the market's worst rates, for a twentieth more army.
      if worth(line or behind) > #world.peasants * LINE_FOOD then
         table.remove(roles, last)
         last = 0
      end
      for index = 1, last - 1 do
         if
            own > 0
            and roles[index] ~= ROLE.house
            and total(option(roles[index], by_role, by_definition)) > own
         then
            table.remove(roles, last)
            table.insert(roles, index, extra)
            break
         end
      end
   end
   local extra = if mature and placing then expansion(by_role) else nil
   if extra then
      local at = table.find(roles, extra)
      if at then
         table.remove(roles, at)
      end
      local index = 1
      while roles[index] == ROLE.house or roles[index] == ROLE.mill do
         index += 1
      end
      table.insert(roles, index, extra)
      spare[extra] = true
   end
   for _, role in roles do
      local chosen, waiting = option(role, by_role, by_definition)
      local planned = chosen or waiting
      local definition = planned and planned.definition
      if
         definition
         and world.role_of(definition) == ROLE.mill
         and not (first_mill or another_mill)
      then
         continue
      end
      local dear, golden = false, false
      local costs: { Cost } = if chosen then chosen.costs else {}
      for _, cost in costs do
         golden = golden or cost.kind == Resource.Gold and cost.amount >= DEAR_GOLD
         dear = dear or cost.kind == Resource.Wood and cost.amount >= DEAR_WOOD
      end
      dear = dear or golden
      -- A town with no room for its next recruits needs the house at its
      -- actual price. Reserve its timber and stone until it can be built.
      local needs_room = role == ROLE.house
         and world.economy.housing < opening.limit
         and world.economy.housing - world.economy.population <= HOUSING_ROOM
         and #world.unfinished(role) == 0
      if needs_room and dear and chosen then
         -- The next house rises in price with every house. An available
         -- town centre or barracks can house more recruits for the same stock.
         local house = world.fact_of(chosen.definition)
         local cheapest = if house and house.housing > 0 then worth(chosen) / house.housing else 0
         for _, alternative in { ROLE.center, ROLE.barracks } do
            if alternative == ROLE.center and world.count(ROLE.center) >= opening_centres() then
               continue
            end
            local offer = by_role[alternative]
            if
               not offer
               or offer.access ~= Enums.EconomyBlockReason.None
               or not plan.affords(offer.costs)
               or #world.unfinished(alternative) > 0
            then
               continue
            end
            local fact = world.fact_of(offer.definition)
            if not fact or fact.housing <= 0 then
               continue
            end
            local price = worth(offer) / fact.housing
            if price > 0 and price < cheapest then
               chosen, cheapest = offer, price
            end
         end
      end
      if spare[role] or (dear and not needs_room and not (housing_due and role == ROLE.house)) then
         -- Built when the budget pays it with something over, and never
         -- kept for.
         if
            not (
               chosen
               and chosen.access == Enums.EconomyBlockReason.None
               and plan.affords(chosen.costs, SPARE_TIMES)
            )
         then
            -- Nothing is kept back for it; the market buys toward a step
            -- of the plan once food is banked, not from what the lines and
            -- the research eat. What an idle bank buys over the plan's
            -- (its lines_most), and a barracks dear in gold, are bought
            -- only from what the stock holds: gold bought with food for a
            -- barracks never bought one, the mercenaries were hired with
            -- it first.
            if chosen and role == extra and placing then
               market.fund_building(
                  chosen.costs,
                  SPARE_TIMES,
                  opening.plan.mercenary_gold,
                  chosen.definition
               )
            elseif
               chosen
               and not spare[role]
               and not (role == ROLE.barracks and golden)
               and (world.stock[Resource.Food] or 0) >= SPARE_BANK
            then
               plan.lack(chosen.costs, SPARE_TIMES, chosen.definition)
            end
            chosen = nil
         end
         waiting = nil
      end
      if chosen == nil then
         if waiting and kept < KEPT then
            kept += 1
            if not plan.affords(waiting.costs) then
               plan.lack(waiting.costs, 1, waiting.definition)
            end
            plan.take(waiting.costs)
         end
      elseif
         chosen.access == Enums.EconomyBlockReason.None
         or chosen.access == Enums.EconomyBlockReason.InsufficientResources
      then
         local affordable = plan.affords(chosen.costs)
         local ready = placing and affordable and chosen.access == Enums.EconomyBlockReason.None
         if not ready and kept >= KEPT then
            continue
         end
         if not ready then
            kept += 1
         end
         if not affordable then
            plan.lack(chosen.costs, 1, chosen.definition)
         end
         plan.take(chosen.costs)
         -- A role that found no place, or whose place was refused, is not
         -- tried again for a while, and one search is made a think: in a
         -- town built full the search for a place is the dearest thing a
         -- think does, and every refused place makes the next one longer.
         if ready and world.seconds - (failed[role] or -math.huge) < RETRY_SECONDS then
            ready = false
         end
         if ready then
            placing = false
            wanted_now = {
               role = role,
               definition = chosen.definition,
               command = chosen.command_definition,
               ore = ores[role],
               held = role == extra,
            }
         end
      end
   end
end

-- Places what this think chose to build. The search for a place is the
-- one piece of a think's work whose length the town decides, so it comes
-- last in the think (bot.luau): a think cut short loses a site's place
-- and nothing else.
function build.place()
   local wanted = wanted_now
   wanted_now = nil
   if wanted == nil then
      return
   end
   local fact = world.fact_of(wanted.definition)
   local built = fact and fact.ai_role or 0
   local ore = if ORE[built] then wanted.ore else nil
   if ore and not claims.secure(ore) then
      return
   end
   if ore then
      -- The builder has one mine command. Placement needs the variant
      -- for the resource at this deposit.
      local definition = world.index(wanted.definition)
      if definition == nil then
         return
      end
      local sites = c3.query.build_points {
         definition = definition,
         at = vec.xz(ore.x, ore.z),
         max_radius = 0,
         limit = 1,
      }
      if sites.count == 0 then
         retry_at[ore.x .. "," .. ore.z] = world.seconds + RETRY_SECONDS
         return
      end
   end
   local point = if ORE[built]
      then ore
      else wanted.district or spot(wanted.command, built, wanted.held)
   local crew: { Entity } = if point then hands("build:new", point, hands_of(fact)) else {}
   if point == nil then
      failed[wanted.role] = world.seconds
   end
   if point and #crew > 0 then
      local number = c3.command.construct {
         builder_ids = ids(crew),
         definition = wanted.command,
         ground = if ore then nil else vec.xz(point.x, point.z),
         deposit_id = ore and ore.id or nil,
      }
      if wanted.district then
         settlements.placed()
      end
      if ore then
         -- A new site can appear before the next claims refresh notices that the deposit is occupied.
         retry_at[ore.x .. "," .. ore.z] = world.seconds + RETRY_SECONDS
      end
      project = {
         role = built,
         wanted = wanted.role,
         x = point.x,
         z = point.z,
         request = number,
         at = world.seconds,
         had = world.count(built),
      }
      c3.report("build", { definition = wanted.definition or "", x = point.x, z = point.z })
   end
end

return build
